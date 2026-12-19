using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

public record ChatCallback(string? State, string? Code, string? ClientId, string? Error, string? Issuer);
public record ChatProfile(Guid Id, string Label, bool Active, bool Enabled);
public record ChatStatus(ChatProfile[] Profiles, bool Welcome = false);

// One owner and one active grant per installation. Only the API container sees this directory.
public sealed class ChatGptSession(string folder, IHttpClientFactory factory)
{
    const string Issuer = "https://auth.openai.com";
    const string Resource = "https://api.openai.com/v1";
    const string Direct = "chatgpt.tokens.use.direct";
    const string DynamicClient = "dynamic_agent_client";
    const string SignIn = "Войдите через ChatGPT в настройках SocialForge.";
    const string Invalid = "Не удалось подтвердить вход в ChatGPT. Начните вход заново.";
    static string RandomValue() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    sealed record Pending(string Sid, string State, string Nonce, string Verifier, string Redirect,
        Guid? Profile, DateTimeOffset Expires);
    sealed record Grant(string Access, string? Refresh, string Identity, string Scope, DateTimeOffset Expires,
        DateTimeOffset? RefreshFrom)
    {
        public bool Allowed => Scope.Split(' ').Contains(Direct);
    }
    sealed record Registration(Guid Id, string Client, string? Subject, string? Email, Grant? Tokens);
    sealed record LocalState(string Host, List<Registration> Accounts, bool Welcomed = false);
    readonly string file = Path.Combine(folder, "account.json");
    readonly SemaphoreSlim gate = new(1, 1);
    Pending? pending;

    // Keep the rotating refresh token and account metadata in a single atomic update.
    LocalState Load() => File.Exists(file)
        ? JsonSerializer.Deserialize<LocalState>(File.ReadAllBytes(file)) ?? throw new JsonException()
        : new("urn:uuid:" + Guid.NewGuid(), []);

    void Save(LocalState data)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var tmp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(tmp, new FileStreamOptions {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            {
                JsonSerializer.Serialize(stream, data);
                stream.Flush(true);
            }
            File.Move(tmp, file, true);
        }
        finally { File.Delete(tmp); }
    }

    async Task<T> Exclusive<T>(Func<LocalState, Task<T>> work, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await work(Load()); }
        finally { gate.Release(); }
    }

    static ChatStatus View(LocalState data, bool welcome = false) =>
        new(data.Accounts.Select((a,i) => new ChatProfile(a.Id, $"№{i+1} · {a.Email ?? "ChatGPT"}",
            a.Tokens != null, a.Tokens?.Allowed == true)).ToArray(), welcome);

    public Task<ChatStatus> Status(CancellationToken ct) =>
        Exclusive(data => Task.FromResult(View(data)), ct);

    public Task<string> Start(string sid, string origin, Guid? profile, CancellationToken ct) =>
        Exclusive(data =>
        {
            if (string.IsNullOrEmpty(sid) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.Port < 1
                || origin != uri.GetLeftPart(UriPartial.Authority) || uri.UserInfo != "")
                throw new GeneratorError("Откройте SocialForge через http://127.0.0.1 на компьютере с браузером.");
            var selected = data.Accounts.Find(a => a.Id == profile);
            if ((profile != null && selected == null) || data.Accounts.Any(a => a.Tokens != null && a != selected))
                throw new GeneratorError("Сначала отключите текущий аккаунт ChatGPT.");
            Save(data);
            var p = new Pending(sid, RandomValue(), RandomValue(), RandomValue(),
                origin + "/auth/callback", profile, DateTimeOffset.UtcNow.AddMinutes(10));
            pending = p;
            var args = new Dictionary<string, string?> {
                ["client_id"] = selected?.Client ?? DynamicClient, ["ext_agent_host_id"] = data.Host,
                ["redirect_uri"] = p.Redirect, ["response_type"] = "code", ["resource"] = Resource,
                ["scope"] = "openid profile email offline_access resource.invoke " + Direct,
                ["state"] = p.State, ["nonce"] = p.Nonce, ["code_challenge_method"] = "S256",
                ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(p.Verifier)))
            };
            if (selected == null) args["agent_name_hint"] = "SocialForge";
            if (selected?.Tokens is { } grant)
            {
                args["id_token_hint"] = grant.Identity;
                if (!grant.Allowed) args["prompt"] = "consent";
            }
            return Task.FromResult(QueryHelpers.AddQueryString(Issuer + "/api/accounts/authorize", args));
        }, ct);

    public Task<ChatStatus> Finish(string sid, string origin, ChatCallback result, CancellationToken ct) =>
        Exclusive(async data =>
        {
            if (pending is not { } p || p.Sid != sid || p.State != result.State ||
                p.Redirect != origin + "/auth/callback" || p.Expires < DateTimeOffset.UtcNow)
                throw new GeneratorError(Invalid);
            pending = null;
            if (result.Error != null) throw new GeneratorError("Вход отменён или доступ не предоставлен.");
            if (string.IsNullOrWhiteSpace(result.Code) || (result.Issuer != null && result.Issuer != Issuer))
                throw new GeneratorError(Invalid);
            var account = data.Accounts.Find(a => a.Id == p.Profile);
            if (p.Profile == null)
            {
                if (string.IsNullOrWhiteSpace(result.ClientId) || result.ClientId.Length > 512
                    || result.ClientId == DynamicClient || data.Accounts.Any(a => a.Client == result.ClientId))
                    throw new GeneratorError(Invalid);
                account = new(Guid.NewGuid(), result.ClientId, null, null, null);
                data.Accounts.Add(account);
                Save(data); // Keep the issued client ID even if this code expires.
            }
            if (account == null || (result.ClientId != null && result.ClientId != account.Client))
                throw new GeneratorError(Invalid);

            var tokens = await Exchange(data, account, new() {
                ["grant_type"] = "authorization_code", ["code"] = result.Code,
                ["code_verifier"] = p.Verifier, ["redirect_uri"] = p.Redirect
            }, null, ct);
            var (subject, email) = await Verify(tokens.Identity, p.Nonce, account.Client, ct);
            if (account.Subject != null && account.Subject != subject) throw new GeneratorError(Invalid);
            data.Accounts[data.Accounts.IndexOf(account)] = account with {
                Subject = subject, Email = email, Tokens = tokens };
            var welcome = !data.Welcomed && tokens.Allowed;
            Save(data with { Welcomed = data.Welcomed || welcome });
            return View(data, welcome);
        }, ct);

    async Task<(string, string?)> Verify(string idToken, string nonce, string clientId, CancellationToken ct)
    {
        using var http = factory.CreateClient("chatgpt");
        var keys = new JsonWebKeySet(await http.GetStringAsync(Issuer + "/.well-known/jwks.json", ct));
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        if (!handler.CanReadToken(idToken)) throw new GeneratorError(Invalid);
        var jwt = handler.ReadJsonWebToken(idToken);
        if (string.IsNullOrEmpty(jwt.Kid) || jwt.Alg != SecurityAlgorithms.RsaSha256)
            throw new GeneratorError(Invalid);
        var valid = await handler.ValidateTokenAsync(idToken, new TokenValidationParameters {
            RequireSignedTokens = true, ValidateIssuerSigningKey = true,
            IssuerSigningKeys = keys.GetSigningKeys(), TryAllIssuerSigningKeys = false,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ValidateIssuer = true, ValidIssuer = Issuer, ValidateAudience = true,
            ValidAudience = clientId, IgnoreTrailingSlashWhenValidatingAudience = false,
            RequireExpirationTime = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(30)
        });
        if (!valid.IsValid || valid.ClaimsIdentity.FindFirst("nonce")?.Value != nonce
            || string.IsNullOrWhiteSpace(jwt.Subject)) throw new GeneratorError(Invalid);
        return (jwt.Subject, valid.ClaimsIdentity.FindFirst("email")?.Value);
    }

    static string? Field(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    async Task<Grant> Exchange(LocalState data, Registration account, Dictionary<string,string> form,
        Grant? previous, CancellationToken ct)
    {
        form["client_id"] = account.Client;
        form["resource"] = Resource;
        using var http = factory.CreateClient("chatgpt");
        using var content = new FormUrlEncodedContent(form);
        using var response = await http.PostAsync(Issuer + "/api/accounts/oauth/token", content, ct);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (!response.IsSuccessStatusCode)
        {
            var code = Field(json, "error");
            if (json.TryGetProperty("error", out var error)) code ??= Field(error, "code");
            if (previous != null && code is "invalid_grant" or "invalid_refresh_token" or "token_expired"
                or "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused")
            {
                data.Accounts[data.Accounts.IndexOf(account)] = account with { Tokens = null };
                Save(data);
                throw new GeneratorError(SignIn);
            }
            throw new GeneratorError(previous == null ? Invalid : "Не удалось продлить сеанс ChatGPT. Повторите позже.");
        }
        var access = Field(json, "access_token");
        var refresh = Field(json, "refresh_token");
        var identity = previous?.Identity ?? Field(json, "id_token");
        var scope = Field(json, "scope") ?? previous?.Scope ?? "";
        if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(access)
            || !string.Equals(Field(json, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase)
            || !json.TryGetProperty("expires_in", out var expiry) || !expiry.TryGetInt32(out var seconds)
            || seconds < 1 || (previous != null && string.IsNullOrWhiteSpace(refresh)))
            throw new GeneratorError(Invalid);
        DateTimeOffset? earliest = null;
        if (json.TryGetProperty("earliest_refresh_at", out var value))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var epoch))
                earliest = DateTimeOffset.FromUnixTimeSeconds(epoch);
            if (value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var instant))
                earliest = instant;
        }
        return new(access, refresh, identity, scope, DateTimeOffset.UtcNow.AddSeconds(seconds), earliest);
    }

    public Task<string> Access(Guid profile, CancellationToken ct) =>
        Exclusive(async data =>
        {
            var account = data.Accounts.Find(a => a.Id == profile);
            if (account?.Tokens is not { Allowed: true } grant) throw new GeneratorError(SignIn);
            var now = DateTimeOffset.UtcNow;
            if (grant.Expires <= now.AddMinutes(1) && !(grant.RefreshFrom > now) && grant.Refresh != null)
            {
                // Once a refresh is sent, persist its replacement even if the browser disconnects.
                grant = await Exchange(data, account, new() {
                    ["grant_type"] = "refresh_token", ["refresh_token"] = grant.Refresh
                }, grant, CancellationToken.None);
                data.Accounts[data.Accounts.IndexOf(account)] = account with { Tokens = grant };
                Save(data);
            }
            if (!grant.Allowed || grant.Expires <= DateTimeOffset.UtcNow) throw new GeneratorError(SignIn);
            return grant.Access;
        }, ct);

    public Task<bool> Disconnect(Guid profile, CancellationToken ct) =>
        Exclusive(async data =>
        {
            pending = null;
            var account = data.Accounts.Find(a => a.Id == profile);
            if (account?.Tokens is not { } grant) throw new GeneratorError(SignIn);
            var confirmed = false;
            try
            {
                if (grant.Refresh == null) return false;
                using var http = factory.CreateClient("chatgpt");
                http.Timeout = TimeSpan.FromSeconds(8);
                for (var i = 0; i < 2; i++)
                {
                    if (i > 0) await Task.Delay(600, ct);
                    using var form = new FormUrlEncodedContent(new Dictionary<string, string> {
                        ["client_id"] = account.Client, ["token"] = grant.Refresh, ["token_type_hint"] = "refresh_token"
                    });
                    try
                    {
                        using var res = await http.PostAsync(Issuer + "/api/accounts/oauth/revoke", form, ct);
                        confirmed = res.StatusCode == HttpStatusCode.OK;
                        if ((int)res.StatusCode < 500) break;
                    }
                    catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
                }
                return confirmed;
            }
            finally
            {
                data.Accounts[data.Accounts.IndexOf(account)] = account with { Tokens = null };
                Save(data);
            }
        }, ct);
}
