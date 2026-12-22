using System.Text.Json;

public record VkGroup(long Id, string Name, string? Photo, long? Members, string? Description);
public record WallEntry(long Id, string Text, DateTime Date, long? Views, long? Likes, long? Comments, long? Shares);
public record VkAudience(long? All, long? Subscribers, long? Viral);
public record VkContent(VkAudience? Reach, VkAudience? Views, long? Likes, long? Comments, long? Shares, long? Hides);
public record VkDay(DateTime Date, long? Reach, long? Visitors, long? Subscribed, long? Unsubscribed,
    long? Subscribers = null, long? Views = null, long? ReachSubscribers = null, long? ReachViral = null,
    long? ViewsSubscribers = null, long? ViewsViral = null, Dictionary<string,VkContent>? Content = null);
public record VkSnapshot(VkGroup Group, bool Managed, DateTime Updated, WallEntry[] Posts, VkDay[] Days,
    string? WallError, string? StatsError, DateTime? WallUpdated, DateTime? StatsUpdated, bool GroupKey = false,
    bool StatsKey = false, VkDay[]? EnteredDays = null, bool StatsGroupKey = false,
    bool HistoryLoaded = false);

internal static class JsonFields
{
    public static JsonElement Field(this JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) ? v : default;
    public static string? Str(this JsonElement obj, string key) =>
        obj.Field(key) is { ValueKind: JsonValueKind.String } prop ? prop.GetString() : null;
    public static long? Num(this JsonElement obj, string key) =>
        long.TryParse(obj.Field(key).ToString(), out var v) ? v : null;
    public static DateTime Utc(this JsonElement obj, string key) =>
        obj.Num(key) is > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(obj.Num(key)!.Value).UtcDateTime
            : throw new VkFailure("ВК вернул некорректную дату.");
    public static JsonElement.ArrayEnumerator Items(this JsonElement obj) =>
        obj.ValueKind == JsonValueKind.Array ? obj.EnumerateArray() : throw new VkFailure("ВК не вернул список.");
}

public sealed class VkClient(HttpClient http)
{
    private static async Task<JsonElement> Send(HttpClient client, string endpoint, string operation,
        Dictionary<string,string> fields, CancellationToken ct)
    {
        try
        {
            using var body = new FormUrlEncodedContent(fields);
            using var response = await client.PostAsync(endpoint, body, ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            return doc.RootElement.Clone();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            // Never persist HTTP bodies, exception messages, URIs or credentials.
            var (reason, retry) = e switch
            {
                HttpRequestException { StatusCode: { } status } => ($"HTTP {(int)status}", (int)status is 408 or 429 or >= 500),
                HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => ("ошибка DNS", true),
                HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => ("ошибка TLS", false),
                OperationCanceledException => ("истекло время ожидания ответа", true),
                JsonException => ("получен некорректный ответ", true),
                _ => ("ошибка соединения", true)
            };
            throw new VkFailure($"{operation} · {reason}.", uncertain:true, transient:retry);
        }
    }

    public async Task<VkTokens> Exchange(string app, string redirect, string device, string state,
        Dictionary<string,string> fields, CancellationToken ct)
    {
        fields["client_id"]=app;
        fields["redirect_uri"]=redirect;
        fields["device_id"]=device;
        fields["state"]=state;
        var result = await Send(http,"https://id.vk.com/oauth2/auth","VK ID",fields,ct);
        if (result.Str("state") != state || string.IsNullOrWhiteSpace(result.Str("access_token")) ||
            result.Num("user_id") is not > 0 || result.Num("expires_in") is not (> 0 and <= 315360000))
            throw new VkFailure("VK ID не подтвердил вход. Проверьте приложение, права и адрес возврата.");
        return new(result.Str("access_token")!, result.Str("refresh_token"), device,
            result.Num("user_id")!.Value, DateTime.UtcNow.AddSeconds(result.Num("expires_in")!.Value),
            result.Str("scope") ?? "");
    }

    // All calls in the single-owner API are serialized by VkAuth.Gate.
    private static DateTime available;
    private async Task<JsonElement> Call(VkAccess access, string method, Dictionary<string,string> fields, CancellationToken ct)
    {
        // Only idempotent reads may be repeated. In particular never replay wall.post
        // after a timeout, even when the server returned a transient error.
        var retries = method switch
        {
            "groups.getTokenPermissions" or "groups.getById" => 2,
            "groups.get" or StatsMethod or "wall.get" => 1,
            _ => 0
        };
        for (var attempt=0; ; attempt++)
        {
            try { return await CallOnce(access,method,fields,ct); }
            catch (VkFailure ex) when (ex.Transient && attempt < retries)
            {
                await Task.Delay(attempt==0 ? 650 : 1800,ct);
            }
        }
    }

    private async Task<JsonElement> CallOnce(VkAccess access, string method, Dictionary<string,string> fields, CancellationToken ct)
    {
        var delay = available - DateTime.UtcNow;
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
        available = DateTime.UtcNow.AddMilliseconds(360);
        fields["v"]="5.199";
        fields["access_token"]=access.Token;
        var root = await Send(http, "https://api.vk.com/method/" + method, method, fields, ct);
        if (root.Field("error").Num("error_code") is long code)
        {
            var text = code switch
            {
                5 or 27 or 28 => "Проверьте токен или повторите подключение.",
                6 or 9 or 29 => "Лимит запросов. Повторите позже.",
                1051 when method=="groups.search" => "Поиск недоступен. Добавьте конкурента по числовому ID.",
                1051 when method=="groups.get" => "Список групп недоступен для этого типа профиля. Добавьте группу по числовому ID.",
                1051 when method==StatsMethod => "Отчёты по дням недоступны для этого типа профиля.",
                7 or 15 when method==StatsMethod => "ВК ограничил доступ к отчётам. Проверьте права приложения на статистику и доступ пользователя к статистике группы.",
                1051 => "Метод недоступен для этого типа профиля.",
                7 or 15 or 20 or 200 or 214 => "Доступ ограничен. Проверьте права приложения и роль в группе.",
                100 => "Проверьте номер сообщества и параметры.",
                _ => "ВК отклонил запрос."
            };
            throw new VkFailure($"{method} · ВК {code}. {text}", code is 1 or 10, code, transient:code is 1 or 6 or 10);
        }
        var result = root.Field("response");
        if (result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw new VkFailure($"{method} · неожиданный ответ ВК.", true, transient:true);
        return result;
    }

    private static VkGroup Parse(JsonElement obj)
    {
        var id = obj.Num("id") ?? 0;
        if (id <= 0 || string.IsNullOrWhiteSpace(obj.Str("name")) || obj.Str("deactivated") != null)
            throw new VkFailure("Сообщество недоступно.");
        var photo = obj.Str("photo_100") ?? obj.Str("photo_50");
        if (!Uri.TryCreate(photo,UriKind.Absolute,out var uri) || uri.Scheme != "https" ||
            !new[]{".userapi.com",".vk.com",".vk.ru",".vk-cdn.net"}.Any(s => uri.Host.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            photo = null;
        return new(id,obj.Str("name")!,photo,obj.Num("members_count"),obj.Str("description"));
    }

    public async Task<List<VkGroup>> Managed(VkAccess access, CancellationToken ct)
    {
        if (access.ReadOnly) throw new VkFailure("Сервисный ключ доступен только для чтения по ID.");
        var result = new List<VkGroup>();
        for (int offset=0; offset<10000;)
        {
            var page = await Call(access,"groups.get",new()
            {
                ["extended"]="1", ["filter"]="editor", ["fields"]="members_count,photo_100",
                ["count"]="200", ["offset"]=offset.ToString()
            },ct);
            var items = page.Field("items").Items().ToArray();
            foreach (var item in items)
                if (item.Str("deactivated") == null) result.Add(Parse(item));
            offset += items.Length;
            if (items.Length == 0 || offset >= (page.Num("count") ?? offset)) break;
        }
        return result;
    }

    public async Task<VkGroup[]> Search(VkAccess access,string query,CancellationToken ct)
    {
        var response=await Call(access,"groups.search",new(){["q"]=query,["count"]="20"},ct);
        return response.Field("items").Items().Where(x=>x.Num("is_closed")==0 && x.Str("deactivated")==null &&
            x.Num("id")>0 && !string.IsNullOrWhiteSpace(x.Str("name"))).Take(10).Select(Parse).ToArray();
    }

    public async Task<VkGroup> Profile(VkAccess access,long id,CancellationToken ct,bool publicOnly=false)
    {
        var response = await Call(access,"groups.getById",new()
        {
            ["group_ids"]=id.ToString(), ["fields"]="description,members_count,photo_100"
        },ct);
        var items = response.ValueKind == JsonValueKind.Array ? response : response.Field("groups");
        var item=items.Items().FirstOrDefault(x => x.Num("id")==id);
        if(publicOnly && item.Num("is_closed")!=0)throw new VkFailure("Для наблюдения нужна открытая группа ВК.");
        return Parse(item);
    }

    public async Task VerifyGroupKey(VkAccess key, long id, CancellationToken ct)
    {
        // Only the group token may supply its own identity. Never pass an ID here:
        // a lookup by an explicit ID could return an unrelated public group.
        var grants = await Call(key,"groups.getTokenPermissions",new(),ct);
        if (grants.Field("permissions").ValueKind != JsonValueKind.Array ||
            !grants.Field("permissions").Items().Any(p => p.Str("name")=="wall" || p.ToString()=="wall"))
            throw new VkFailure("ВК не подтвердил право «Стена» для ключа сообщества.");
        await VerifyGroupIdentity(key,id,ct);
    }

    public async Task VerifyGroupIdentity(VkAccess key, long id, CancellationToken ct)
    {
        var data = await Call(key,"groups.getById",new(),ct);
        var groups = data.ValueKind == JsonValueKind.Array ? data : data.Field("groups");
        if (groups.ValueKind != JsonValueKind.Array || groups.GetArrayLength()!=1 || groups[0].Num("id")!=id)
            throw new VkFailure("ВК не подтвердил совпадение ключа и ID группы.");
    }

    public async Task<WallEntry[]> Wall(VkAccess access,long id,CancellationToken ct)
    {
        var data = await Call(access,"wall.get",new()
        {
            ["owner_id"]=(-id).ToString(), ["filter"]="owner", ["count"]="20"
        },ct);
        return data.Field("items").Items().Where(x=>x.Num("owner_id")==-id && x.Num("id")>0)
            .Select(x=>new WallEntry(x.Num("id")!.Value,x.Str("text")??"",x.Utc("date"),
                x.Field("views").Num("count"),x.Field("likes").Num("count"),
                x.Field("comments").Num("count"),x.Field("reposts").Num("count"))).ToArray();
    }

    const string StatsMethod = "partnerStats.getGeneralStatsByPeriod";
    public static readonly TimeSpan Moscow = TimeSpan.FromHours(3);

    // VK buckets are Moscow calendar dates. The query ends before the next midnight.
    public async Task<VkDay[]> Stats(VkAccess access, long id, DateOnly from, DateOnly through,
        DateTimeOffset now, CancellationToken ct)
    {
        static long Midnight(DateOnly day) =>
            new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), Moscow).ToUnixTimeSeconds();
        var data = await Call(access,StatsMethod,new()
        {
            ["owner_id"]=(-id).ToString(), ["interval"]="day",
            ["timestamp_from"]=Midnight(from).ToString(),
            ["timestamp_to"]=Math.Min(now.ToUnixTimeSeconds(), Midnight(through.AddDays(1))-1).ToString()
        },ct);
        // Leave fields and filters unset to include visitors, subscribers and all four content types.
        if (data.ValueKind == JsonValueKind.Object)
            foreach (var field in new[]{"items","stats","periods","data"})
                if (data.Field(field).ValueKind == JsonValueKind.Array) { data=data.Field(field); break; }
        var days = new Dictionary<DateOnly,VkDay>();
        foreach (var row in data.Items())
        {
            var date = DateOnly.FromDateTime(row.Utc("period_from").Add(Moscow));
            if (date < from || date > through) continue;
            var owner = row.Field("owner");
            var reach = Audience(owner.Field("reach"));
            var views = Audience(owner.Field("views"));
            var content = new Dictionary<string,VkContent>();
            foreach (var name in new[]{"posts","clips","videos","stories"})
            {
                var part = row.Field(name);
                if (part.ValueKind == JsonValueKind.Object)
                    content[name] = new(Audience(part.Field("reach")), Audience(part.Field("views")),
                        part.Num("likes"),part.Num("comments"),part.Num("shares"),part.Num("hides"));
            }
            if (owner.ValueKind != JsonValueKind.Object && content.Count == 0) continue;
            days[date] = new(date.ToDateTime(TimeOnly.MinValue,DateTimeKind.Utc),
                reach?.All, owner.Num("visitors"), owner.Num("subscribe_action"), owner.Num("unsubscribe_action"),
                owner.Num("subscribers"), views?.All, reach?.Subscribers, reach?.Viral,
                views?.Subscribers, views?.Viral, content);
        }
        return days.Values.OrderByDescending(d=>d.Date).ToArray();
    }

    static VkAudience? Audience(JsonElement metric) => metric.ValueKind == JsonValueKind.Object
        ? new(metric.Num("all"),metric.Num("subscribers"),metric.Num("viral")) : null;

    public async Task<long> Publish(VkAccess access, long id, Post post)
    {
        if (access.ReadOnly || id <= 0 || post.State != "approved" || post.Delivery != "sending")
            throw new VkFailure("Отправка запрещена.");
        var result = await Call(access,"wall.post",new()
        {
            ["owner_id"]=(-id).ToString(), ["from_group"]="1", ["message"]=post.Body,
            ["guid"]=post.Id.ToString("N")
        },CancellationToken.None);
        return result.Num("post_id") is long postId && postId>0
            ? postId : throw new VkFailure("ВК не вернул номер записи. Проверьте стену.",true);
    }
}
