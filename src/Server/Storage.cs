using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using System.Text.Json.Serialization;

public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
{
    public DbSet<Community> Communities => Set<Community>();
    public DbSet<AssistantTurn> AssistantTurns => Set<AssistantTurn>();
    public DbSet<Learning> Learnings => Set<Learning>();
    public DbSet<Rival> Rivals => Set<Rival>();
    public DbSet<GrowthTask> GrowthTasks => Set<GrowthTask>();
    public DbSet<Insight> Insights => Set<Insight>();
    public DbSet<VkDailyReport> VkReports => Set<VkDailyReport>();
    public DbSet<VkGrant> VkGrants => Set<VkGrant>();
    public DbSet<Post> Posts => Set<Post>();
    public DbSet<PlanCheck> Checks => Set<PlanCheck>();

    public Task<int> DeleteUnpublished(Guid communityId, Guid postId, string? state, string? delivery, CancellationToken ct)
    {
        // The scheduler claims delivery by saving "sending" before it contacts wall.post.
        // Test eligibility and remove the row (including its queue entry) in one statement.
        var posts = Posts.Where(p => p.CommunityId == communityId && p.Id == postId && p.WallId == null
            && (p.State == "draft" || p.State == "review" || p.State == "approved")
            && (p.Delivery == "none" || p.Delivery == "failed" || p.Delivery == "queued"));
        if (state != null) posts = posts.Where(p => p.State == state);
        if (delivery != null) posts = posts.Where(p => p.Delivery == delivery);
        return posts.ExecuteDeleteAsync(ct);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Community>().HasQueryFilter(c=>c.PurgeAt==null);
        b.Entity<Community>().Property(c=>c.TrashId).IsConcurrencyToken();
        b.Entity<Post>().HasQueryFilter(x=>Communities.Any(c=>c.Id==x.CommunityId));
        b.Entity<PlanCheck>().HasQueryFilter(x=>Communities.Any(c=>c.Id==x.CommunityId));
        b.Entity<AssistantTurn>().HasQueryFilter(x=>Communities.Any(c=>c.Id==x.CommunityId));
        b.Entity<Learning>().HasOne<Community>().WithMany().HasForeignKey(x=>x.CommunityId);
        b.Entity<Learning>().HasQueryFilter(x=>Communities.Any(c=>c.Id==x.CommunityId));
        b.Entity<Rival>().HasKey(x=>new {x.CommunityId,x.VkId});
        b.Entity<Rival>().HasOne<Community>().WithMany().HasForeignKey(x=>x.CommunityId);
        b.Entity<Rival>().HasQueryFilter(x=>Communities.Any(c=>c.Id==x.CommunityId && c.VkId!=x.VkId));
        b.Entity<GrowthTask>().HasQueryFilter(x=>Communities.Any(c=>c.Id==x.CommunityId));
        b.Entity<GrowthTask>().HasOne<Community>().WithMany().HasForeignKey(x=>x.CommunityId);
        b.Entity<GrowthTask>().HasOne<Insight>().WithMany().HasForeignKey(x=>x.ReportId);
        b.Entity<GrowthTask>().Property(x=>x.Revision).IsConcurrencyToken();
        b.Entity<Post>().HasOne<GrowthTask>().WithMany().HasForeignKey(x=>x.GrowthId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Insight>().HasQueryFilter(x=>Communities.Any(c=>c.Id==x.CommunityId));
        b.Entity<VkDailyReport>().HasQueryFilter(x=>Communities.Any(c=>c.Id==x.CommunityId));
        b.Entity<Community>().HasIndex(x => x.VkId).IsUnique();
        b.Entity<Community>().HasIndex(x => x.NextCheck);
        b.Entity<Post>().HasOne<Community>().WithMany().HasForeignKey(x => x.CommunityId);
        b.Entity<Post>().HasIndex(x => new { x.CommunityId, x.PlannedAt });
        b.Entity<AssistantTurn>().HasOne<Community>().WithMany().HasForeignKey(x=>x.CommunityId);
        b.Entity<Insight>().HasOne<Community>().WithMany().HasForeignKey(x=>x.CommunityId);
        b.Entity<Insight>().Property(x=>x.Done).IsConcurrencyToken();
        var reports = b.Entity<VkDailyReport>();
        reports.HasKey(x => new { x.CommunityId, x.VkId, x.Day, x.Source });
        reports.HasOne<Community>().WithMany().HasForeignKey(x => x.CommunityId);
        reports.Property(x => x.Content).HasColumnType("jsonb");
        b.Entity<VkGrant>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<Post>().Property(x => x.Delivery).IsConcurrencyToken();
        b.Entity<Post>().Property(x => x.State).IsConcurrencyToken();
        b.Entity<PlanCheck>().HasOne<Community>().WithMany().HasForeignKey(x => x.CommunityId);
        b.Entity<PlanCheck>().HasIndex(x => new {x.CommunityId, x.CreatedAt});
        b.Entity<PlanCheck>().HasIndex(x => x.FinishedAt);
    }
}

public sealed class Community
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [JsonIgnore] public DateTime? RemovedAt {get;set;}
    [JsonIgnore] public DateTime? PurgeAt {get;set;}
    [JsonIgnore] public Guid? TrashId {get;set;}
    [NotMapped] public bool NeedsReconnect => VkData!=null && VkBinding==null;
    public required string Name { get; set; }
    public long? VkId { get; set; }
    public int Goal { get; set; } = 10000;
    public int IntervalHours { get; set; }
    public DateTime? NextCheck { get; set; }
    [JsonIgnore] public string? AssistantMemory { get; set; }
    [JsonIgnore] public string? WritingJson { get; set; }
    [JsonIgnore] public string? VkBinding { get; set; }
    [JsonIgnore] public string? VkData { get; set; }
    [NotMapped] public VkSnapshot? Vk
    {
        get
        {
            var snapshot = VkData is null ? null : JsonSerializer.Deserialize<VkSnapshot>(VkData);
            // Older ID-based links stored a local hint before requesting reports.
            return snapshot is { StatsError: "Для статистики подключите группу из списка управляемых." }
                ? snapshot with { StatsError = "Нажмите «Обновить», чтобы запросить отчёты по дням." }
                : snapshot;
        }
        set => VkData = value is null ? null : JsonSerializer.Serialize(value);
    }
    public string VkMode { get; set; } = "manual";
    public DateTime? NextSync { get; set; }
    public string? VkError { get; set; }
}

public sealed class Post
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CommunityId { get; set; }
    public Guid? GrowthId {get;set;}
    public required string Body { get; set; }
    public DateTime PlannedAt { get; set; }
    public string State { get; set; } = "draft";
    public string Delivery { get; set; } = "none";
    public long? WallId { get; set; }
    public string? DeliveryError { get; set; }
}

public sealed class PlanCheck
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CommunityId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedAt { get; set; }
    public bool Scheduled { get; set; }
    public int? Approved { get; set; }
    public int? Waiting { get; set; }
}

public record Login(string? Password);
public record CreateCommunity(string? Name, long? VkId, int Goal);
public record CreatePost(string? Body, DateTimeOffset PlannedAt, Guid? GrowthId=null);
public record Schedule(int Hours);
public record Transition(string? State);
