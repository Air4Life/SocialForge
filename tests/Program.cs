using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

static void Require(bool ok) { if (!ok) throw new Exception("VK assertion failed"); }
static async Task Reject(Func<Task> act)
{
    try { await act(); } catch (VkFailure) { return; }
    throw new Exception("Expected rejection");
}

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
    DROP TABLE "VkGrants";
    ALTER TABLE "Communities" DROP COLUMN "VkBinding", DROP COLUMN "VkMode", DROP COLUMN "VkData",
        DROP COLUMN "NextSync", DROP COLUMN "VkError";
    ALTER TABLE "Posts" DROP COLUMN "Delivery", DROP COLUMN "WallId", DROP COLUMN "DeliveryError";
    """);
await VkSchema.Upgrade(db);
await VkSchema.Upgrade(db);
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
Require(!before.Contains("test-token") && !JsonSerializer.Serialize(await auth.Status(db,ct)).Contains("test-token"));
Require((await service.List(ct)).Single().Id==12345);
Require(handler.Refreshes==1 && before!=(await db.VkGrants.SingleAsync()).Encrypted);
await Reject(()=>service.Link(new(888,c.Id,true),ct));
Require(await service.Link(new(12345,c.Id,true),ct)==c.Id);
Require(c.Vk!.Group.Members==500 && c.Vk.Group.Photo!=null && c.Vk.Posts.Single().Likes==3 && c.Vk.Days.Single().Reach==234);
handler.DenyStats=true;
await service.Sync(c.Id,ct);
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

var second = new Post {CommunityId=c.Id, Body="test", PlannedAt=DateTime.UtcNow.AddHours(1)};
db.Add(second);
await db.SaveChangesAsync();
await Reject(()=>service.Deliver(c.Id,second.Id,new("publish",12345),ct));
second.State="approved";
await db.SaveChangesAsync();
handler.Timeout=true;
await service.Deliver(c.Id,second.Id,new("publish",12345),ct);
Require(second.Delivery=="unknown" && handler.Sent==2);
await Reject(()=>service.Deliver(c.Id,second.Id,new("publish",12345),ct));
await service.Disconnect(null,ct);
Require(!await db.VkGrants.AnyAsync() && c.Vk==null && c.NextSync==null && await db.Posts.CountAsync()==2);
config["VK_CLIENT_ID"]=config["VK_REDIRECT_URI"]="";
config["VK_SERVICE_TOKEN"]="test-token";
await service.Link(new(12345,c.Id,false),ct);
Require(c.Vk?.Managed==false);
await Reject(()=>service.Mode(c.Id,new("auto"),ct));
Require(handler.Sent==2);
Console.WriteLine("PASS: v1 migration, OAuth state, PKCE, refresh, binding, stats permissions, queue, deduplication, uncertain delivery, disconnect, read-only");

sealed class FakeVk : HttpMessageHandler
{
    public string Challenge="";
    public int Sent, Refreshes;
    public bool DenyStats,Timeout;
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
        if (uri.Host!="api.vk.com" || form["access_token"]!="test-token") throw new Exception("Unexpected destination");
        var group=new { id=12345,name="Group",photo_100="https://sun.userapi.com/avatar",members_count=500,description="Home" };
        switch (uri.AbsolutePath)
        {
            case "/method/groups.get" when form["filter"]=="editor":return Ok(new { response=new {count=1,items=new[]{group}}});
            case "/method/groups.getById":return Ok(new {response=new {groups=new[]{group}}});
            case "/method/wall.get":return Ok(new {response=new {items=new[]{new {owner_id=-12345,id=1,date=1700000000,likes=new {count=3}}}}});
            case "/method/stats.get":
                if (DenyStats) return Ok(new {error=new {error_code=1051,error_msg="test-token"}});
                return Ok(new {response=new[]{new {period_from=1700000000,reach=new {reach=234}}}});
            case "/method/wall.post" when form["owner_id"]=="-12345" && form["from_group"]=="1"
                && form["message"]=="test" && form["guid"].ToString().Length==32:
                Sent++;
                if (Timeout) throw new TaskCanceledException();
                return Ok(new {response=new {post_id=321}});
            default:throw new Exception("Unexpected VK request");
        }
    }
}
