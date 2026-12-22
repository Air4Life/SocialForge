using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

static class PartnerTests
{
    sealed class Fixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content=new StringContent("""
                    {"response":[
                      {"period_from":1797541200,"period_to":1797627600,"owner":{"subscribers":0}},
                      {"period_from":1797627600,"period_to":1797714000,"owner":{
                        "reach":{"all":7,"subscribers":1,"viral":6},"views":{"all":122,"subscribers":103,"viral":19},
                        "subscribers":1,"visitors":4,"subscribe_action":1,"unsubscribe_action":0},
                        "posts":{"likes":2,"comments":0,"shares":0,"hides":0,"views":{"all":122},"other":"never-save"},
                        "clips":{"reach":{"all":0}},"videos":{"likes":0},"stories":{"shares":0}},
                      {"period_from":1797714000,"period_to":1797800400,"owner":{
                        "reach":{"all":1,"subscribers":1,"viral":0},"views":{"all":4,"viral":0},
                        "subscribers":1,"visitors":1}}
                    ]}
                    """,Encoding.UTF8,"application/json")
            });
    }

    sealed class Analyst : ITextGenerator
    {
        public string Key=>"chatgpt";
        public string Data="";
        public string Answer="""{"hypothesis":"test-hypothesis","findings":"Отчёт","actions":["Проверить"],"ideas":["Пост"]}""";
        public Task<List<TextModel>> Models(Guid profile,CancellationToken ct)=>throw new NotSupportedException();
        public Task<string> Generate(TextRequest request,CancellationToken ct)
        {
            Data=request.AnalysisData!;
            return Task.FromResult(Answer);
        }
    }

    static void Check(bool ok)
    {
        if (!ok) throw new Exception("Unexpected VK daily history");
    }

    public static async Task Run(Store db)
    {
        using var http=new HttpClient(new Fixture());
        var client=new VkClient(http);
        var data=await client.Stats(new("stub","test",false),12345,new(2026,12,18),new(2026,12,20),
            DateTimeOffset.FromUnixTimeSeconds(1797800400),default);
        Check(data.Length==3 && data[2].Date.Day==18 && data[2].Subscribers==0 && data[2].Reach==null);
        Check(data[1] is {Reach:7, ReachViral:6, Views:122, ViewsSubscribers:103, Visitors:4, Subscribed:1, Unsubscribed:0});
        Check(data[0] is {Reach:1, ReachViral:0, Views:4, Subscribers:1, Subscribed:null, Unsubscribed:null});
        Check(data[1].Content is {Count:4} parts && parts["posts"].Likes==2 && parts["clips"].Views==null);

        var now=DateTime.UtcNow;
        var legacy=new Community {Name="Migration", VkId=67890, Vk=new VkSnapshot(
            new(67890,"Migration",null,null,null),false,now,[],
            [new(new DateTime(2026,12,18,21,0,0,DateTimeKind.Utc),17,null,0,null)],
            null,null,null,now,EnteredDays:[new(now.Date,8,null,1,0)])};
        db.Add(legacy);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await VkHistory.Upgrade(db);
        await VkHistory.Upgrade(db);
        var rows=await db.VkReports.Where(x=>x.CommunityId==legacy.Id).ToArrayAsync();
        Check(rows.Length==2 && rows.Single(x=>x.Source=="legacy").Day==new DateOnly(2026,12,19));
        Check(rows.Single(x=>x.Source=="manual").Subscribed==1);
        await VkHistory.StoreDays(db,legacy.Id,67890,"partner",data,now,default);
        await db.SaveChangesAsync();
        var record=await db.VkReports.AsNoTracking().SingleAsync(x=>x.Source=="partner" && x.Day==new DateOnly(2026,12,19));
        Check(record.Content!=null && !record.Content.Contains("never-save") &&
            JsonSerializer.Deserialize<Dictionary<string,VkContent>>(record.Content)!["posts"].Likes==2);
        Check((await VkHistory.Read(db,legacy.Id,12345,default)).Length==0);
        var day=new DateOnly(2026,12,20);
        var comparison=await VkHistory.Analytics(db,legacy.Id,67890,day,day,default);
        Check(comparison.Length==2 && comparison[0].Reach==7 && comparison[0].Content!["posts"].Likes==2 &&
            comparison[1].Views==4 && comparison[1].Unsubscribed==null);
        Check((await VkHistory.Analytics(db,legacy.Id,12345,day,day,default)).Length==0);
        Console.WriteLine("PASS: analytics comparison boundaries, isolation, content and source priority");
        await Insights.Upgrade(db);
        await Insights.Upgrade(db);
        var analyst=new Analyst();
        var input=new InsightRequest(day,day,true,Guid.NewGuid(),"demo",Learn:true);
        var report=await Insights.Analyze(db,legacy.Id,input,analyst,default);
        var json=JsonSerializer.Deserialize<JsonElement>(analyst.Data);
        Check(json.GetProperty("current").GetProperty("views").GetProperty("value").GetDouble()==4 &&
            json.GetProperty("previous").GetProperty("formats").GetProperty("posts").GetProperty("likes").GetProperty("value").GetDouble()==2);
        Check(!analyst.Data.Contains("Migration") && !analyst.Data.Contains("67890"));
        Check(report.Forecast.Contains("минимум") && (await db.Insights.AsNoTracking().SingleAsync()).Actions.Single()=="Проверить");
        var inputTask=new GrowthInput(report.Id,"action",0,VkHistory.Today,"reach",3,10);
        Check(await Growth.Create(db,Guid.NewGuid(),inputTask,default)==null);
        Check(await Growth.Create(db,legacy.Id,inputTask with { Position=4 },default)==null);
        var task=(await Growth.Create(db,legacy.Id,inputTask,default))!;
        Check(task.Title==report.Actions[0] && task.State=="planned");
        Growth.SetState(task,"done");
        await db.SaveChangesAsync();
        await Growth.Tick(db,default);
        Check(task.Checked!=null && task.After==null && task.NextRun!=null);
        task.Completed=day;
        var samples=Enumerable.Range(-3,7).Select(i=>new VkDay(day.AddDays(i).ToDateTime(TimeOnly.MinValue),
            i==0?999:i<0?0:12,null,1,i==2?null:0)).ToArray();
        Growth.Measure(task,samples,day.AddDays(3));
        Check(task.Before==0 && task.AfterCount==2 && task.After==null);
        Growth.Measure(task,samples,day.AddDays(4));
        Check(task.Before==0 && task.After==12 && task.NextRun==null);
        task.Metric="net";
        Growth.Measure(task,samples,day.AddDays(4));
        Check(task.Before==3 && task.AfterCount==2 && task.After==null);
        Growth.SetState(task,"working");
        Check(task.Completed==null && task.Before==null && task.After==null && task.NextRun==null);
        await db.SaveChangesAsync();
        Console.WriteLine("PASS: growth report isolation, worker, full Moscow days, zeros and missing values");
        var turn=await db.AssistantTurns.AsNoTracking().SingleAsync();
        Check(turn.InsightId==report.Id && turn.Payload==analyst.Data && turn.Answer==analyst.Answer);
        var note=await db.Learnings.AsNoTracking().SingleAsync();
        Check(note.ReportId==report.Id && note.Hypothesis=="test-hypothesis" && note.Evidence.Contains("Просмотры 4"));
        await db.Learnings.ExecuteUpdateAsync(s=>s.SetProperty(n=>n.Edited,true).SetProperty(n=>n.Hypothesis,"owner-note"));
        await GroupKnowledge.Remember(db,report,comparison,"overwrite",default);
        Check((await db.Learnings.AsNoTracking().SingleAsync()).Hypothesis=="owner-note");
        report.Done=1;
        legacy.AssistantMemory="memory-test";
        await db.Communities.Where(c=>c.Id==legacy.Id).ExecuteUpdateAsync(s=>s.SetProperty(c=>c.AssistantMemory,"memory-test"));
        await db.SaveChangesAsync();
        var isolated=JsonSerializer.Serialize(await Assistant.Context(db,new Community {Name="Other"},"analytics",default));
        Check(!isolated.Contains("owner-note") && !isolated.Contains("memory-test") && !isolated.Contains("findings"));
        analyst.Answer="invalid";
        try { await Insights.Analyze(db,legacy.Id,input with {Compare=false},analyst,default); Check(false); }
        catch(GeneratorError) {}
        Check(await db.Insights.CountAsync()==1 && JsonSerializer.Deserialize<JsonElement>(analyst.Data).GetProperty("previous").ValueKind==JsonValueKind.Null);
        var context=JsonSerializer.Deserialize<JsonElement>(analyst.Data).GetProperty("context");
        Check(context.GetProperty("memory").GetString()=="memory-test" &&
            context.GetProperty("reports")[0].GetProperty("actions")[0].GetProperty("done").GetBoolean());
        Check(!analyst.Data.Contains("Payload") && await db.AssistantTurns.CountAsync(t=>t.Invalid)==1);
        var content=JsonSerializer.Serialize(await Assistant.Context(db,legacy,"content",default));
        Check(content.Contains("owner-note") && content.Contains("memory-test") && !content.Contains("findings"));
        Console.WriteLine("PASS: assistant archive, shared memory, isolation and action status");
        var last=VkHistory.Today.AddDays(-1);
        var series=Enumerable.Range(0,8).Select(i=>new VkDay(last.AddDays(i-7).ToDateTime(TimeOnly.MinValue),null,null,null,null,10+i)).ToArray();
        Check(Insights.Forecast(series,last.AddDays(-7),last,20).Contains("3 дн."));
        Check(Insights.Forecast(series[..7],last.AddDays(-7),last,20).Contains("минимум"));
        Console.WriteLine("PASS: AI insights, aggregate-only payload, comparison opt-out, invalid reply and forecast guard");
        db.ChangeTracker.Clear();
        var group=await db.Communities.SingleAsync(c=>c.Id==legacy.Id);
        group.IntervalHours=1;
        group.NextCheck=now;
        group.NextSync=now;
        group.VkMode="auto";
        group.VkBinding="test";
        group.Vk=group.Vk! with {GroupKey=true,Posts=[new WallEntry(19,"published-text",now,110,4,0,1)]};
        group.WritingJson=JsonSerializer.Serialize(new WritingProfile(Topic:"topic-test",Examples:"private-sample"));
        db.Posts.Add(new Post {CommunityId=group.Id,GrowthId=task.Id,Body="queue-private",State="approved",PlannedAt=now.AddDays(1),Delivery="queued"});
        db.Posts.Add(new Post {CommunityId=group.Id,Body="draft-private",PlannedAt=now.AddDays(1)});
        db.Posts.Add(new Post {CommunityId=group.Id,Body="queue",State="approved",PlannedAt=now,Delivery="queued"});
        db.Checks.Add(new PlanCheck {CommunityId=group.Id});
        await db.SaveChangesAsync();
        var limited=JsonSerializer.Serialize(await GroupKnowledge.Profile(db,group,false,default));
        Check(limited.Contains("topic-test") && limited.Contains("110") && !limited.Contains("private") && !limited.Contains("published-text"));
        group.WritingJson=JsonSerializer.Serialize(new WritingProfile(UseHistory:true));
        var expanded=JsonSerializer.Serialize(await GroupKnowledge.Profile(db,group,true,default));
        Check(expanded.Contains("published-text") && expanded.Contains("queue-private") && !expanded.Contains("draft-private"));
        Console.WriteLine("PASS: knowledge isolation, protected edits, wall and queue consent");
        Check(await CommunityTrash.Archive(db,group.Id,7,default));
        db.ChangeTracker.Clear();
        Check(!await db.Communities.AnyAsync(c=>c.Id==group.Id) && !await db.Posts.AnyAsync(p=>p.CommunityId==group.Id)
            && !await db.Insights.AnyAsync() && !await db.AssistantTurns.AnyAsync() && !await db.VkReports.AnyAsync());
        Check(await db.AssistantTurns.IgnoreQueryFilters().CountAsync()==2);
        var token=group.TrashId!.Value;
        Check(await CommunityTrash.Sweep(db,now.AddDays(6),default)==0);
        Check(await CommunityTrash.Restore(db,group.Id,token,default)==1);
        var restored=await db.Communities.SingleAsync(c=>c.Id==group.Id);
        Check(restored.NeedsReconnect && restored.Vk!.GroupKey==false && restored.VkMode=="manual"
            && restored.IntervalHours==0 && restored.NextSync==null && restored.NextCheck==null
            && restored.AssistantMemory=="memory-test" && await db.AssistantTurns.CountAsync()==2);
        Check(await db.Posts.AnyAsync(p=>p.CommunityId==group.Id && p.Delivery=="none"));
        Check(await CommunityTrash.Archive(db,group.Id,1,default));
        Check(await CommunityTrash.Restore(db,group.Id,token,default)==0);
        Check(await CommunityTrash.Sweep(db,DateTime.UtcNow.AddDays(2),default)==1);
        Check(!await db.AssistantTurns.IgnoreQueryFilters().AnyAsync() && !await db.Insights.IgnoreQueryFilters().AnyAsync()
            && !await db.VkReports.IgnoreQueryFilters().AnyAsync() && !await db.Checks.IgnoreQueryFilters().AnyAsync()
            && !await db.Posts.IgnoreQueryFilters().AnyAsync(p=>p.CommunityId==group.Id));
        Check(!await db.Learnings.IgnoreQueryFilters().AnyAsync() && !await db.GrowthTasks.IgnoreQueryFilters().AnyAsync());
        db.ChangeTracker.Clear();
        var empty=new Community {Name="Blank"};
        db.Add(empty);
        await db.SaveChangesAsync();
        analyst=new Analyst();
        await Insights.Analyze(db,empty.Id,input with {UseGroup=true,UseContext=false},analyst,default);
        var launch=JsonSerializer.Deserialize<JsonElement>(analyst.Data);
        Check(launch.GetProperty("current").GetProperty("reportedDays").GetInt32()==0 &&
            launch.GetProperty("community").GetProperty("name").GetString()=="Blank" &&
            launch.GetProperty("context").ValueKind==JsonValueKind.Null && !await db.Learnings.AnyAsync());
        db.Rivals.Add(new Rival {CommunityId=empty.Id,VkId=777,Name="rival-demo",Updated=now,
            Snapshot=JsonSerializer.Serialize(new[]{new WallEntry(99,"sample-post",now,3,1,0,0)})});
        await db.SaveChangesAsync();
        var research=new ResearchInput(Guid.NewGuid(),"demo","test",false,false,2,VkHistory.Today.AddDays(1));
        analyst.Answer="""{"niches":[{"topic":"topic","audience":"readers","evidence":"sample","test":"weekly"}]}""";
        var niche=await Research.Generate(db,empty.Id,"niches",research,analyst,default);
        Check(niche.Niches.Single().Topic=="topic"&&!analyst.Data.Contains("sample-post"));
        analyst.Answer="""{"posts":[{"topic":"one","body":"first"},{"topic":"two","body":"second"}]}""";
        var plan=await Research.Generate(db,empty.Id,"calendar",research with {IncludeRivals=true},analyst,default);
        Check(plan.Posts.Length==2 && analyst.Data.Contains("sample-post") && !await db.Posts.AnyAsync(p=>p.CommunityId==empty.Id));
        var date1=DateTimeOffset.UtcNow.AddDays(2);
        var batch=new DraftBatch(plan.Id,[new("first",date1),new("second",date1.AddDays(1))]);
        async Task Denied(Guid owner,DraftBatch bad)
        {
            try{await Research.Import(db,owner,bad,default);Check(false);}catch(GeneratorError){}
        }
        await Denied(Guid.NewGuid(),batch);
        await Denied(empty.Id,batch with {Posts=[new("first",date1),new("second",date1)]});
        Check(await Research.Import(db,empty.Id,batch,default)==2);
        await Denied(empty.Id,batch with {Posts=[new("again",date1.AddDays(4))]});
        var clash=await Research.Generate(db,empty.Id,"calendar",research,analyst,default);
        await Denied(empty.Id,new DraftBatch(clash.Id,[new("new body",date1)]));
        Check(await db.Posts.CountAsync(p=>p.CommunityId==empty.Id && p.State=="draft" && p.Delivery=="none")==2);
        await db.Communities.Where(c=>c.Id==empty.Id).ExecuteDeleteAsync();
        Check(!await db.Rivals.IgnoreQueryFilters().AnyAsync());
        Console.WriteLine("PASS: niche suggestions, competitor consent, isolated atomic plan import, collisions and replay");
        Console.WriteLine("PASS: launch without reports and no artificial observations");
        Console.WriteLine("PASS: community trash isolation, restore, cancelled queue and expiry cascade");
        db.ChangeTracker.Clear();
        Console.WriteLine("PASS: VK sparse daily counters, Moscow dates, four content types, migration and isolation");
    }
}
