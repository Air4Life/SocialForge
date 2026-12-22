using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Quartz;

if (args is ["probe"])
{
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    using var response = await client.GetAsync("http://127.0.0.1:8080/healthz");
    return response.IsSuccessStatusCode ? 0 : 1;
}

static string Secret(string name)
{
    var value = Environment.GetEnvironmentVariable(name);
    return value is { Length: >= 32 } ? value : throw new InvalidOperationException($"Missing or short {name}");
}

var cs = new NpgsqlConnectionStringBuilder
{
    Host = "db", Database = "socialforge", Username = "socialforge",
    Password = Secret("DB_PASSWORD"), Timeout = 5, CommandTimeout = 30
}.ConnectionString;

if (args is ["worker"])
{
    var host = Host.CreateApplicationBuilder();
    host.Services.AddDbContext<Store>(o => o.UseNpgsql(cs));
    host.Services.AddQuartz(q =>
    {
        var key = new JobKey("check-plan");
        q.AddJob<PlanWorker>(j => j.WithIdentity(key));
        q.AddTrigger(t => t.ForJob(key).WithIdentity("poll")
            .StartNow().WithSimpleSchedule(s => s.WithIntervalInSeconds(10).RepeatForever()));
    });
    host.Services.AddQuartzHostedService(o => o.WaitForJobsToComplete = true);
    await host.Build().RunAsync();
    return 0;
}

var builder = WebApplication.CreateBuilder();
var expected = SHA256.HashData(Encoding.UTF8.GetBytes(Secret("OWNER_PASSWORD")));
builder.Services.AddDbContext<Store>(o => o.UseNpgsql(cs));
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddAuthentication("owner").AddCookie("owner", options =>
{
    options.Cookie.Name = "sf_owner";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = builder.Configuration.GetValue<bool>("SF_HTTPS")
        ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = false;
    options.Events.OnRedirectToLogin = ctx =>
    {
        ctx.Response.StatusCode = 401;
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization();
builder.Services.AddSingleton<VkAuth>();
builder.Services.AddSingleton(sp => new ChatGptSession("/run/socialforge/chatgpt", sp.GetRequiredService<IHttpClientFactory>()));
builder.Services.AddSingleton<ITextGenerator, ChatGptGenerator>();
builder.Services.AddHttpClient("chatgpt", client =>
{
    client.Timeout = TimeSpan.FromSeconds(35);
    client.MaxResponseContentBufferSize = 2_097_152;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false, UseCookies = false,
    AutomaticDecompression = System.Net.DecompressionMethods.GZip |
        System.Net.DecompressionMethods.Deflate | System.Net.DecompressionMethods.Brotli
}).RemoveAllLoggers();
builder.Services.AddScoped<VkService>();
builder.Services.AddHostedService<VkScheduler>();
builder.Services.AddHttpClient<VkClient>(client => {
    client.Timeout = TimeSpan.FromSeconds(12);
    client.MaxResponseContentBufferSize = 4_194_304;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false, UseCookies = false
});

var app = builder.Build();
await using (var scope = app.Services.CreateAsyncScope())
{
    var store = scope.ServiceProvider.GetRequiredService<Store>();
    await store.Database.EnsureCreatedAsync();
    await CommunityTrash.Upgrade(store);
    await VkSchema.Upgrade(store);
    await WritingProfiles.Upgrade(store);
    await VkHistory.Upgrade(store);
    await Insights.Upgrade(store);
    await Assistant.Upgrade(store);
    await GroupKnowledge.Upgrade(store);
    await Growth.Upgrade(store);
    await Rivals.Upgrade(store);
}

app.Use(async (http, next) =>
{
    http.Response.Headers["Cache-Control"] = "no-store";
    if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers["X-SocialForge"] != "1")
    {
        http.Response.StatusCode = 403;
        return;
    }
    await next();
});
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", async (Store db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct) ? Results.Ok() : Results.StatusCode(503));
app.MapPost("/api/login", async (Login input, HttpContext ctx) =>
{
    var given = SHA256.HashData(Encoding.UTF8.GetBytes(input.Password ?? ""));
    if (!CryptographicOperations.FixedTimeEquals(expected, given)) return Results.Unauthorized();
    var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "owner"), new Claim("sid", Guid.NewGuid().ToString("N"))], "owner"));
    await ctx.SignInAsync("owner", user);
    return Results.NoContent();
});

var api = app.MapGroup("/api").RequireAuthorization();
CommunityTrash.Map(api);
api.MapVk();
api.MapGenerators();
api.MapPost("/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync("owner");
    return Results.NoContent();
});
api.MapGet("/communities", (Store db, CancellationToken ct) =>
    db.Communities.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct));

api.MapPost("/communities", async (CreateCommunity input, Store db, CancellationToken ct) =>
{
    var name = input.Name?.Trim();
    if (name is not {Length: >= 2 and <= 100} || input.Goal is < 1 or > 100000000
        || input.VkId is <= 0 or > 9007199254740991) return Results.BadRequest();

    if(input.VkId is long vkId && await CommunityTrash.Reserved(db,vkId,ct))
        return Results.Conflict(new {message=CommunityTrash.ReservedMessage});
    var item = new Community { Name = name, VkId = input.VkId, Goal = input.Goal };
    db.Communities.Add(item);
    try { await db.SaveChangesAsync(ct); }
    catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: "23505" })
    {
        return Results.Conflict();
    }
    return Results.Created($"/api/communities/{item.Id}", item);
});

var groups = api.MapGroup("/communities/{id:guid}");
groups.MapWriting();
Growth.Map(groups);
groups.MapGet("/analytics", async (Guid id, DateOnly from, DateOnly to, Store db, CancellationToken ct) =>
{
    if (from.Year<2000 || to<from || to>VkHistory.Today || to.DayNumber-from.DayNumber>=366)
        return Results.BadRequest();
    var group=await db.Communities.AsNoTracking().SingleOrDefaultAsync(c=>c.Id==id,ct);
    if (group?.VkId is not long vkId || group.Vk?.Group.Id!=vkId) return Results.NotFound();
    return Results.Ok(await VkHistory.Analytics(db,id,vkId,from,to,ct));
});
groups.MapGet("", async (Guid id, Store db, CancellationToken ct) =>
{
    var community = await db.Communities.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
    if (community is null) return Results.NotFound();
    var posts = await db.Posts.AsNoTracking().Where(p => p.CommunityId == id)
        .OrderBy(p => p.PlannedAt).ToListAsync(ct);
    var checks = await db.Checks.AsNoTracking().Where(x => x.CommunityId == id)
        .OrderByDescending(x => x.CreatedAt).Take(20).ToListAsync(ct);
    var history = community.VkId is long vkId && community.Vk != null
        ? await VkHistory.Read(db,id,vkId,ct) : Array.Empty<VkDay>();
    return Results.Ok(new {community, posts, checks, history});
});
groups.MapPost("/posts", async (Guid id, CreatePost input, Store db, CancellationToken ct) =>
{
    if (!await db.Communities.AnyAsync(c => c.Id == id, ct)) return Results.NotFound();
    var text = input.Body?.Trim();
    if (text is not {Length: > 0 and <= 5000} || input.PlannedAt <= DateTimeOffset.UtcNow)
        return Results.BadRequest();

    if(input.GrowthId is Guid task && !await db.GrowthTasks.AnyAsync(t=>t.Id==task && t.CommunityId==id &&
        (t.State=="planned" || t.State=="working"),ct))
        return Results.Conflict(new {message="Задача закрыта или недоступна. Проверьте раздел «Развитие»."});
    var post = new Post { CommunityId = id, GrowthId=input.GrowthId, Body = text, PlannedAt = input.PlannedAt.UtcDateTime };
    db.Posts.Add(post);
    await db.SaveChangesAsync(ct);
    return Results.Ok(post);
});
groups.MapDelete("/posts/{postId:guid}", async (Guid id, Guid postId, string? state, string? delivery,
    Store db, CancellationToken ct) =>
{
    if (await db.DeleteUnpublished(id, postId, state, delivery, ct) == 1) return Results.NoContent();
    if (!await db.Posts.AnyAsync(p => p.CommunityId == id && p.Id == postId, ct)) return Results.NotFound();
    return Results.Conflict();
});
groups.MapPost("/posts/{postId:guid}/state", async (Guid id, Guid postId, Transition input,
    Store db, CancellationToken ct) =>
{
    var post = await db.Posts.SingleOrDefaultAsync(x => x.Id == postId && x.CommunityId == id, ct);
    if (post is null) return Results.NotFound();
    if (post.Delivery is not ("none" or "failed")) return Results.Conflict();
    post.Delivery = "none";
    post.DeliveryError = null;
    if ((post.State, input.State) is not (("draft","review") or ("review","approved")
        or ("review","draft") or ("approved","draft"))) return Results.Conflict();
    if (input.State == "approved" && post.PlannedAt <= DateTime.UtcNow) return Results.Conflict();

    post.State = input.State!;
    try { await db.SaveChangesAsync(ct); }
    catch (DbUpdateConcurrencyException) { return Results.Conflict(); }
    return Results.Ok(post);
});
groups.MapPost("/schedule", async (Guid id, Schedule input, Store db, CancellationToken ct) =>
{
    if (input.Hours is not (0 or 1 or 6 or 12 or 24)) return Results.BadRequest();
    var group = await db.Communities.SingleOrDefaultAsync(c => c.Id == id, ct);
    if (group is null) return Results.NotFound();
    group.IntervalHours = input.Hours;
    group.NextCheck = input.Hours == 0 ? null : DateTime.UtcNow.AddHours(input.Hours);
    await db.SaveChangesAsync(ct);
    return Results.Ok(group);
});
groups.MapPost("/checks", async (Guid id, Store db, CancellationToken ct) =>
{
    if (!await db.Communities.AnyAsync(c => c.Id == id, ct)) return Results.NotFound();
    var check = new PlanCheck { CommunityId = id };
    db.Checks.Add(check);
    await db.SaveChangesAsync(ct);
    return Results.Accepted(value: check);
});
await app.RunAsync();
return 0;
