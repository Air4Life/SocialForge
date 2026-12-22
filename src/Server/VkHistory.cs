using System.Text.Json;
using Microsoft.EntityFrameworkCore;

public sealed class VkDailyReport
{
    public Guid CommunityId { get; set; }
    public long VkId { get; set; }
    public DateOnly Day { get; set; }
    public required string Source { get; set; }
    public DateTime UpdatedAt { get; set; }
    public long? Reach { get; set; }
    public long? Visitors { get; set; }
    public long? Subscribed { get; set; }
    public long? Unsubscribed { get; set; }
    public long? Subscribers { get; set; }
    public long? Views { get; set; }
    public long? ReachSubscribers { get; set; }
    public long? ReachViral { get; set; }
    public long? ViewsSubscribers { get; set; }
    public long? ViewsViral { get; set; }
    public string? Content { get; set; }

    public void Set(VkDay day, DateTime updated)
    {
        UpdatedAt=updated;
        Reach=day.Reach;
        Visitors=day.Visitors;
        Subscribed=day.Subscribed;
        Unsubscribed=day.Unsubscribed;
        Subscribers=day.Subscribers;
        Views=day.Views;
        ReachSubscribers=day.ReachSubscribers;
        ReachViral=day.ReachViral;
        ViewsSubscribers=day.ViewsSubscribers;
        ViewsViral=day.ViewsViral;
        // Persist only the typed counters, never a raw VK response.
        Content=day.Content == null ? null : JsonSerializer.Serialize(day.Content);
    }

    public VkDay Summary() => new(Day.ToDateTime(TimeOnly.MinValue,DateTimeKind.Utc),Reach,Visitors,
        Subscribed,Unsubscribed,Subscribers,Views,ReachSubscribers,ReachViral,ViewsSubscribers,ViewsViral);
}

public static class VkHistory
{
    public const int Window = 90;
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.Add(VkClient.Moscow));

    public static async Task Upgrade(Store db)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            SELECT pg_advisory_xact_lock(714610201);
            CREATE TABLE IF NOT EXISTS "VkReports" (
              "CommunityId" uuid NOT NULL REFERENCES "Communities"("Id") ON DELETE CASCADE,
              "VkId" bigint NOT NULL, "Day" date NOT NULL, "Source" text NOT NULL,
              "UpdatedAt" timestamptz NOT NULL, "Reach" bigint, "Visitors" bigint,
              "Subscribed" bigint, "Unsubscribed" bigint, "Subscribers" bigint, "Views" bigint,
              "ReachSubscribers" bigint, "ReachViral" bigint, "ViewsSubscribers" bigint,
              "ViewsViral" bigint, "Content" jsonb,
              PRIMARY KEY ("CommunityId","VkId","Day","Source"));
            """);
        if (await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "SchemaVersions" VALUES (3) ON CONFLICT DO NOTHING
            """) == 1)
        {
            var linked=await db.Communities.Where(c=>c.VkData!=null).ToListAsync();
            foreach (var c in linked)
            {
                if (c.Vk is not { } vk || c.VkId != vk.Group.Id) continue;
                var legacy=vk.Days.Select(d=>d with {Date=d.Date.Add(VkClient.Moscow).Date}).ToArray();
                await StoreDays(db,c.Id,vk.Group.Id,"legacy",legacy,vk.StatsUpdated??vk.Updated,default);
                await StoreDays(db,c.Id,vk.Group.Id,"manual",vk.EnteredDays??[],vk.Updated,default);
                c.Vk=vk with { Days=legacy, StatsError="Нажмите «Обновить», чтобы загрузить историю ВК." };
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        await tx.CommitAsync();
    }

    // Staged with the community snapshot and committed by the caller in a single SaveChanges.
    public static async Task StoreDays(Store db,Guid id,long vkId,string source,VkDay[] days,
        DateTime updated,CancellationToken ct)
    {
        if (days.Length==0) return;
        var dates=days.Select(d=>DateOnly.FromDateTime(d.Date)).Distinct().ToArray();
        var existing=await db.VkReports.Where(x=>x.CommunityId==id && x.VkId==vkId &&
            x.Source==source && dates.Contains(x.Day)).ToDictionaryAsync(x=>x.Day,ct);
        foreach (var day in days)
        {
            var date=DateOnly.FromDateTime(day.Date);
            if (!existing.TryGetValue(date,out var row))
            {
                row=new() {CommunityId=id,VkId=vkId,Day=date,Source=source};
                existing.Add(date,row);
                db.VkReports.Add(row);
            }
            row.Set(day,updated);
        }
    }

    // Include the preceding interval of equal length. Keep one official report per Moscow day.
    public static async Task<VkDay[]> Analytics(Store db,Guid id,long vkId,DateOnly from,DateOnly to,CancellationToken ct)
    {
        var start=from.AddDays(from.DayNumber-to.DayNumber-1);
        var rows=await db.VkReports.AsNoTracking()
            .Where(x=>x.CommunityId==id && x.VkId==vkId && x.Day>=start && x.Day<=to && x.Source!="manual")
            .OrderBy(x=>x.Day).ThenByDescending(x=>x.Source=="partner").ToListAsync(ct);
        return rows.DistinctBy(x=>x.Day).Select(x=>x.Summary() with {
            Content=x.Content==null ? null : JsonSerializer.Deserialize<Dictionary<string,VkContent>>(x.Content)
        }).ToArray();
    }

    public static async Task<VkDay[]> Read(Store db, Guid id, long vkId, CancellationToken ct, bool manual=false)
    {
        var start=Today.AddDays(manual ? -6 : 1-Window);
        var stored=await db.VkReports.AsNoTracking().Where(x=>x.CommunityId==id && x.VkId==vkId &&
            x.Day>=start && (manual ? x.Source=="manual" : x.Source!="manual"))
            .OrderByDescending(x=>x.Day).ThenByDescending(x=>x.Source=="partner").ToListAsync(ct);
        return stored.DistinctBy(x=>x.Day).Select(x=>x.Summary()).ToArray();
    }
}
