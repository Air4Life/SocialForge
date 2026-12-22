using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

static void Require(bool ok) { if (!ok) throw new Exception("VK assertion failed"); }
static async Task Reject(Func<Task> act)
{
    try { await act(); } catch (VkFailure) { return; }
    throw new Exception("Expected rejection");
}

await ChatTests.Run();

var cs = new NpgsqlConnectionStringBuilder {
    Host="db", Database="vk_test", Username="socialforge",Password=Environment.GetEnvironmentVariable("DB_PASSWORD")
};
var ct = CancellationToken.None;
await using var db = new Store(new DbContextOptionsBuilder<Store>().UseNpgsql(cs.ConnectionString).Options);
if (!await db.Database.EnsureCreatedAsync()) throw new Exception("Requires a fresh vk_test database");
var c = new Community {Name="Local", Goal=321,IntervalHours=6};
var post = new Post {CommunityId=c.Id, Body="test", PlannedAt=DateTime.UtcNow.AddHours(1), State="approved"};
db.Add(c);
db.Add(post);
await db.SaveChangesAsync();
db.ChangeTracker.Clear();
// Reproduce the published pre-VK schema with a saved plan.
await db.Database.ExecuteSqlRawAsync("""
    ALTER TABLE "Communities" DROP COLUMN "RemovedAt", DROP COLUMN "PurgeAt", DROP COLUMN "TrashId";
    ALTER TABLE "Posts" DROP COLUMN "GrowthId";
    DROP TABLE "GrowthTasks";
    DROP TABLE "Rivals";
    DROP TABLE "Learnings";
    DROP TABLE "AssistantTurns";
    ALTER TABLE "Communities" DROP COLUMN "AssistantMemory";
    DROP TABLE "VkGrants";
    DROP TABLE "VkReports";
    ALTER TABLE "Communities" DROP COLUMN "VkBinding", DROP COLUMN "VkMode", DROP COLUMN "VkData",
        DROP COLUMN "NextSync", DROP COLUMN "VkError", DROP COLUMN "WritingJson";
    ALTER TABLE "Posts" DROP COLUMN "Delivery", DROP COLUMN "WallId", DROP COLUMN "DeliveryError";
    """);
await CommunityTrash.Upgrade(db);
await CommunityTrash.Upgrade(db);
await VkSchema.Upgrade(db);
await VkSchema.Upgrade(db);
await Assistant.Upgrade(db);
await Assistant.Upgrade(db);
await WritingProfiles.Upgrade(db);
await WritingProfiles.Upgrade(db);
await GroupKnowledge.Upgrade(db);
await GroupKnowledge.Upgrade(db);
await Growth.Upgrade(db);
await Growth.Upgrade(db);
await Rivals.Upgrade(db);
await Rivals.Upgrade(db);
await PartnerTests.Run(db);
await WritingTests.Run(db);
c = await db.Communities.SingleAsync();
post = await db.Posts.SingleAsync();
Require(c.Goal==321 && c.IntervalHours==6 && c.VkMode=="manual" && post.Delivery=="none");

var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
{
    ["VK_CLIENT_ID"]="123", ["VK_REDIRECT_URI"]="https://example.org/vk/callback",
    ["SF_HTTPS"]="true", ["VK_TOKEN_KEY"]=Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
}).Build();
using var handler = new FakeVk();
using var http = new HttpClient(handler);
var client = new VkClient(http);
var auth = new VkAuth(config);
var service = new VkService(db,auth,client);
var query = QueryHelpers.ParseQuery(new Uri(auth.Begin("owner")).Query);
handler.Challenge = query["code_challenge"].ToString();
var callback = new VkCallback(query["state"].ToString(),"one-time-code","device");
await Reject(()=>auth.Finish(db,client,"other",callback,ct));
await Reject(()=>auth.Finish(db,client,"owner",callback with {State="wrong"},ct));
await auth.Finish(db,client,"owner",callback,ct);
await Reject(()=>auth.Finish(db,client,"owner",callback,ct));
var before = (await db.VkGrants.SingleAsync()).Encrypted;
Require(JsonSerializer.SerializeToElement(await auth.Status(db,ct)).GetProperty("appId").GetString()=="123");
Require(!before.Contains("test-token") && !JsonSerializer.Serialize(await auth.Status(db,ct)).Contains("test-token"));
Require((await service.List(ct)).Single().Id==12345);
var accessForSearch=await auth.Access(db,client,ct);
Require((await client.Search(accessForSearch,"example",ct)).Single().Id==777);
await Reject(()=>client.Profile(accessForSearch,778,ct,true));
var rival=new Rival {CommunityId=c.Id,VkId=777,Hours=6,Next=DateTime.UtcNow.AddMinutes(-1)};
await Rivals.Refresh(db,auth,client,rival,ct);
db.Rivals.Add(rival);
await db.SaveChangesAsync();
await Rivals.Tick(db,auth,client,ct);
Require(rival.Members==50 && rival.PreviousMembers==50 && rival.Posts.Single().Text=="example" &&
    rival.Next>DateTime.UtcNow && handler.Sent==0);
await Rivals.Pause(db,c.Id,ct);
Require((await db.Rivals.AsNoTracking().SingleAsync()).Next==null);
db.Rivals.Remove(rival);
await db.SaveChangesAsync();
Console.WriteLine("PASS: public competitor search, closed group rejection, refresh and pause");
Require(handler.Refreshes==1 && before!=(await db.VkGrants.SingleAsync()).Encrypted);
await Reject(()=>service.Link(new(888,c.Id,true),ct));
Require(await service.Link(new(12345,c.Id,true),ct)==c.Id);
Require(c.Vk!.Group.Members==500 && c.Vk.Group.Photo!=null && c.Vk.Posts.Single().Likes==3 && c.Vk.Days.Single().Reach==234);
Require(c.Vk.HistoryLoaded && handler.Spans.SequenceEqual(new[]{28,28,28,6}));
Require(await db.VkReports.CountAsync(x=>x.CommunityId==c.Id)==1);
handler.DenyStats=true;
await service.Sync(c.Id,ct);
Require(handler.Spans.Last()==3);
Require(c.Vk!.StatsError!.Contains("1051") && c.Vk.Days.Length==1 && !c.VkData!.Contains("test-token"));
await Reject(()=>service.Deliver(c.Id,post.Id,new("publish",99),ct));
await Reject(()=>service.Deliver(c.Id,post.Id,new("queue",12345),ct));
await service.Mode(c.Id,new("auto"),ct);
await service.Tick(ct);
Require(handler.Sent==0);
await service.Deliver(c.Id,post.Id,new("queue",12345),ct);
await service.Mode(c.Id,new("manual"),ct);
Require(post.Delivery=="none");
await service.Mode(c.Id,new("auto"),ct);
await service.Deliver(c.Id,post.Id,new("queue",12345),ct);
post.PlannedAt=DateTime.UtcNow.AddMinutes(-1);
await db.SaveChangesAsync();
await service.Tick(ct);
await service.Tick(ct);
Require(handler.Sent==1 && post.Delivery=="published" && post.WallId==321);
await Reject(()=>service.Deliver(c.Id,post.Id,new("publish",12345),ct));

// A plan deletion races with claiming a queued job. Only one operation may succeed.
Require(await db.DeleteUnpublished(c.Id,post.Id,null,null,ct)==0);
var queued = new Post {CommunityId=c.Id, Body="test", State="approved", PlannedAt=DateTime.UtcNow.AddHours(1)};
db.Add(queued);
await db.SaveChangesAsync();
await service.Deliver(c.Id,queued.Id,new("queue",12345),ct);
queued.PlannedAt=DateTime.UtcNow.AddMinutes(-1);
await db.SaveChangesAsync();
await using (var other = new Store(new DbContextOptionsBuilder<Store>().UseNpgsql(cs.ConnectionString).Options))
{
    Require(await other.DeleteUnpublished(c.Id,queued.Id,"approved","none",ct)==0);
    Require(await other.DeleteUnpublished(c.Id,queued.Id,"approved","queued",ct)==1);
    queued.Delivery="sending";
    try { await db.SaveChangesAsync(); throw new Exception("Claimed a deleted post"); }
    catch (DbUpdateConcurrencyException) { db.Entry(queued).State=EntityState.Detached; }
}
await service.Tick(ct);
Require(handler.Sent==1 && !await db.Posts.AnyAsync(p=>p.Id==queued.Id));
var claimed = new Post {CommunityId=c.Id, Body="test", State="approved", Delivery="sending", PlannedAt=DateTime.UtcNow};
db.Add(claimed);
await db.SaveChangesAsync();
Require(await db.DeleteUnpublished(c.Id,claimed.Id,null,null,ct)==0);
claimed.Delivery="failed";
claimed.WallId=321;
await db.SaveChangesAsync();
Require(await db.DeleteUnpublished(c.Id,claimed.Id,null,null,ct)==0);
claimed.WallId=null;
await db.SaveChangesAsync();
Require(await db.DeleteUnpublished(c.Id,claimed.Id,"approved","failed",ct)==1);
db.Entry(claimed).State=EntityState.Detached;

var second = new Post {CommunityId=c.Id, Body="test", PlannedAt=DateTime.UtcNow.AddHours(1)};
db.Add(second);
await db.SaveChangesAsync();
await Reject(()=>service.Deliver(c.Id,second.Id,new("publish",12345),ct));
second.State="approved";
await db.SaveChangesAsync();
handler.Timeout=true;
await service.Deliver(c.Id,second.Id,new("publish",12345),ct);
Require(second.Delivery=="unknown" && handler.Sent==2);
Require(await db.DeleteUnpublished(c.Id,second.Id,null,null,ct)==0);
Console.WriteLine("PASS: atomic queue deletion, stale claim, sending, failed, unknown, published and wall ID guards");
await Reject(()=>service.Deliver(c.Id,second.Id,new("publish",12345),ct));
await service.Disconnect(c.Id,ct);
handler.DenyList=true;
handler.Timeout=false;
try { await service.List(ct); throw new Exception("Expected 1051"); }
catch (VkFailure e) when (e.VkCode==1051 && !e.Message.Contains("test-token")) {}
await Reject(()=>service.Link(new(12345,c.Id,true),ct));
var callsBeforeId=handler.StatsCalls;
await service.Link(new(12345,c.Id,false),ct);
Require(c.Vk?.Managed==false && !c.Vk.GroupKey && c.Vk.Group.Members==500 && await db.VkGrants.AnyAsync());
var denied=c.Vk!;
Require(handler.StatsCalls==callsBeforeId+1 && denied.StatsError!.Contains("1051") && denied.StatsUpdated==null);
Require(denied.Days.Single().Reach==234 && denied.Posts.Single().Likes==3 && c.VkError==null);
await Reject(()=>service.Mode(c.Id,new("auto"),ct));
// An existing ID link must recover in place even if groups.get still fails.
c.Vk=denied with { StatsError="Для статистики подключите группу из списка управляемых." };
await db.SaveChangesAsync();
Require(c.Vk!.StatsError!.Contains("Обновить"));
handler.DenyStats=false;
await service.Sync(c.Id,ct);
var synced=c.Vk!;
Require(handler.StatsCalls==callsBeforeId+5 && !synced.Managed && synced.StatsError==null && synced.StatsUpdated!=null);
Require(synced.Days.Single() is { Reach:234, Visitors:120, Subscribed:0, Unsubscribed:null });
await Reject(()=>service.Mode(c.Id,new("auto"),ct));
var dir=Directory.CreateTempSubdirectory();
try
{
    config["VK_GROUP_KEY_DIR"]=dir.FullName;
    var file=Path.Combine(dir.FullName,"12345.token");
    async Task CheckFailure(string expected)
    {
        try { await service.SetGroupKey(c.Id,new(12345,true),ct); }
        catch (VkFailure e) when (e.Message.Contains(expected) &&
            e.Message.Contains("--check 12345") && !e.Message.Contains("fake-group-key")) { return; }
        throw new Exception("Expected a specific local VK key error");
    }
    await CheckFailure("нет 12345.token");
    await File.WriteAllTextAsync(file,"");
    await CheckFailure("пуст");
    await File.WriteAllTextAsync(file,new string('x',8193));
    await CheckFailure("8192");
    await File.WriteAllTextAsync(file,"fake-group-key with spaces");
    await CheckFailure("без пробелов");
    File.Delete(file);
    File.CreateSymbolicLink(file, "missing-target");
    await CheckFailure("без символических ссылок");
    File.Delete(file);
    await File.WriteAllTextAsync(file,"fake-group-key");
    if (OperatingSystem.IsLinux())
    {
        File.SetUnixFileMode(file, UnixFileMode.None);
        try { await CheckFailure("нет доступа"); }
        finally { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }
    Console.WriteLine("PASS: missing, empty, oversized, malformed, symlink and unreadable VK key errors");
    handler.KeyId=999;
    await Reject(()=>service.SetGroupKey(c.Id,new(12345,true),ct));
    handler.KeyId=12345;
    handler.NoWall=true;
    await Reject(()=>service.SetGroupKey(c.Id,new(12345,true),ct));
    handler.NoWall=false;
    await service.SetGroupKey(c.Id,new(12345,true),ct);
    handler.DenyStats=true;
    await service.Sync(c.Id,ct);
    var saved=c.Vk!;
    Require(handler.StatsCalls==callsBeforeId+6 && saved.StatsGroupKey && handler.LastGroupKey && saved.StatsError!.Contains("1051") && saved.StatsUpdated==synced.StatsUpdated);
    Require(saved.Days.Single()==synced.Days.Single() && saved.WallError==null && saved.Posts.Single().Likes==3);
    Require(!c.VkData!.Contains("test-token") && !saved.Managed && c.VkError==null);
    Console.WriteLine("PASS: ID link stats denied, successful in-place refresh, saved reports after denial with publishing key");
    Require(c.Vk!.GroupKey && !JsonSerializer.Serialize(c).Contains("fake-group-key") && handler.Sent==2);
    var entered = new VkEnteredDay(12345,VkHistory.Today,157,null,0,4);
    await Reject(()=>service.SaveDay(c.Id,entered with { VkId=44 },ct));
    await Reject(()=>service.SaveDay(c.Id,entered with { Reach=-1 },ct));
    await service.SaveDay(c.Id,entered,ct);
    var statsFile=Path.Combine(dir.FullName,"12345.stats.token");
    await File.WriteAllTextAsync(statsFile,"stats-only");
    await service.Sync(c.Id,ct);
    Require(c.Vk!.StatsKey && c.Vk.GroupKey && c.Vk.StatsError==null && c.Vk.Days.Single().Reach==492);
    Require(!JsonSerializer.Serialize(c).Contains("stats-only") && !c.VkData!.Contains("stats-only"));
    Require(c.Vk.EnteredDays!.Single() is {Reach:157,Visitors:null,Subscribed:0,Unsubscribed:4});
    await service.SaveDay(c.Id,entered with {Reach=null,Subscribed=null,Unsubscribed=null},ct);
    Require(c.Vk!.EnteredDays!.Length==0);
    File.Delete(statsFile);
    await service.Sync(c.Id,ct);
    Require(!c.Vk!.StatsKey && c.Vk.StatsError!.Contains("1051") && c.Vk.Days.Single().Reach==492);
    Require(!await db.VkReports.AnyAsync(x=>x.CommunityId==c.Id && x.Source=="manual"));
    handler.DenyStats=false;
    c.VkMode="sync"; c.NextSync=DateTime.UtcNow.AddMinutes(-1);
    await db.SaveChangesAsync();
    await service.Tick(ct);
    Require(c.NextSync>DateTime.UtcNow.AddMinutes(58) && c.Vk!.StatsGroupKey && handler.LastGroupKey &&
        c.Vk.Days.Single().Reach==234 && c.Vk.StatsError==null);
    Require(await db.VkReports.CountAsync(x=>x.CommunityId==c.Id)==1);
    await service.Mode(c.Id,new("manual"),ct);
    Console.WriteLine("PASS: grouped daily history, hourly sync, token isolation, manual values and saved reports after 1051");
    var manual=new Post {CommunityId=c.Id, Body="test", State="approved", PlannedAt=DateTime.UtcNow.AddHours(2)};
    db.Add(manual);
    await db.SaveChangesAsync();
    handler.KeyId=999;
    await service.Deliver(c.Id,manual.Id,new("publish",12345),ct);
    Require(manual.Delivery=="failed" && handler.Sent==2);
    handler.KeyId=12345;
    await service.Deliver(c.Id,manual.Id,new("publish",12345),ct);
    Require(manual.Delivery=="published" && handler.Sent==3);
    await service.Mode(c.Id,new("auto"),ct);
    var missed=new Post {CommunityId=c.Id,Body="test",State="approved",PlannedAt=DateTime.UtcNow.AddMinutes(-1)};
    db.Add(missed);
    await db.SaveChangesAsync();
    await service.Tick(ct);
    Require(handler.Sent==3 && missed.Delivery=="none");
    var queue=new VkSend("queue",12345,DateTimeOffset.UtcNow.AddMinutes(2),"none");
    await Reject(()=>service.Deliver(c.Id,missed.Id,queue with { PlannedAt=DateTimeOffset.UtcNow.AddHours(-1) },ct));
    await Reject(()=>service.Deliver(c.Id,missed.Id,queue with { ExpectedDelivery="failed" },ct));
    var binding=c.VkBinding;
    c.VkBinding="wrong-owner";
    await Reject(()=>service.Deliver(c.Id,missed.Id,queue,ct));
    c.VkBinding=binding;
    // Put back the original expired read token. The verified group handles the write.
    var grant=await db.VkGrants.SingleAsync();
    grant.Encrypted=before;
    await db.SaveChangesAsync();
    await service.Deliver(c.Id,missed.Id,queue,ct);
    missed.PlannedAt=DateTime.UtcNow.AddSeconds(-2);
    await db.SaveChangesAsync();
    handler.PermissionFailures=3;
    await service.Tick(ct);
    Require(missed.Delivery=="failed" && missed.DeliveryError!.Contains("groups.getTokenPermissions") &&
        missed.DeliveryError.Contains("503") && !missed.DeliveryError.Contains("fake-group-key") && handler.Sent==3);
    await service.Tick(ct);
    Require(handler.Sent==3 && handler.PermissionFailures==0);

    var retry=queue with { PlannedAt=DateTimeOffset.UtcNow.AddSeconds(2), ExpectedDelivery="failed" };
    await service.Deliver(c.Id,missed.Id,retry,ct);
    Require(missed.Delivery=="queued" && missed.DeliveryError==null && missed.PlannedAt==retry.PlannedAt!.Value.UtcDateTime);
    handler.PermissionFailures=1;
    // Exercise the real background timer in a fresh service scope, with no network access to VK.
    await using (var services=new ServiceCollection()
        .AddDbContext<Store>(options=>options.UseNpgsql(cs.ConnectionString))
        .AddSingleton(auth).AddSingleton(client).AddScoped<VkService>().BuildServiceProvider())
    using (var scheduler=new VkScheduler(services.GetRequiredService<IServiceScopeFactory>(),auth,NullLogger<VkScheduler>.Instance))
    {
        await scheduler.StartAsync(ct);
        for (var i=0; i<80; i++)
        {
            await Task.Delay(250);
            if (await db.Posts.AsNoTracking().AnyAsync(p=>p.Id==missed.Id && p.Delivery=="published")) break;
        }
        await scheduler.StopAsync(ct);
    }
    await db.Entry(missed).ReloadAsync();
    await service.Tick(ct);
    Require(missed.Delivery=="published" && missed.WallId==321 && handler.Sent==4 && handler.Refreshes==1);
    Require(handler.PermissionFailures==0);
    await Reject(()=>service.Deliver(c.Id,missed.Id,retry,ct));
    Console.WriteLine("PASS: scheduled group post on timer, transient check retry, no user token refresh or duplicate post");
    await service.SetGroupKey(c.Id,new(12345,false),ct);
    Require(!c.Vk!.GroupKey && c.VkMode=="manual");
    Console.WriteLine("PASS: groups.get 1051, public import, community wall permission, identity and explicit delivery");
}
finally { dir.Delete(true); }
await service.Disconnect(null,ct);
Require(!await db.VkGrants.AnyAsync() && c.Vk==null && c.NextSync==null && await db.Posts.CountAsync()==4);
config["VK_CLIENT_ID"]=config["VK_REDIRECT_URI"]="";
config["VK_SERVICE_TOKEN"]="test-token";
var callsBeforeService=handler.StatsCalls;
await service.Link(new(12345,c.Id,false),ct);
Require(c.Vk?.Managed==false && c.Vk.StatsError!.Contains("Сервисный ключ") && handler.StatsCalls==callsBeforeService);
await Reject(()=>service.Mode(c.Id,new("auto"),ct));
Require(handler.Sent==4);
Console.WriteLine("PASS: v1 migration, OAuth state, PKCE, refresh, binding, stats permissions, queue, deduplication, uncertain delivery, disconnect, read-only");

sealed class FakeVk : HttpMessageHandler
{
    public string Challenge="";
    public int Sent, Refreshes, StatsCalls, PermissionFailures;
    public List<int> Spans=new();
    public bool LastGroupKey;
    public bool DenyStats,Timeout,DenyList,NoWall;
    public long KeyId;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        var uri=request.RequestUri!;
        if (uri.Query!="" || request.Method!=HttpMethod.Post) throw new Exception("Expected form POST");
        var form=QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
        HttpResponseMessage Ok(object obj)=>new(HttpStatusCode.OK){Content=JsonContent.Create(obj)};
        if (uri.AbsoluteUri=="https://id.vk.com/oauth2/auth")
        {
            var refresh=form["grant_type"]=="refresh_token";
            if (refresh) Refreshes++;
            else if (Challenge!=WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))))
                throw new Exception("Invalid PKCE");
            return Ok(new {access_token="test-token",refresh_token="test-token-r",expires_in=refresh?3600:5,
                user_id=77,state=form["state"].ToString(),scope="groups"});
        }
        if (uri.Host!="api.vk.com") throw new Exception("Unexpected destination");
        if (uri.AbsolutePath=="/method/partnerStats.getGeneralStatsByPeriod")
        {
            StatsCalls++;
            var token=form["access_token"].ToString();
            LastGroupKey=token=="fake-group-key";
            if (token is not ("test-token" or "fake-group-key" or "stats-only") ||
                form["owner_id"]!="-12345" || form["interval"]!="day" ||
                form.ContainsKey("filters") || form.ContainsKey("fields") || form["v"]!="5.199")
                throw new Exception("Invalid stats request");
            long start=long.Parse(form["timestamp_from"].ToString()), end=long.Parse(form["timestamp_to"].ToString());
            var days=(int)((end-start)/86400)+1;
            if ((start+10800)%86400!=0 || days>28 || end<start)
                throw new Exception("Invalid daily boundaries");
            Spans.Add(days);
            if (DenyStats && token!="stats-only") return Ok(new {error=new {error_code=1051,error_msg="test-token"}});
            var yesterday=new DateTimeOffset(VkHistory.Today.AddDays(-1).ToDateTime(TimeOnly.MinValue),VkClient.Moscow).ToUnixTimeSeconds();
            if (yesterday<start || yesterday>end) return Ok(new {response=Array.Empty<object>()});
            return Ok(new {response=new[]{new {period_from=yesterday,owner=new {
                reach=new {all=token=="stats-only"?492:234},visitors=120,subscribe_action=0}}}});
        }
        if (form["access_token"]=="fake-group-key")
        {
            if (uri.AbsolutePath=="/method/groups.getTokenPermissions" && PermissionFailures>0)
            {
                PermissionFailures--;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable){Content=new StringContent("fake-group-key")};
            }
            if (uri.AbsolutePath=="/method/groups.getTokenPermissions")
                return Ok(new {response=new {permissions=new[]{new {name=NoWall?"photos":"wall"}}}});
            if (uri.AbsolutePath=="/method/groups.getById" && !form.ContainsKey("group_ids") && !form.ContainsKey("group_id"))
                return Ok(new {response=new {groups=new[]{new {id=KeyId}}}});
            if (uri.AbsolutePath!="/method/wall.post") throw new Exception("Unexpected use of group token");
        }
        else if (form["access_token"]!="test-token" || DenyList && uri.AbsolutePath=="/method/wall.post")
            throw new Exception("Wrong credential");
        if (DenyList && uri.AbsolutePath=="/method/groups.get")
            return Ok(new {error=new {error_code=1051,error_msg="test-token"}});
        var group=new { id=12345,name="Group",photo_100="https://sun.userapi.com/avatar",members_count=500,description="Home" };
        switch (uri.AbsolutePath)
        {
            case "/method/groups.search" when form["q"]=="example":
                return Ok(new {response=new {items=new[]{new {id=777,name="Example",is_closed=0},new {id=778,name="Closed",is_closed=1}}}});
            case "/method/groups.getById" when form["group_ids"]=="777" || form["group_ids"]=="778":
                return Ok(new {response=new {groups=new[]{new {id=777,name="Example",is_closed=0,members_count=50},new {id=778,name="Closed",is_closed=1,members_count=10}}}});
            case "/method/wall.get" when form["owner_id"]=="-777":
                return Ok(new {response=new {items=new[]{new {owner_id=-777,id=2,text="example",date=1700000000}}}});
            case "/method/groups.get" when form["filter"]=="editor":return Ok(new { response=new {count=1,items=new[]{group}}});
            case "/method/groups.getById":return Ok(new {response=new {groups=new[]{group}}});
            case "/method/wall.get":return Ok(new {response=new {items=new[]{new {owner_id=-12345,id=1,date=1700000000,likes=new {count=3}}}}});
            case "/method/wall.post" when form["owner_id"]=="-12345" && form["from_group"]=="1"
                && form["message"]=="test" && form["guid"].ToString().Length==32:
                Sent++;
                if (Timeout) throw new TaskCanceledException();
                return Ok(new {response=new {post_id=321}});
            default:throw new Exception("Unexpected VK request");
        }
    }
}
