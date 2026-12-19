using Microsoft.EntityFrameworkCore;

public record VkLink(long VkId, Guid? CommunityId, bool Managed);
public record VkMode(string Mode);
public record VkKeyChoice(long VkId, bool Enabled);
public record VkSend(string Action, long VkId, DateTimeOffset? PlannedAt = null, string? ExpectedDelivery = null);
public record VkEnteredDay(long VkId, DateOnly Date, long? Reach, long? Visitors, long? Subscribed, long? Unsubscribed);

public sealed class VkService(Store db, VkAuth auth, VkClient client)
{
    private async Task<Community> Find(Guid id, CancellationToken ct) =>
        await db.Communities.SingleOrDefaultAsync(c=>c.Id==id,ct) ?? throw new VkFailure("Карточка не найдена.");

    public async Task<List<VkGroup>> List(CancellationToken ct) =>
        await client.Managed(await auth.Access(db,client,ct),ct);

    private async Task<VkAccess> Bound(Community c, CancellationToken ct)
    {
        if (c.VkId is not > 0 || c.Vk == null) throw new VkFailure("Подключите сообщество.");
        var access = await auth.Access(db,client,ct);
        if (access.Binding != c.VkBinding) throw new VkFailure("Изменилось подключение. Отвяжите и подключите карточку заново.");
        return access;
    }

    private async Task RequireEditor(VkAccess access,long vkId,CancellationToken ct)
    {
        if (!(await client.Managed(access,ct)).Any(x=>x.Id==vkId))
            throw new VkFailure("Группа отсутствует в списке управляемых сообществ.");
    }

    private async Task<VkAccess> VerifiedKey(long id,CancellationToken ct)
    {
        var key=await auth.GroupKey(id,ct);
        await client.VerifyGroupKey(key,id,ct);
        return key;
    }

    public async Task SetGroupKey(Guid id,VkKeyChoice choice,CancellationToken ct)
    {
        var c=await Find(id,ct);
        if (c.Vk is not { Managed:false } snapshot || c.VkId!=choice.VkId || snapshot.Group.Id!=choice.VkId)
            throw new VkFailure("Проверьте ID и подключение группы для чтения.");
        if (choice.Enabled)
        {
            var access=await Bound(c,ct);
            if (access.ReadOnly) throw new VkFailure("Сервисное подключение доступно только для чтения.");
            await VerifiedKey(choice.VkId,ct);
        }
        await Unschedule(id,ct);
        c.VkMode="manual";
        c.NextSync=null;
        c.Vk=snapshot with { GroupKey=choice.Enabled };
        await db.SaveChangesAsync(ct);
    }

    public async Task<Guid> Link(VkLink input, CancellationToken ct)
    {
        if (input.VkId is < 1 or > 9007199254740991) throw new VkFailure("Укажите положительный ID сообщества.");
        var existing = await db.Communities.SingleOrDefaultAsync(x=>x.VkId==input.VkId,ct);
        var c = input.CommunityId.HasValue ? await Find(input.CommunityId.Value,ct) : existing;
        if (existing != null && existing != c || c?.VkId != null && c.VkId != input.VkId)
            throw new VkFailure("Этот ID уже занят или у карточки другой ID. Выберите соответствующую карточку.");
        if (c?.Vk != null) throw new VkFailure("Группа уже подключена. Обновите данные или сначала отвяжите её.");
        var access = await auth.Access(db,client,ct);
        if (input.Managed) await RequireEditor(access,input.VkId,ct);
        var snapshot = await Snapshot(access,input.VkId,input.Managed,null,ct);
        if (c == null)
        {
            c = new Community { Name=snapshot.Group.Name };
            db.Communities.Add(c);
        }
        c.VkId = input.VkId;
        c.Vk = snapshot;
        c.VkBinding = access.Binding;
        c.VkMode = "manual";
        c.VkError = null;
        c.NextSync = null;
        await db.SaveChangesAsync(ct);
        return c.Id;
    }

    private async Task<VkSnapshot> Snapshot(VkAccess access,long id,bool managed,VkSnapshot? old,CancellationToken ct)
    {
        var profile = await client.Profile(access,id,ct);
        WallEntry[] posts = old?.Posts ?? [];
        VkDay[] days = old?.Days ?? [];
        var wallUpdated = old?.WallUpdated;
        var statsUpdated = old?.StatsUpdated;
        string? wallError = null, statsError = null;
        try { posts=await client.Wall(access,id,ct); wallUpdated=DateTime.UtcNow; }
        catch (VkFailure e) { wallError=e.Message; }
        // A user may have access to stats.get even when groups.get is unavailable.
        // Only the bound user credential is used here, never the publishing key.
        var statsKey = false;
        if (!access.ReadOnly)
        {
            try
            {
                var separate = await auth.StatsKey(id,ct);
                statsKey = separate != null;
                days = await client.Stats(separate ?? access,id,ct);
                statsUpdated = DateTime.UtcNow;
            }
            catch (VkFailure e) { statsError=e.Message; }
        }
        else statsError = "Для отчётов по дням нужен вход через VK ID или пользовательский токен. Сервисный ключ их не поддерживает.";
        return new(profile,managed,DateTime.UtcNow,posts,days,wallError,statsError,wallUpdated,statsUpdated,
            old?.GroupKey ?? false,statsKey,old?.EnteredDays);
    }

    public async Task SaveDay(Guid id, VkEnteredDay input, CancellationToken ct)
    {
        var c = await Find(id,ct);
        if (c.Vk is not { } snapshot || c.VkId!=input.VkId || snapshot.Group.Id!=input.VkId)
            throw new VkFailure("Проверьте подключение группы.");
        var today=DateOnly.FromDateTime(DateTime.UtcNow);
        // Allow the browser's calendar day to differ from UTC by one day.
        if (input.Date<today.AddDays(-7) || input.Date>today.AddDays(1) ||
            new[]{input.Reach,input.Visitors,input.Subscribed,input.Unsubscribed}.Any(n=>n is <0 or >9007199254740991))
            throw new VkFailure("Проверьте дату и счётчики за последние семь дней.");
        var date=input.Date.ToDateTime(TimeOnly.MinValue,DateTimeKind.Utc);
        if (snapshot.Days.Any(d=>d.Date.Date==date))
            throw new VkFailure("За этот день уже есть отчёт ВК. Обновите страницу.");
        var entered=(snapshot.EnteredDays ?? []).Where(d=>d.Date!=date).ToList();
        if ((input.Reach ?? input.Visitors ?? input.Subscribed ?? input.Unsubscribed) != null)
            entered.Add(new(date,input.Reach,input.Visitors,input.Subscribed,input.Unsubscribed));
        c.Vk=snapshot with { EnteredDays=entered.OrderByDescending(d=>d.Date).Take(7).ToArray() };
        await db.SaveChangesAsync(ct);
    }

    public async Task Sync(Guid id,CancellationToken ct)
    {
        var c = await Find(id,ct);
        try
        {
            var access = await Bound(c,ct);
            c.Vk = await Snapshot(access,c.VkId!.Value,c.Vk!.Managed,c.Vk,ct);
            c.VkError = null;
        }
        catch (VkFailure e) { c.VkError=e.Message; }
        c.NextSync = c.VkMode == "manual" ? null : DateTime.UtcNow.AddHours(1);
        await db.SaveChangesAsync(ct);
    }

    private async Task Unschedule(Guid? id, CancellationToken ct)
    {
        var queued = await db.Posts.Where(x=>x.Delivery=="queued" && (id==null || x.CommunityId==id)).ToListAsync(ct);
        foreach (var post in queued) post.Delivery="none";
    }

    public async Task Mode(Guid id, VkMode input,CancellationToken ct)
    {
        var c = await Find(id,ct);
        if (input.Mode is not ("manual" or "sync" or "auto") || c.Vk == null)
            throw new VkFailure("Недоступный режим.");
        if (input.Mode != "manual")
        {
            var access = await Bound(c,ct);
            if (input.Mode=="auto" && (!(c.Vk.Managed || c.Vk.GroupKey) || access.ReadOnly))
                throw new VkFailure("Только для управляемых сообществ.");
        }
        if (input.Mode != "auto") await Unschedule(id,ct);
        c.VkMode=input.Mode;
        c.NextSync=input.Mode=="manual" ? null : DateTime.UtcNow.AddHours(1);
        await db.SaveChangesAsync(ct);
    }

    public async Task Disconnect(Guid? id,CancellationToken ct)
    {
        List<Community> groups;
        if (id.HasValue) groups = [await Find(id.Value,ct)];
        else
        {
            auth.Cancel();
            db.VkGrants.RemoveRange(await db.VkGrants.ToListAsync(ct));
            groups=await db.Communities.Where(c=>c.VkBinding!=null).ToListAsync(ct);
        }
        await Unschedule(id,ct);
        foreach (var c in groups)
        {
            // Preserve VK number for historical links and prevent publishing old content to another group.
            c.Vk=null;
            c.VkBinding=null;
            c.VkMode="manual";
            c.VkError=null;
            c.NextSync=null;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task Deliver(Guid id,Guid postId,VkSend request,CancellationToken ct,bool scheduled=false)
    {
        var c=await Find(id,ct);
        var post=await db.Posts.SingleOrDefaultAsync(p=>p.Id==postId && p.CommunityId==id,ct);
        if (post == null || post.State!="approved" || post.WallId!=null || request.VkId!=c.VkId ||
            c.Vk is not ({ Managed:true } or { GroupKey:true }) || c.Vk.Group.Id!=request.VkId)
            throw new VkFailure("Проверьте группу и одобрение записи.");
        if (request.Action=="cancel" && post.Delivery=="queued")
        {
            post.Delivery="none";
            await db.SaveChangesAsync(ct);
            return;
        }
        if (scheduled ? post.Delivery!="queued" || c.VkMode!="auto" || post.PlannedAt>DateTime.UtcNow :
            post.Delivery is not ("none" or "failed"))
            throw new VkFailure("Статус отправки изменился. Обновите план.");
        if (request.Action=="queue" && !scheduled)
        {
            if (c.VkMode!="auto") throw new VkFailure("Включите режим «По расписанию» в разделе «ВКонтакте».");
            if (request.ExpectedDelivery!=null && request.ExpectedDelivery!=post.Delivery)
                throw new VkFailure("Статус отправки изменился. Обновите план.");
            var when=request.PlannedAt?.UtcDateTime ?? post.PlannedAt;
            if (c.Vk.GroupKey) await auth.CheckGroupOwner(db,c.VkBinding,ct);
            else await Bound(c,ct);
            if (when<=DateTime.UtcNow) throw new VkFailure("Время прошло. Выберите новое время публикации.");
            post.PlannedAt=when;
            post.Delivery="queued";
            post.DeliveryError=null;
            await db.SaveChangesAsync(ct);
            return;
        }
        if (request.Action!="publish") throw new VkFailure("Проверьте время и режим публикации.");
        VkAccess access;
        try
        {
            if (scheduled && post.PlannedAt < DateTime.UtcNow.AddMinutes(-15))
                throw new VkFailure("Пропущено время отправки. Опубликуйте вручную.");
            if (c.Vk.GroupKey)
            {
                await auth.CheckGroupOwner(db,c.VkBinding,ct);
                access=await VerifiedKey(request.VkId,ct);
            }
            else
            {
                access=await Bound(c,ct);
                await RequireEditor(access,request.VkId,ct);
            }
            if (scheduled && post.PlannedAt < DateTime.UtcNow.AddMinutes(-15))
                throw new VkFailure("Пропущено время отправки. Выберите новое время публикации.");
        }
        catch (VkFailure ex)
        {
            post.Delivery="failed";
            post.DeliveryError="Запрос на публикацию не отправлялся. " + ex.Message;
            await db.SaveChangesAsync(ct);
            return;
        }
        // Commit a concurrency-checked claim before any irreversible request.
        post.Delivery="sending";
        post.DeliveryError=null;
        await db.SaveChangesAsync(ct);
        try
        {
            post.WallId=await client.Publish(access,request.VkId,post);
            post.Delivery="published";
        }
        catch (VkFailure ex)
        {
            post.Delivery=ex.Uncertain ? "unknown" : "failed";
            post.DeliveryError=ex.Message;
        }
        await db.SaveChangesAsync(CancellationToken.None);
    }

    public async Task Tick(CancellationToken ct)
    {
        var now=DateTime.UtcNow;
        var due=await (from p in db.Posts
                       join c in db.Communities on p.CommunityId equals c.Id
                       where p.State=="approved" && p.Delivery=="queued" && p.PlannedAt<=now
                           && c.VkMode=="auto" && c.VkId!=null
                       orderby p.PlannedAt
                       select new {p.CommunityId,p.Id,c.VkId}).FirstOrDefaultAsync(ct);
        if (due != null)
        {
            await Deliver(due.CommunityId,due.Id,new("publish",due.VkId!.Value),ct,true);
            return;
        }
        var next=await db.Communities.Where(c=>c.VkMode!="manual" && c.NextSync<=now)
            .OrderBy(c=>c.NextSync).Select(c=>(Guid?)c.Id).FirstOrDefaultAsync(ct);
        if (next.HasValue) await Sync(next.Value,ct);
    }
}

public sealed class VkScheduler(IServiceScopeFactory scopes, VkAuth auth, ILogger<VkScheduler> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await auth.Gate.WaitAsync(stoppingToken);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<VkService>().Tick(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogWarning("VK job failed ({ErrorType})", ex.GetType().Name); }
            finally { auth.Gate.Release(); }
        }
    }
}
