using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Serialization;

public sealed class Rival
{
    public Guid CommunityId {get;set;}
    public long VkId {get;set;}
    public string Name {get;set;}="";
    public long? Members {get;set;}
    public long? PreviousMembers {get;set;}
    public DateTime? PreviousAt {get;set;}
    public DateTime Updated {get;set;}
    public int Hours {get;set;}
    public DateTime? Next {get;set;}
    public string? Error {get;set;}
    [JsonIgnore] public string Snapshot {get;set;}="[]";
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public WallEntry[] Posts=>JsonSerializer.Deserialize<WallEntry[]>(Snapshot)??[];
}

public record RivalSearch(string Query);
public record RivalCommand(long VkId,string Action,int Hours=0);

public static class Rivals
{
    public static Task Upgrade(Store db)=>db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "Rivals" (
          "CommunityId" uuid NOT NULL REFERENCES "Communities"("Id") ON DELETE CASCADE,
          "VkId" bigint NOT NULL, "Name" text NOT NULL, "Members" bigint, "PreviousMembers" bigint,
          "PreviousAt" timestamptz, "Updated" timestamptz NOT NULL, "Hours" integer NOT NULL,
          "Next" timestamptz, "Error" text, "Snapshot" text NOT NULL,
          PRIMARY KEY ("CommunityId","VkId"));
        CREATE INDEX IF NOT EXISTS "RivalsDue" ON "Rivals" ("Next") WHERE "Next" IS NOT NULL;
        """);

    public static Task Pause(Store db,Guid? id,CancellationToken ct)=>db.Rivals
        .Where(x=>id==null || x.CommunityId==id).ExecuteUpdateAsync(s=>s
            .SetProperty(x=>x.Hours,0).SetProperty(x=>x.Next,(DateTime?)null),ct);

    public static async Task Refresh(Store db,VkAuth auth,VkClient client,Rival row,CancellationToken ct)
    {
        var access=await auth.Access(db,client,ct);
        var group=await client.Profile(access,row.VkId,ct,publicOnly:true);
        var posts=await client.Wall(access,row.VkId,ct);
        if(row.Updated!=default){row.PreviousAt=row.Updated;row.PreviousMembers=row.Members;}
        row.Name=group.Name;
        row.Members=group.Members;
        row.Updated=DateTime.UtcNow;
        row.Error=null;
        row.Snapshot=JsonSerializer.Serialize(posts.OrderByDescending(p=>p.Date).Take(20)
            .Select(p=>p with {Text=string.Concat(p.Text.EnumerateRunes().Take(240))}));
    }

    // Called under the same VK gate, after scheduled deliveries and the owner's sync.
    public static async Task Tick(Store db,VkAuth auth,VkClient client,CancellationToken ct)
    {
        var row=await db.Rivals.Where(x=>x.Hours>0 && x.Next<=DateTime.UtcNow).OrderBy(x=>x.Next).FirstOrDefaultAsync(ct);
        if(row==null)return;
        try {await Refresh(db,auth,client,row,ct);}
        catch(VkFailure ex){row.Error=ex.Message;}
        row.Next=DateTime.UtcNow.AddHours(row.Hours);
        await db.SaveChangesAsync(ct);
    }

    public static void Map(RouteGroupBuilder vk)
    {
        var routes=vk.MapGroup("/{id:guid}/rivals");
        routes.MapGet("",(Guid id,Store db,CancellationToken ct)=>db.Rivals.AsNoTracking()
            .Where(x=>x.CommunityId==id).OrderBy(x=>x.Name).ToListAsync(ct));
        routes.MapPost("/search",async (Guid id,RivalSearch input,Store db,VkAuth auth,VkClient client,CancellationToken ct)=>{
            var q=input.Query?.Trim();
            if(q is not {Length:>=2 and <=100})throw new VkFailure("Введите от 2 до 100 символов.");
            var c=await db.Communities.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct)??throw new VkFailure("Карточка недоступна.");
            var result=await client.Search(await auth.Access(db,client,ct),q,ct);
            return result.Where(g=>g.Id!=c.VkId);
        });
        routes.MapPost("",async (Guid id,RivalCommand input,Store db,VkAuth auth,VkClient client,CancellationToken ct)=>{
            var c=await db.Communities.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct)??throw new VkFailure("Карточка недоступна.");
            if(input.VkId is <1 or >9007199254740991 || input.Hours is not (0 or 6 or 24))
                throw new VkFailure("Проверьте ID и период.");
            var row=await db.Rivals.SingleOrDefaultAsync(x=>x.CommunityId==id && x.VkId==input.VkId,ct);
            if(input.Action=="add"){
                if(input.VkId==c.VkId)throw new VkFailure("Это ваше сообщество.");
                if(row!=null)throw new VkFailure("Уже в списке наблюдения.");
                if(await db.Rivals.CountAsync(x=>x.CommunityId==id,ct)>=10)throw new VkFailure("В списке уже 10 сообществ.");
                row=new Rival {CommunityId=id,VkId=input.VkId};
                await Refresh(db,auth,client,row,ct);
                db.Rivals.Add(row);
            }
            else if(row==null)throw new VkFailure("Обновите список наблюдения.");
            else if(input.Action=="remove")db.Rivals.Remove(row);
            else if(input.Action=="refresh")await Refresh(db,auth,client,row,ct);
            else if(input.Action=="schedule"){
                row.Hours=input.Hours;
                row.Next=row.Hours>0?DateTime.UtcNow.AddHours(row.Hours):null;
            }
            else throw new VkFailure("Неизвестное действие.");
            await db.SaveChangesAsync(ct);
            return new {ok=true};
        });
    }
}
