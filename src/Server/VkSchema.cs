using Microsoft.EntityFrameworkCore;

public sealed class VkGrant
{
    public int Id { get; set; } = 1;
    public required string Encrypted { get; set; }
}

public static class VkSchema
{
    // v1 installations used EnsureCreated and have no EF migration history.
    public static async Task Upgrade(Store db)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            SELECT pg_advisory_xact_lock(714610201);
            CREATE TABLE IF NOT EXISTS "SchemaVersions" ("Id" int PRIMARY KEY);
            DO $migration$
            BEGIN
              IF NOT EXISTS (SELECT FROM "SchemaVersions" WHERE "Id"=2) THEN
                ALTER TABLE "Communities"
                  ADD COLUMN IF NOT EXISTS "VkBinding" text,
                  ADD COLUMN IF NOT EXISTS "VkData" text,
                  ADD COLUMN IF NOT EXISTS "VkMode" text NOT NULL DEFAULT 'manual',
                  ADD COLUMN IF NOT EXISTS "NextSync" timestamptz,
                  ADD COLUMN IF NOT EXISTS "VkError" text;
                ALTER TABLE "Posts"
                  ADD COLUMN IF NOT EXISTS "Delivery" text NOT NULL DEFAULT 'none',
                  ADD COLUMN IF NOT EXISTS "WallId" bigint,
                  ADD COLUMN IF NOT EXISTS "DeliveryError" text;
                CREATE TABLE IF NOT EXISTS "VkGrants" ("Id" int PRIMARY KEY, "Encrypted" text NOT NULL);
                CREATE INDEX IF NOT EXISTS "VkDuePosts" ON "Posts" ("PlannedAt") WHERE "Delivery"='queued';
                CREATE INDEX IF NOT EXISTS "VkDueSync" ON "Communities" ("NextSync") WHERE "NextSync" IS NOT NULL;
                INSERT INTO "SchemaVersions" VALUES (2);
              END IF;
            END $migration$;
            """);
        // The single API instance may have stopped between wall.post and saving the response.
        await db.Posts.Where(x => x.Delivery == "sending").ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Delivery, "unknown")
            .SetProperty(x => x.DeliveryError, "Сервис перезапущен при отправке. Проверьте стену ВК."));
        await tx.CommitAsync();
    }
}
