using Microsoft.EntityFrameworkCore;
using Quartz;

[DisallowConcurrentExecution]
public sealed class PlanWorker(Store db) : IJob
{
    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;
        var now = DateTime.UtcNow;
        await CommunityTrash.Sweep(db,now,ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Database row locks also serialize multiple worker processes.
        var due = await db.Communities.FromSqlInterpolated($"""
            SELECT * FROM "Communities"
            WHERE "PurgeAt" IS NULL AND "NextCheck" <= {now} AND "IntervalHours" > 0
            ORDER BY "NextCheck" LIMIT 50 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        foreach (var group in due)
        {
            db.Checks.Add(new PlanCheck { CommunityId = group.Id, Scheduled = true });
            // A missed period results in one check, even after long downtime.
            group.NextCheck = now.AddHours(group.IntervalHours);
        }
        await db.SaveChangesAsync(ct);

        var queue = await db.Checks.FromSqlRaw("""
            SELECT q.* FROM "Checks" q JOIN "Communities" c ON c."Id"=q."CommunityId"
            WHERE q."FinishedAt" IS NULL AND c."PurgeAt" IS NULL
            ORDER BY q."CreatedAt" LIMIT 50 FOR UPDATE OF q SKIP LOCKED
            """).ToListAsync(ct);
        var until = now.AddDays(3);
        foreach (var run in queue)
        {
            var posts = db.Posts.Where(p => p.CommunityId == run.CommunityId);
            run.Approved = await posts.CountAsync(p => p.State == "approved" && p.Delivery != "published"
                && p.PlannedAt >= now && p.PlannedAt < until, ct);
            run.Waiting = await posts.CountAsync(p => p.State == "review", ct);
            run.FinishedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await Growth.Tick(db,ct);
        await File.WriteAllTextAsync("/tmp/heartbeat", now.ToString("O"), ct);
    }
}
