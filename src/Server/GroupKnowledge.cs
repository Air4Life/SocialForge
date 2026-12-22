using Microsoft.EntityFrameworkCore;

public sealed class Learning
{
    public Guid Id {get;set;}=Guid.NewGuid();
    public Guid CommunityId {get;set;}
    public Guid ReportId {get;set;}
    public DateOnly Start {get;set;}
    public DateOnly End {get;set;}
    public DateTime Created {get;set;}=DateTime.UtcNow;
    public string Evidence {get;set;}="";
    public string Hypothesis {get;set;}="";
    public bool Edited {get;set;}
    public Guid Revision {get;set;}=Guid.NewGuid();
}

public record LearningEdit(Guid Revision,string? Text);

public static class GroupKnowledge
{
    public static Task Upgrade(Store db)=>db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "Learnings" (
          "Id" uuid PRIMARY KEY, "CommunityId" uuid NOT NULL REFERENCES "Communities"("Id") ON DELETE CASCADE,
          "ReportId" uuid NOT NULL, "Start" date NOT NULL, "End" date NOT NULL, "Created" timestamptz NOT NULL,
          "Evidence" text NOT NULL, "Hypothesis" text NOT NULL, "Edited" boolean NOT NULL, "Revision" uuid NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS "LearningPeriod" ON "Learnings" ("CommunityId","Start","End");
        """);

    static string Clip(string? s,int limit)=>s==null?"":s.Length<=limit?s:s[..(char.IsHighSurrogate(s[limit-1])?limit-1:limit)]+"…";

    // Wall counters are cumulative as of the snapshot, separate from the selected reporting period.
    public static async Task<object> Profile(Store db,Community c,bool includePlan,CancellationToken ct)
    {
        var settings=WritingProfiles.Parse(c.WritingJson);
        var vk=c.Vk;
        if(vk?.Group.Id!=c.VkId)vk=null;
        var wall=(vk?.Posts??[]).OrderByDescending(p=>p.Date).Take(10).Select(p=>new {
            p.Date,p.Views,p.Likes,p.Comments,p.Shares,text=settings.UseHistory?Clip(p.Text,240):null
        }).ToArray();
        var queue=db.Posts.AsNoTracking().Where(p=>p.CommunityId==c.Id && p.State=="approved" &&
            p.Delivery=="queued" && p.WallId==null && p.PlannedAt>DateTime.UtcNow).OrderBy(p=>p.PlannedAt).Take(10);
        var planned=await queue.Select(p=>new {p.PlannedAt,text=includePlan?p.Body.Substring(0,240):null}).ToArrayAsync(ct);
        return new {
            name=Clip(vk?.Group.Name??c.Name,120),description=Clip(vk?.Group.Description,800),
            subscribers=vk?.Group.Members,asOf=vk?.Updated,wallAsOf=vk?.WallUpdated,
            topic=Clip(settings.Topic,600),audience=Clip(settings.Audience,500),tone=Clip(settings.Tone,400),
            style=Clip(settings.Style,500),restrictions=Clip(settings.Restrictions,800),
            postTextEnabled=settings.UseHistory,wall,planned
        };
    }

    public static async Task Remember(Store db,Insight report,VkDay[] days,string? hypothesis,CancellationToken ct)
    {
        var closed=days.Where(d=>DateOnly.FromDateTime(d.Date)<VkHistory.Today).ToArray();
        var reach=closed.Select(d=>d.Reach).OfType<long>().ToArray();
        var views=closed.Select(d=>d.Views).OfType<long>().ToArray();
        if(reach.Length+views.Length==0)return;
        var evidence=new List<string>();
        var total=report.End.DayNumber-report.Start.DayNumber+1;
        if(reach.Length>0)evidence.Add($"Средний охват {reach.Average():0.##} за {reach.Length} из {total} дн.");
        if(views.Length>0)evidence.Add($"Просмотры {views.Sum()} за {views.Length} из {total} дн.");
        var item=new Learning {CommunityId=report.CommunityId,ReportId=report.Id,Start=report.Start,End=report.End,
            Evidence=string.Join(" · ",evidence),Hypothesis=Clip(hypothesis?.Replace("\0","").Trim(),399)};
        // A re-run replaces the same period but must never overwrite an owner's correction.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Learnings" ("Id","CommunityId","ReportId","Start","End","Created","Evidence","Hypothesis","Edited","Revision")
            VALUES ({item.Id},{item.CommunityId},{item.ReportId},{item.Start},{item.End},{item.Created},
                    {item.Evidence},{item.Hypothesis},false,{item.Revision})
            ON CONFLICT ("CommunityId","Start","End") DO UPDATE SET
                "ReportId"=EXCLUDED."ReportId","Created"=EXCLUDED."Created","Evidence"=EXCLUDED."Evidence",
                "Hypothesis"=EXCLUDED."Hypothesis","Revision"=EXCLUDED."Revision"
            WHERE NOT "Learnings"."Edited"
            """,ct);
    }

    public static IQueryable<Learning> Notes(Store db,Guid id)=>db.Learnings.AsNoTracking()
        .Where(x=>x.CommunityId==id).OrderByDescending(x=>x.Created).ThenBy(x=>x.Id);

    public static void Map(RouteGroupBuilder routes)
    {
        routes.MapGet("/knowledge",async (Guid id,int? offset,Store db,CancellationToken ct)=>{
            var c=await db.Communities.AsNoTracking().SingleOrDefaultAsync(c=>c.Id==id,ct)
                ??throw new GeneratorError("Сообщество не найдено.");
            var rows=await Notes(db,id).Skip(Math.Max(offset??0,0)).Take(21).ToListAsync(ct);
            return new {profile=await Profile(db,c,false,ct),c.Goal,items=rows.Take(20),more=rows.Count>20};
        });
        routes.MapPost("/knowledge/{key:guid}/{action}",async (Guid id,Guid key,string action,LearningEdit edit,Store db,CancellationToken ct)=>{
            var row=db.Learnings.Where(x=>x.CommunityId==id && x.Id==key && x.Revision==edit.Revision);
            var revision=Guid.NewGuid();
            var value=edit.Text?.Trim()??"";
            int changed;
            if(action=="delete")changed=await row.ExecuteDeleteAsync(ct);
            else if(action=="edit" && value.Length is >0 and <=400 && !value.Contains('\0'))
                changed=await row.ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Hypothesis,value)
                    .SetProperty(x=>x.Revision,revision).SetProperty(x=>x.Edited,true),ct);
            else throw new GeneratorError("Введите заметку до 400 символов.");
            if(changed!=1)throw new GeneratorError("Запись изменилась. Обновите список наблюдений.");
            return new {revision};
        });
    }
}
