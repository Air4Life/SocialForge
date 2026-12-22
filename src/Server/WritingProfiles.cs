using System.Text.Json;
using Microsoft.EntityFrameworkCore;

public record WritingProfile(Guid Revision = default, string Topic = "", string Audience = "", string Tone = "",
    string Style = "", string Restrictions = "", string Examples = "", string DefaultModel = "", bool UseHistory = false);
public record WritingChoice(Guid CommunityId, Guid Revision, bool UseProfile, bool UseHistory, string[]? Excerpts = null, bool UseAssistant = false);

public static class WritingProfiles
{
    static readonly JsonSerializerOptions SampleFormat = new() {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(
            System.Text.Unicode.UnicodeRanges.BasicLatin, System.Text.Unicode.UnicodeRanges.Cyrillic)
    };
    const string Changed = "Настройки ИИ изменились. Откройте их заново и проверьте перед отправкой.";

    public static Task Upgrade(Store db) => db.Database.ExecuteSqlRawAsync(
        """ALTER TABLE "Communities" ADD COLUMN IF NOT EXISTS "WritingJson" text""");

    internal static WritingProfile Parse(string? json) => json == null ? new() :
        JsonSerializer.Deserialize<WritingProfile>(json) ?? throw new JsonException();

    static WritingProfile Clean(WritingProfile p)
    {
        static string Trim(string? text) => text?.Trim() ?? "";
        return new(Guid.NewGuid(), Trim(p.Topic), Trim(p.Audience), Trim(p.Tone), Trim(p.Style),
            Trim(p.Restrictions), Trim(p.Examples), Trim(p.DefaultModel), p.UseHistory);
    }

    static string Normalize(string s) => string.Join(" ", s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    static string Excerpt(string text) => text.Length <= 240 ? text :
        text[..(char.IsHighSurrogate(text[239]) ? 239 : 240)];

    // Only public material already in this installation. No live VK calls or separate history store.
    static async Task<string[]> Recent(Store db, Community group, CancellationToken ct)
    {
        var local = await db.Posts.AsNoTracking().Where(p => p.CommunityId == group.Id &&
            p.Delivery == "published" && p.WallId != null)
            .OrderByDescending(p => p.WallId).Take(20)
            .Select(p => new {Id = p.WallId!.Value, Text = p.Body}).ToListAsync(ct);
        var wall = group.Vk;
        var cached = wall != null && wall.Group.Id == group.VkId ? wall.Posts : Array.Empty<WallEntry>();
        return cached.Select(p => new {p.Id,p.Text}).Concat(local)
            .OrderByDescending(p => p.Id).DistinctBy(p => p.Id)
            .Where(p => !string.IsNullOrWhiteSpace(p.Text)).Select(p => Normalize(p.Text))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToArray();
    }

    public static void MapWriting(this RouteGroupBuilder groups)
    {
        groups.MapGet("/writing", async (Guid id, Store db, CancellationToken ct) =>
        {
            var group = await db.Communities.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
            if (group == null) return Results.NotFound();
            var settings = Parse(group.WritingJson);
            var recent = settings.UseHistory ? await Recent(db, group, ct) : Array.Empty<string>();
            return Results.Ok(new {settings, excerpts = recent.Select(Excerpt)});
        });
        groups.MapPut("/writing", async (Guid id, WritingProfile input, Store db, CancellationToken ct) =>
        {
            var settings = Clean(input);
            if (settings.Topic.Length > 1200 || settings.Audience.Length > 800 || settings.Tone.Length > 500 ||
                settings.Style.Length > 1200 || settings.Restrictions.Length > 1000 || settings.Examples.Length > 4000 ||
                settings.DefaultModel.Length > 160 || settings.DefaultModel.Any(char.IsWhiteSpace))
                return Results.BadRequest(new {message = "Проверьте длину полей и название модели."});
            var group = await db.Communities.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
            if (group == null) return Results.NotFound();
            if (Parse(group.WritingJson).Revision != input.Revision) return Results.Conflict(new {message = Changed});
            var json = JsonSerializer.Serialize(settings);
            var updated = await db.Communities.Where(c => c.Id == id && c.WritingJson == group.WritingJson)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.WritingJson, json), ct);
            if (updated != 1) return Results.Conflict(new {message = Changed});
            var recent = settings.UseHistory ? await Recent(db, group, ct) : Array.Empty<string>();
            return Results.Ok(new {settings, excerpts = recent.Select(Excerpt)});
        });
    }

    public static async Task<string> Generate(Store db, ITextGenerator generator, TextRequest request, CancellationToken ct)
    {
        if (request.Writing is not { } choice) return await generator.Generate(request, ct);
        var group = await db.Communities.AsNoTracking().SingleOrDefaultAsync(c => c.Id == choice.CommunityId, ct);
        if (group == null) throw new GeneratorError("Сообщество больше не доступно.");
        var saved = Parse(group.WritingJson);
        if (choice.Revision != saved.Revision || (choice.UseHistory && !saved.UseHistory))
            throw new GeneratorError(Changed);

        var recent = choice.UseHistory ? await Recent(db, group, ct) : Array.Empty<string>();
        if (choice.UseHistory && (choice.Excerpts == null || !recent.Select(Excerpt).SequenceEqual(choice.Excerpts)))
            throw new GeneratorError("Список публикаций изменился. Нажмите «Обновить модели» и проверьте фрагменты.");
        var context = new List<string>();
        if (choice.UseProfile)
        {
            void Add(string name, string value)
            {
                if (value.Length > 0) context.Add(name + "\n" + value);
            }
            Add("Тематика и описание", saved.Topic);
            Add("Аудитория", saved.Audience);
            Add("Тон и обращение", saved.Tone);
            Add("Оформление", saved.Style);
            Add("Запрещённые темы и ограничения", saved.Restrictions);
        }
        // Keep example posts and imported text in the user input, outside developer instructions.
        var examples = choice.UseProfile ? saved.Examples : "";
        var samples = examples.Length == 0 && recent.Length == 0 ? "" : JsonSerializer.Serialize(
            new {examples, recentPosts = recent.Select(Excerpt)}, SampleFormat);
        var enriched = request with {
            Model = string.IsNullOrWhiteSpace(request.Model) ? saved.DefaultModel : request.Model,
            EditorialRules = string.Join("\n\n", context), Samples = samples
        };
        string text;
        if (choice.UseAssistant)
        {
            var history = await Assistant.Context(db, group, "content", ct);
            enriched = enriched with { Samples = JsonSerializer.Serialize(new {
                examplesAndPosts = samples.Length == 0 ? null : JsonSerializer.Deserialize<object>(samples),
                context = history
            }, SampleFormat) };
            var turn = await Assistant.Run(db,generator,group.Id,"content",request.Prompt?.Trim()??"",enriched,ct);
            text = turn.Answer;
            await db.SaveChangesAsync(ct);
        }
        else text = await generator.Generate(enriched, ct);
        if (recent.Contains(Normalize(text), StringComparer.OrdinalIgnoreCase))
            throw new GeneratorError("Этот текст уже опубликован. Измените задание или выберите другой ракурс.");
        return text;
    }
}
