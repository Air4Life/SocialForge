using System.Text.Json;
using Microsoft.EntityFrameworkCore;

public static class WritingTests
{
    sealed class Capture : ITextGenerator
    {
        public string Key => "test";
        public TextRequest? Last;
        public int Calls;
        public string Result = "Новый текст";
        public Task<List<TextModel>> Models(Guid profile, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> Generate(TextRequest request, CancellationToken ct)
        {
            Last = request;
            Calls++;
            return Task.FromResult(Result);
        }
    }

    static void Check(bool ok) { if (!ok) throw new Exception("Writing profile assertion failed"); }

    public static async Task Run(Store db)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var profile = new WritingProfile(Guid.NewGuid(), "Дом", "Читатели", "Тепло", "Кратко", "Без рекламы",
            "Пример текста", "preferred", true);
        var now = DateTime.UtcNow;
        var group = new Community { Name="First", VkId=9001, WritingJson=JsonSerializer.Serialize(profile) };
        var other = new Community { Name="Second" };
        var longText = new string('я',239);
        group.Vk = new VkSnapshot(new(9001,"First",null,null,null),false,now,[
            new(30,longText+"😄 конец",now,0,0,0,0), new(29,"Со стены",now,0,0,0,0)
        ],[],null,null,now,null);
        db.AddRange(group,other);
        void Add(Community owner, string text, long? wallId, string state="approved") =>
            db.Posts.Add(new Post {CommunityId=owner.Id, Body=text, PlannedAt=now, State=state, WallId=wallId,
                Delivery=wallId.HasValue?"published":"none"});
        Add(group,"Локальная копия",29);
        Add(group,"  Публикация  из плана ",28);
        Add(group,"Черновик",null,"draft");
        Add(group,"На проверке",null,"review");
        Add(group,"В очереди",null);
        Add(other,"Чужой пост",99);
        for (int i=1;i<=12;i++) Add(group,"Тема "+i,i);
        await db.SaveChangesAsync();
        var stub = new Capture();
        string[] excerpts = [longText,"Со стены","Публикация из плана", "Тема 12","Тема 11","Тема 10",
            "Тема 9","Тема 8","Тема 7","Тема 6"];
        var choice = new WritingChoice(group.Id,profile.Revision,true,true,excerpts);
        var request = new TextRequest(Guid.NewGuid(),null,"Пост",null,choice);
        Task<string> Run(TextRequest value) => WritingProfiles.Generate(db,stub,value,CancellationToken.None);
        async Task Reject(WritingChoice invalid)
        {
            try { await Run(request with { Writing=invalid }); }
            catch (GeneratorError) { return; }
            throw new Exception("Expected generation rejection");
        }
        await Reject(choice with {Revision=Guid.NewGuid()});
        await Reject(choice with {CommunityId=other.Id,Revision=Guid.Empty});
        await Reject(choice with {Excerpts=[]});
        Check(stub.Calls==0);
        await Run(request);
        var sent = stub.Last!;
        Check(sent.Model=="preferred" && sent.EditorialRules.Contains("Без рекламы") &&
            sent.EditorialRules.Contains("Дом") && !sent.EditorialRules.Contains("Со стены"));
        var data = JsonSerializer.Deserialize<JsonElement>(sent.Samples);
        Check(data.GetProperty("examples").GetString()=="Пример текста");
        Check(data.GetProperty("recentPosts").Deserialize<string[]>()!.SequenceEqual(excerpts));
        await Run(request with {Model="manual", Writing=choice with {UseHistory=false}});
        Check(stub.Last!.Model=="manual" && !stub.Last.Samples.Contains("стены"));
        await Run(request with {Writing=choice with {UseProfile=false}});
        Check(stub.Last!.EditorialRules=="" && !stub.Last.Samples.Contains("Пример текста"));
        stub.Result="ПУБЛИКАЦИЯ из\nплана";
        await Reject(choice);
        Check(stub.Calls==4);
        await Run(request with {Writing=null, Model="manual"});
        Check(stub.Last!.Samples=="" && stub.Last.EditorialRules=="");
        await tx.RollbackAsync();
        db.ChangeTracker.Clear();
        Console.WriteLine("PASS: group writing rules, bounded published history, consent, stale previews and duplicates");
    }
}
