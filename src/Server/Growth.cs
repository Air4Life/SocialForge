using Microsoft.EntityFrameworkCore;

public sealed class GrowthTask
{
    public Guid Id {get;set;}=Guid.NewGuid();
    public Guid CommunityId {get;set;}
    public Guid ReportId {get;set;}
    public string Kind {get;set;}="action";
    public int Position {get;set;}
    public required string Title {get;set;}
    public DateTime Created {get;set;}=DateTime.UtcNow;
    public DateOnly Due {get;set;}
    public string State {get;set;}="planned";
    public string Metric {get;set;}="reach";
    public int Days {get;set;}
    public int? Target {get;set;}
    public DateOnly? Completed {get;set;}
    public DateTime? NextRun {get;set;}
    public DateTime? Checked {get;set;}
    public double? Before {get;set;}
    public double? After {get;set;}
    public int BeforeCount {get;set;}
    public int AfterCount {get;set;}
    public Guid Revision {get;set;}=Guid.NewGuid();
}

public record GrowthInput(Guid ReportId,string Kind,int Position,DateOnly Due,string Metric,int Days,int? Target);
public record GrowthChange(Guid Revision,string State);

public static class Growth
{
    public static Task Upgrade(Store db)=>db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "GrowthTasks" (
          "Id" uuid PRIMARY KEY, "CommunityId" uuid NOT NULL REFERENCES "Communities"("Id") ON DELETE CASCADE,
          "ReportId" uuid NOT NULL REFERENCES "Insights"("Id") ON DELETE CASCADE,
          "Kind" text NOT NULL, "Position" integer NOT NULL, "Title" text NOT NULL, "Created" timestamptz NOT NULL,
          "Due" date NOT NULL, "State" text NOT NULL, "Metric" text NOT NULL, "Days" integer NOT NULL,
          "Target" integer, "Completed" date, "NextRun" timestamptz, "Checked" timestamptz,
          "Before" double precision, "After" double precision, "BeforeCount" integer NOT NULL,
          "AfterCount" integer NOT NULL, "Revision" uuid NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS "GrowthSource" ON "GrowthTasks" ("ReportId","Kind","Position");
        CREATE INDEX IF NOT EXISTS "GrowthDue" ON "GrowthTasks" ("NextRun") WHERE "NextRun" IS NOT NULL;
        ALTER TABLE "Posts" ADD COLUMN IF NOT EXISTS "GrowthId" uuid REFERENCES "GrowthTasks"("Id") ON DELETE SET NULL;
        """);

    public static void SetState(GrowthTask task,string state)
    {
        task.State=state;
        task.Revision=Guid.NewGuid();
        task.Completed=state=="done"?VkHistory.Today:null;
        task.NextRun=state=="done"?DateTime.UtcNow:null;
        task.Checked=null;
        task.Before=task.After=null;
        task.BeforeCount=task.AfterCount=0;
    }

    public static void Measure(GrowthTask t,IEnumerable<VkDay> days,DateOnly today)
    {
        var date=t.Completed!.Value;
        long? Value(VkDay d)=>t.Metric switch {
            "reach"=>d.Reach,"viral"=>d.ReachViral,"visitors"=>d.Visitors,"views"=>d.Views,
            "subscriptions"=>d.Subscribed,"net"=>d.Subscribed-d.Unsubscribed,_=>null
        };
        (int Count,double? Result) Window(DateOnly first)
        {
            var values=days.Where(d=>{
                var day=DateOnly.FromDateTime(d.Date);
                return day>=first && day<first.AddDays(t.Days) && day<today;
            }).Select(Value).OfType<long>().ToArray();
            if(values.Length!=t.Days)return (values.Length,null);
            return (values.Length,t.Metric is "views" or "subscriptions" or "net"
                ?values.Sum():Math.Round(values.Average(),2));
        }
        (t.BeforeCount,t.Before)=Window(date.AddDays(-t.Days));
        (t.AfterCount,t.After)=Window(date.AddDays(1));
        t.Checked=DateTime.UtcNow;
        t.NextRun=t.After!=null && t.Before!=null ? null :
            today<=date.AddDays(t.Days)
                ? DateTime.SpecifyKind(today.AddDays(1).ToDateTime(TimeOnly.MinValue)-VkClient.Moscow,DateTimeKind.Utc)
                : t.Checked.Value.AddHours(6);
    }

    public static async Task Evaluate(Store db,GrowthTask t,CancellationToken ct)
    {
        var vkId=await db.Communities.Where(c=>c.Id==t.CommunityId).Select(c=>c.VkId).SingleOrDefaultAsync(ct);
        var date=t.Completed!.Value;
        var days=vkId.HasValue?await VkHistory.Analytics(db,t.CommunityId,vkId.Value,date,date.AddDays(t.Days),ct):Array.Empty<VkDay>();
        Measure(t,days,VkHistory.Today);
    }

    public static async Task Tick(Store db,CancellationToken ct)
    {
        var due=await db.GrowthTasks.Where(t=>t.State=="done" && t.NextRun<=DateTime.UtcNow)
            .OrderBy(t=>t.NextRun).Take(10).ToArrayAsync(ct);
        foreach(var task in due)await Evaluate(db,task,ct);
        if(due.Length==0)return;
        try {await db.SaveChangesAsync(ct);}
        catch(DbUpdateConcurrencyException){db.ChangeTracker.Clear();}
    }

    public static async Task<GrowthTask?> Create(Store db,Guid id,GrowthInput input,CancellationToken ct)
    {
        if(input.Kind is not ("action" or "idea") || input.Position<0 ||
           input.Metric is not ("reach" or "viral" or "visitors" or "views" or "subscriptions" or "net") ||
           input.Days is not (3 or 7 or 14) || input.Target is <0 || input.Due<VkHistory.Today)return null;
        var report=await db.Insights.AsNoTracking().SingleOrDefaultAsync(r=>r.Id==input.ReportId&&r.CommunityId==id,ct);
        if(report==null)return null;
        var source=input.Kind=="idea"?report.Ideas:report.Actions;
        if(input.Position>=source.Length)return null;
        var task=new GrowthTask {CommunityId=id,ReportId=report.Id,Kind=input.Kind,Position=input.Position,
            Title=source[input.Position],Days=input.Days,Metric=input.Metric,Target=input.Target,Due=input.Due};
        if(task.Kind=="action" && (report.Done&(1<<task.Position))!=0)SetState(task,"done");
        db.GrowthTasks.Add(task);
        await db.SaveChangesAsync(ct);
        return task;
    }

    public static void Map(RouteGroupBuilder groups)
    {
        var routes=groups.MapGroup("/growth");
        routes.MapGet("",async (Guid id,Store db,CancellationToken ct)=>
            await db.GrowthTasks.AsNoTracking().Where(t=>t.CommunityId==id).OrderByDescending(t=>t.Created).ToArrayAsync(ct));
        routes.MapPost("",async (Guid id,GrowthInput input,Store db,CancellationToken ct)=>{
            try{
                var task=await Create(db,id,input,ct);
                return task==null?Results.BadRequest(new {message="Проверьте отчёт, срок и показатель."}):Results.Ok(task);
            }catch(DbUpdateException e) when(e.InnerException is Npgsql.PostgresException {SqlState:"23505"}){
                return Results.Conflict(new {message="Задача уже создана. Обновите список."});
            }
        });
        routes.MapPost("/{taskId:guid}",async (Guid id,Guid taskId,GrowthChange input,Store db,CancellationToken ct)=>{
            var t=await db.GrowthTasks.SingleOrDefaultAsync(x=>x.Id==taskId && x.CommunityId==id,ct);
            if(t==null)return Results.NotFound();
            if(t.Revision!=input.Revision)return Results.Conflict(new {message="Задача изменилась. Обновите список."});
            if(input.State=="check" && t.State=="done")await Evaluate(db,t,ct);
            else {
                if(input.State is not ("planned" or "working" or "done" or "rejected") || input.State==t.State)
                    return Results.BadRequest();
                SetState(t,input.State);
                if(t.Kind=="action"){
                    var r=await db.Insights.SingleAsync(r=>r.Id==t.ReportId && r.CommunityId==id,ct);
                    var bit=1<<t.Position;
                    r.Done=t.State=="done"?r.Done|bit:r.Done&~bit;
                }
            }
            try {await db.SaveChangesAsync(ct);}
            catch(DbUpdateConcurrencyException){return Results.Conflict(new {message="Обновите список задач."});}
            return Results.Ok(t);
        });
    }
}
