using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

public sealed class VkFailure(string message, bool uncertain = false, long? vkCode = null, bool transient = false) : Exception(message)
{
    public bool Transient { get; } = transient;
    public bool Uncertain { get; } = uncertain;
    public long? VkCode { get; } = vkCode;
}

public record VkCallback(string State, string Code, string DeviceId);
public record VkTokens(string Access, string? Refresh, string Device, long UserId, DateTime Until, string Scope);
public record VkAccess(string Token, string Binding, bool ReadOnly);

public sealed class VkAuth(IConfiguration config)
{
    // One owner and one API container. Serializes refresh rotation, writes and disconnection.
    public SemaphoreSlim Gate { get; } = new(1,1);
    private sealed record Flow(string Session, string State, string Verifier, DateTime Until);
    private Flow? pending;
    private string Env(string key) => config[key]?.Trim() ?? "";
    private string App => Env("VK_CLIENT_ID");
    private string Redirect => Env("VK_REDIRECT_URI");
    private string Scope => Env("VK_SCOPE").Length == 0 ? "groups" : Env("VK_SCOPE");
    private string User => Env("VK_USER_TOKEN");
    private string Service => Env("VK_SERVICE_TOKEN");
    private string Kind => User != "" ? "user" : Service != "" ? "service" : "oauth";
    private string? Problem()
    {
        if ((User != "" ? 1 : 0) + (Service != "" ? 1 : 0) + (App != "" || Redirect != "" ? 1 : 0) > 1)
            return "В .env выберите один способ подключения ВК.";
        if (Kind != "oauth") return null;
        if (!long.TryParse(App, out var n) || n <= 0)
            return "Укажите VK_CLIENT_ID и VK_REDIRECT_URI в .env на сервере.";
        if (!Uri.TryCreate(Redirect, UriKind.Absolute, out var uri) || uri.UserInfo != "" ||
            uri.PathAndQuery != "/vk/callback" || uri.Fragment != "" ||
            !(uri.Scheme == "https" && config.GetValue<bool>("SF_HTTPS") ||
              uri.Scheme == "http" && uri.IsLoopback && !config.GetValue<bool>("SF_HTTPS")))
            return "Проверьте VK_REDIRECT_URI и SF_HTTPS. Адрес возврата должен оканчиваться на /vk/callback.";
        if (Env("VK_TOKEN_KEY").Length != 64 || !Env("VK_TOKEN_KEY").All(Uri.IsHexDigit))
            return "Для хранения токенов нужен VK_TOKEN_KEY. Проверьте .env и ops/init.sh.";
        return null;
    }

    private void Check()
    {
        if (Problem() is string issue) throw new VkFailure(issue);
    }

    private byte[] Context => Encoding.UTF8.GetBytes($"socialforge-vk-v1|{App}|{Redirect}");
    private string Encrypt(VkTokens tokens)
    {
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(tokens);
        byte[] data = new byte[28 + clear.Length];
        RandomNumberGenerator.Fill(data.AsSpan(0,12));
        using var aes = new AesGcm(Convert.FromHexString(Env("VK_TOKEN_KEY")),16);
        aes.Encrypt(data.AsSpan(0,12), clear, data.AsSpan(28), data.AsSpan(12,16), Context);
        return Convert.ToBase64String(data);
    }

    private VkTokens Decrypt(VkGrant grant)
    {
        try
        {
            var data = Convert.FromBase64String(grant.Encrypted);
            if (data.Length <= 28) throw new FormatException();
            var clear = new byte[data.Length-28];
            using var aes = new AesGcm(Convert.FromHexString(Env("VK_TOKEN_KEY")),16);
            aes.Decrypt(data.AsSpan(0,12), data.AsSpan(28), data.AsSpan(12,16), clear, Context);
            return JsonSerializer.Deserialize<VkTokens>(clear) ?? throw new FormatException();
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            throw new VkFailure("Проверьте ключ, ID и адрес приложения или отключите ВК и войдите снова.");
        }
    }

    public async Task<object> Status(Store db, CancellationToken ct)
    {
        var grant = await db.VkGrants.AsNoTracking().SingleOrDefaultAsync(ct);
        var problem = Problem();
        VkTokens? tokens = null;
        if (grant != null && Kind == "oauth" && problem == null)
        {
            try { tokens = Decrypt(grant); }
            catch (VkFailure ex) { problem = ex.Message; }
        }
        return new {
            kind = Kind, problem, scope = tokens?.Scope ?? Scope, userId = tokens?.UserId,
            appId = Kind == "oauth" && long.TryParse(App, out var number) && number > 0 ? number.ToString() : null,
            connected = problem == null && (Kind != "oauth" || tokens != null),
            stored = grant != null, redirect = Kind == "oauth" && problem == null ? Redirect : null
        };
    }

    private static string RandomValue() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
    public string Begin(string session)
    {
        Check();
        if (Kind != "oauth" || session.Length == 0) throw new VkFailure("Вход через VK ID недоступен.");
        var flow = pending = new Flow(session, RandomValue(), RandomValue(), DateTime.UtcNow.AddMinutes(10));
        return QueryHelpers.AddQueryString("https://id.vk.com/authorize", new Dictionary<string,string?>
        {
            ["response_type"]="code", ["client_id"]=App, ["redirect_uri"]=Redirect,
            ["state"]=flow.State, ["scope"]=Scope, ["code_challenge_method"]="S256",
            ["code_challenge"]=WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(flow.Verifier)))
        });
    }

    public async Task Finish(Store db, VkClient client, string session, VkCallback input, CancellationToken ct)
    {
        Check();
        var flow = pending;
        if (flow == null || flow.Until < DateTime.UtcNow || session != flow.Session || flow.State != input.State ||
            string.IsNullOrWhiteSpace(input.Code) || string.IsNullOrWhiteSpace(input.DeviceId))
            throw new VkFailure("Ссылка устарела или неверна. Повторите вход через VK ID.");
        pending = null;
        if (await db.VkGrants.AnyAsync(ct)) throw new VkFailure("Сначала отключите прежний аккаунт ВК.");
        var tokens = await client.Exchange(App, Redirect, input.DeviceId, input.State, new()
        {
            ["grant_type"]="authorization_code", ["code_verifier"]=flow.Verifier, ["code"]=input.Code
        }, ct);
        db.VkGrants.Add(new VkGrant { Encrypted = Encrypt(tokens) });
        await db.SaveChangesAsync(ct);
    }

    private VkAccess ConfiguredAccess()
    {
        var value = Kind == "user" ? User : Service;
        return new(value, Kind + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))), Kind == "service");
    }

    private string Identity(VkTokens tokens) => $"vkid:{App}:{tokens.UserId}";

    // A previously enabled group key authenticates the post itself. Verify the account
    // binding locally without refreshing an unrelated read token at delivery time.
    public async Task CheckGroupOwner(Store db, string? binding, CancellationToken ct)
    {
        Check();
        if (Kind == "service") throw new VkFailure("Включён режим чтения.");
        var owner = Kind == "oauth"
            ? Identity(Decrypt(await db.VkGrants.SingleOrDefaultAsync(ct) ?? throw new VkFailure("Подключите VK ID.")))
            : ConfiguredAccess().Binding;
        if (owner != binding) throw new VkFailure("Изменилось подключение. Проверьте аккаунт и привязку группы.");
    }

    public async Task<VkAccess> Access(Store db, VkClient client, CancellationToken ct)
    {
        Check();
        if (Kind != "oauth") return ConfiguredAccess();
        var grant = await db.VkGrants.SingleOrDefaultAsync(ct) ?? throw new VkFailure("Подключите VK ID.");
        var tokens = Decrypt(grant);
        if (tokens.Until <= DateTime.UtcNow.AddMinutes(1))
        {
            if (string.IsNullOrEmpty(tokens.Refresh)) throw new VkFailure("Повторите подключение VK ID.");
            var next = await client.Exchange(App, Redirect, tokens.Device, RandomValue(), new()
            {
                ["grant_type"]="refresh_token", ["refresh_token"]=tokens.Refresh
            }, ct);
            if (next.UserId != tokens.UserId) throw new VkFailure("Изменился аккаунт VK ID.");
            tokens = next with { Refresh = next.Refresh ?? tokens.Refresh };
            grant.Encrypted = Encrypt(tokens);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        return new(tokens.Access, Identity(tokens), false);
    }

    public async Task<VkAccess> GroupKey(long id, CancellationToken ct) =>
        await ReadKey(id,false,ct) ?? throw new VkFailure("Нет ключа сообщества.");

    public Task<VkAccess?> StatsKey(long id, CancellationToken ct) => ReadKey(id,true,ct);

    public Task<VkAccess?> OptionalGroupKey(long id, CancellationToken ct) => ReadKey(id,false,ct,optional:true);

    private async Task<VkAccess?> ReadKey(long id, bool stats, CancellationToken ct, bool optional=false)
    {
        if (id <= 0 || Kind == "service") throw new VkFailure("Подключите аккаунт ВК.");
        var dir = config["VK_GROUP_KEY_DIR"] ?? "/run/socialforge/vk";
        var file = stats ? $"{id}.stats.token" : $"{id}.token";
        var path = Path.Combine(dir, file);
        var option = stats ? "--stats " : "";
        VkFailure LocalError(string reason) =>
            new($"{reason} Проверка на сервере без ввода ключа — bash ops/vk-key.sh --check {option}{id}");
        try
        {
            // FileInfo.Exists also returns false for access errors. Preserve the actual failure.
            if ((File.GetAttributes(dir) & FileAttributes.Directory) == 0)
                throw LocalError("У API не подключён каталог ключей secrets/vk.");
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw LocalError($"Путь {file} должен указывать на обычный файл, без символических ссылок.");
            long size = new FileInfo(path).Length;
            if (size == 0) throw LocalError($"Файл {file} пуст.");
            if (size > 8192) throw LocalError($"Файл {file} превышает 8192 байта.");
            var token = (await File.ReadAllTextAsync(path, ct)).Trim();
            if (token.Length==0 || token.Any(char.IsWhiteSpace))
                throw LocalError($"В {file} ожидается один ключ без пробелов.");
            return stats ? new VkAccess(token, $"stats:{id}", true) : new VkAccess(token, $"community:{id}", false);
        }
        catch (FileNotFoundException) when (stats || optional) { return null; }
        catch (DirectoryNotFoundException) when (stats || optional) { return null; }
        catch (DirectoryNotFoundException)
        {
            throw LocalError("Контейнер API не видит каталог ключей secrets/vk.");
        }
        catch (FileNotFoundException e)
        {
            if (e.FileName == dir) throw LocalError("Контейнер API не видит каталог ключей secrets/vk.");
            throw LocalError($"В контейнере API нет {file}. Сверьте ID сообщества и каталог установки.");
        }
        catch (UnauthorizedAccessException)
        {
            throw LocalError($"У API нет доступа к {file}. Проверьте права каталога и владельца файла.");
        }
        catch (IOException)
        {
            throw LocalError($"Ошибка чтения {file} в контейнере API.");
        }
    }

    public void Cancel() => pending = null;
}
