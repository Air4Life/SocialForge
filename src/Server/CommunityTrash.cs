using Microsoft.EntityFrameworkCore;

public record TrashRequest(int Days);
public record TrashConfirmation(Guid TrashId,string? Name=null);

public static class CommunityTrash
{
    public static Task Upgrade(Store db)=>db.Database.ExecuteSqlRawAsync("""
        ALTER TABLE "Communities"
          ADD COLUMN IF NOT EXISTS "RemovedAt" timestamptz,
          ADD COLUMN IF NOT EXISTS "PurgeAt" timestamptz,
          ADD COLUMN IF NOT EXISTS "TrashId" uuid;
        CREATE INDEX IF NOT EXISTS "TrashDeadline" ON "Communities" ("PurgeAt") WHERE "PurgeAt" IS NOT NULL;
        """);

    static IQueryable<Community> Trash(Store db)=>db.Communities.IgnoreQueryFilters()
        .Where(c=>c.PurgeAt!=null && c.TrashId!=null);

    public static Task<bool> Reserved(Store db,long vkId,CancellationToken ct)=>
        Trash(db).AnyAsync(c=>c.VkId==vkId,ct);

    public const string ReservedMessage="Этот ID ВК в корзине. В разделе «Сообщества» восстановите карточку или удалите её навсегда.";

    // All dependent tables have ON DELETE CASCADE. Only delete the matching generation of the trash entry.
    public static Task<int> Sweep(Store db,DateTime now,CancellationToken ct)=>
        Trash(db).Where(c=>c.PurgeAt<=now).ExecuteDeleteAsync(ct);

    public static async Task<bool> Archive(Store db,Guid id,int days,CancellationToken ct)
    {
        if(days is <1 or >365)return false;
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var c=await db.Communities.SingleOrDefaultAsync(x=>x.Id==id,ct);
        if(c==null)return false;
        var now=DateTime.UtcNow;
        c.RemovedAt=now;
        c.PurgeAt=now.AddDays(days);
        c.TrashId=Guid.NewGuid();
        c.IntervalHours=0;
        c.NextCheck=null;
        c.VkMode="manual";
        c.NextSync=null;
        c.VkBinding=null;
        c.VkError=null;
        if(c.Vk is {} snapshot)c.Vk=snapshot with {Managed=false,GroupKey=false};
        await Rivals.Pause(db,id,ct);
        await db.Posts.Where(p=>p.CommunityId==id && p.Delivery=="queued")
            .ExecuteUpdateAsync(s=>s.SetProperty(p=>p.Delivery,"none"),ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public static Task<int> Restore(Store db,Guid id,Guid trashId,CancellationToken ct)=>
        Trash(db).Where(c=>c.Id==id && c.TrashId==trashId && c.PurgeAt>DateTime.UtcNow)
            .ExecuteUpdateAsync(s=>s.SetProperty(c=>c.PurgeAt,(DateTime?)null)
                .SetProperty(c=>c.RemovedAt,(DateTime?)null).SetProperty(c=>c.TrashId,(Guid?)null),ct);

    public static void Map(RouteGroupBuilder api)
    {
        var routes=api.MapGroup("/communities");
        routes.MapGet("/trash",(Store db,CancellationToken ct)=>Trash(db).AsNoTracking()
            .OrderBy(c=>c.PurgeAt).Select(c=>new {c.Id,c.Name,c.VkId,c.TrashId,c.RemovedAt,c.PurgeAt}).ToListAsync(ct));

        // Use the same gate as the VK scheduler and manual send, including the network request.
        routes.MapPost("/{id:guid}/trash",async (Guid id,TrashRequest input,Store db,VkAuth auth,CancellationToken ct)=>{
            if(input.Days is <1 or >365)return Results.BadRequest();
            await auth.Gate.WaitAsync(ct);
            try { return await Archive(db,id,input.Days,ct)?Results.NoContent():Results.NotFound(); }
            catch(DbUpdateConcurrencyException){return Results.Conflict();}
            finally {auth.Gate.Release();}
        });
        routes.MapPost("/{id:guid}/restore",async (Guid id,TrashConfirmation input,Store db,CancellationToken ct)=>
            await Restore(db,id,input.TrashId,ct)==1?Results.NoContent():Results.Conflict());
        routes.MapPost("/{id:guid}/purge",async (Guid id,TrashConfirmation input,Store db,CancellationToken ct)=>{
            var count=await Trash(db).Where(c=>c.Id==id && c.TrashId==input.TrashId && c.Name==input.Name)
                .ExecuteDeleteAsync(ct);
            return count==1?Results.NoContent():Results.Conflict();
        });
    }
}
