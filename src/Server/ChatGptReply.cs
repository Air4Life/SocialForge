using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;

internal sealed class ChatGptReply(HttpResponseMessage reply)
{
    const int MaxText = 5000;
    const string Disconnected = "Поток OpenAI оборвался до подтверждения результата. Текст в редакторе не изменён.";
    const string Refused = "Модель отказалась выполнить задание. Измените формулировку.";
    const string TooLong = "Получилось больше 5000 символов. Попросите сделать текст короче.";
    readonly StringBuilder deltas = new();
    string? detected;

    static JsonElement Child(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    static string? Field(JsonElement obj, string key) =>
        Child(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    // Free-form messages, detail and raw event bodies can contain the user's input.
    static string? Identifier(string? value) =>
        value is { Length: > 0 and <= 100 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '[' or ']')
        && !value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ? value : null;

    GeneratorError Problem(string message, string stage, string? code = null, string? param = null)
    {
        var fields = new List<string> { $"HTTP {(int)reply.StatusCode}", stage };
        if (Identifier(code) is string id) fields.Add(id);
        if (Identifier(param) is string field) fields.Add("param=" + field);
        // Show only the media type, never parameters, other headers or a body sample.
        var media = reply.Content.Headers.ContentType?.MediaType;
        if (media == null) fields.Add("content_type=missing");
        else if (media.Length <= 80 && media.Split('/') is [var family, var subtype] &&
                 Identifier(family) != null && Identifier(subtype.Replace('+', '.')) != null)
            fields.Add("content_type=" + media);
        if (detected != null) fields.Add("body=" + detected);
        if (reply.Headers.TryGetValues("x-request-id", out var ids) &&
            Identifier(ids.FirstOrDefault()) is string requestId) fields.Add("request_id=" + requestId);
        return new GeneratorError(message, string.Join(" · ", fields));
    }

    GeneratorError Failure(string stage, JsonElement root = default)
    {
        var response = Child(root, "response");
        if (response.ValueKind != JsonValueKind.Object) response = root;
        var error = Child(response, "error");
        var code = Field(error, "code") ?? Field(root, "code") ??
            Field(Child(response, "incomplete_details"), "reason");
        var param = Field(error, "param") ?? Field(root, "param");
        var message = code switch
        {
            "subscription_sharing_usage_limit_exceeded" or "insufficient_quota" =>
                "Достигнут лимит плана или приложения. Откройте «Расход и лимиты» и проверьте доступ SocialForge.",
            "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable" =>
                "OpenAI временно не может проверить доступ к плану. Сеанс сохранён. Повторите позже.",
            "subscription_sharing_user_not_eligible" =>
                "Использование плана недоступно для этого аккаунта или рабочего пространства ChatGPT.",
            "chatpass_v2_scope_not_authorized" or "chatpass_v2_invalid_authorization_context" or "subscription_sharing_invalid_user" =>
                "OpenAI не подтвердил разрешение на использование плана. Проверьте доступ SocialForge в ChatGPT.",
            "subscription_sharing_unsupported_capability" or "model_not_found" or "unsupported_model" =>
                "Модель или параметр недоступны для этого запроса. Обновите список моделей и выберите другую.",
            "unsupported_country_region_territory" =>
                "OpenAI сообщил об ограничении доступа в регионе. Проверьте доступность сервиса для вашего сервера.",
            "rate_limit_exceeded" or "rate_limit_error" => "Слишком много запросов к OpenAI. Повторите позже.",
            "max_output_tokens" or "context_length_exceeded" => "Достигнут предел длины. Сократите задание или попросите более короткий пост.",
            "content_filter" or "content_policy_violation" => Refused,
            "server_error" or "overloaded" => "Внутренняя ошибка OpenAI. Повторите позже.",
            _ => reply.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "OpenAI не подтвердил сеанс. Проверьте подключение ChatGPT.",
                HttpStatusCode.Forbidden => "OpenAI отклонил запрос. Проверьте доступ для аккаунта, рабочего пространства и региона.",
                HttpStatusCode.TooManyRequests => "Достигнут лимит запросов. Проверьте расход в ChatGPT и повторите позже.",
                HttpStatusCode.BadRequest => "OpenAI отклонил параметры запроса. Проверьте указанное поле и модель.",
                _ when stage == "response.incomplete" => "OpenAI завершил генерацию с неполным ответом. Текст в редакторе не изменён.",
                _ when (int)reply.StatusCode >= 500 => "Сервис OpenAI временно недоступен. Повторите позже.",
                _ => "OpenAI сообщил об ошибке генерации. Текст в редакторе не изменён."
            }
        };
        return Problem(message, stage, code, param);
    }

    public async Task CheckStatus(CancellationToken ct)
    {
        if (reply.IsSuccessStatusCode) return;
        try
        {
            await reply.Content.LoadIntoBufferAsync(65536, ct);
            using var json = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(ct));
            var body = json.RootElement;
            throw Failure(Child(body, "detail").ValueKind != JsonValueKind.Undefined ? "http.detail" : "http.error", body);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException)
        {
            throw Failure("http.error");
        }
    }

    string Completed(JsonElement response)
    {
        // Prefer the terminal snapshot, which can include text omitted from the deltas.
        // Never append the same text twice or use reasoning / tool items as a post.
        var text = new StringBuilder();
        var output = Child(response, "output");
        if (output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                if (Field(item, "type") != "message" || Field(item, "role") != "assistant") continue;
                var parts = Child(item, "content");
                if (parts.ValueKind != JsonValueKind.Array) continue;
                foreach (var part in parts.EnumerateArray())
                {
                    if (Field(part, "type") == "refusal") throw Problem(Refused, "response.refusal");
                    if (Field(part, "type") != "output_text") continue;
                    if (text.Length != 0) text.AppendLine();
                    text.Append(Field(part, "text"));
                }
            }
        }
        var result = (text.Length == 0 ? deltas : text).ToString().Trim();
        if (result.Length > MaxText) throw Problem(TooLong, "output_too_long");
        if (result.Length == 0) throw Problem("В ответе нет текста публикации. Уточните задание.", "empty_output");
        return result;
    }

    string? Consume(JsonElement evt, string? eventName = null)
    {
        var type = Field(evt, "type") ?? eventName;
        var response = Child(evt, "response");
        if (type == "response.incomplete" || Field(response, "status") == "incomplete")
            throw Failure("response.incomplete", evt);
        if (type == "response.failed" || Field(response, "status") == "failed")
            throw Failure("response.failed", evt);
        if (type == "error" || Child(evt, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || Child(response, "error").ValueKind == JsonValueKind.Object)
            throw Failure("error", evt);
        switch (type)
        {
            case "response.output_text.delta":
                deltas.Append(Field(evt, "delta"));
                if (deltas.Length > MaxText) throw Problem(TooLong, "output_too_long");
                break;
            case "response.refusal.delta":
            case "response.refusal.done":
                throw Problem(Refused, "response.refusal");
            case "response.completed":
                if (Field(response, "status") is not (null or "completed"))
                    throw Problem(Disconnected, "invalid_completion");
                return Completed(response);
        }
        return null;
    }

    // Some intermediaries remove or replace Content-Type. Peek at a bounded prefix
    // of the decoded, non-seekable body, preserving the first event for its parser.
    static async Task<string> Detect(PipeReader pipe, CancellationToken ct)
    {
        while (true)
        {
            var read = await pipe.ReadAtLeastAsync(12, ct);
            var buffer = read.Buffer;
            var prefix = buffer.Slice(0, Math.Min(64, buffer.Length)).ToArray();
            var start = prefix.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            while (start < prefix.Length && prefix[start] is 9 or 10 or 13 or 32) start++;
            var atEnd = read.IsCompleted && start == buffer.Length;
            pipe.AdvanceTo(buffer.GetPosition(start));
            if (start == prefix.Length)
            {
                if (atEnd) return "empty";
                continue;
            }
            if (prefix.Length - start < 6 && start > 0 && !read.IsCompleted) continue;
            var head = Encoding.ASCII.GetString(prefix, start, prefix.Length - start);
            if (head[0] == '<') return "html";
            if (head[0] == '{') return "json";
            if (head[0] == ':' || head.StartsWith("data:", StringComparison.Ordinal) ||
                head.StartsWith("event:", StringComparison.Ordinal) || head.StartsWith("id:", StringComparison.Ordinal) ||
                head.StartsWith("retry:", StringComparison.Ordinal)) return "sse";
            return "unknown";
        }
    }

    public async Task<string> Read(CancellationToken ct)
    {
        await CheckStatus(ct);
        try
        {
            await using var stream = await reply.Content.ReadAsStreamAsync(ct);
            var pipe = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
            await using var buffered = pipe.AsStream();
            detected = await Detect(pipe, ct);
            if (detected == "html")
                throw Problem("Вместо ответа OpenAI сервер получил веб-страницу. Проверьте сетевой маршрут до api.openai.com.", "unexpected_html");
            if (detected == "empty")
                throw Problem("Сервер получил пустой ответ от OpenAI. Проверьте соединение с api.openai.com.", "empty_body");
            if (detected == "json")
            {
                // A single event or newline-delimited events. Require the same
                // terminal confirmation and error handling as the SSE path.
                await foreach (var evt in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(
                    buffered, topLevelValues: true, cancellationToken: ct))
                {
                    if (Consume(evt) is string completed) return completed;
                    if (Child(evt, "detail").ValueKind != JsonValueKind.Undefined) throw Failure("http.detail", evt);
                    if (Field(evt, "type") == null) throw Failure("unexpected_json", evt);
                }
            }
            else if (detected == "sse")
            {
                await foreach (var item in SseParser.Create(buffered).EnumerateAsync(ct))
                {
                    if (string.IsNullOrWhiteSpace(item.Data)) continue;
                    if (item.Data.Trim() == "[DONE]") break;
                    using var json = JsonDocument.Parse(item.Data);
                    if (Consume(json.RootElement, item.EventType) is string result) return result;
                }
            }
            else throw Problem("Сервер получил ответ неизвестного формата. Проверьте соединение с api.openai.com.", "unexpected_content_type");
            throw Problem(Disconnected, deltas.Length == 0 ? "stream_ended_without_text" : "stream_ended_before_completion");
        }
        catch (JsonException) { throw Problem("Не удалось прочитать ответ OpenAI. Проверьте соединение сервера.", "invalid_json"); }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw Problem(Disconnected, "stream_disconnected");
        }
    }
}
