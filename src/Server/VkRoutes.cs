using Microsoft.EntityFrameworkCore;

public static class VkRoutes
{
    public static void MapVk(this RouteGroupBuilder api)
    {
        var vk = api.MapGroup("/vk");
        vk.AddEndpointFilter(async (context,next) =>
        {
            var http = context.HttpContext;
            var auth = http.RequestServices.GetRequiredService<VkAuth>();
            await auth.Gate.WaitAsync(http.RequestAborted);
            try { return await next(context); }
            catch (VkFailure e) { return Results.BadRequest(new { message = e.Message, vkCode = e.VkCode }); }
            catch (DbUpdateException) { return Results.Conflict(new {message="Конфликт записи. Обновите данные."}); }
            finally { auth.Gate.Release(); }
        });
        Rivals.Map(vk);
        vk.MapGet("/status",(VkAuth auth, Store db, CancellationToken ct)=>auth.Status(db,ct));
        vk.MapPost("/start",(VkAuth auth, HttpContext ctx)=>
            Results.Ok(new { url=auth.Begin(ctx.User.FindFirst("sid")?.Value ?? "") }));
        vk.MapPost("/callback",async (VkCallback input, VkAuth auth, Store db, VkClient client, HttpContext ctx, CancellationToken ct)=>
        {
            await auth.Finish(db,client,ctx.User.FindFirst("sid")?.Value ?? "",input,ct);
            return Results.NoContent();
        });
        vk.MapPost("/disconnect",(VkService service,CancellationToken ct)=>service.Disconnect(null,ct));
        vk.MapPost("/groups",(VkService service,CancellationToken ct)=>service.List(ct));
        vk.MapPost("/link",async (VkLink input,VkService service,CancellationToken ct)=>
            Results.Ok(new { id=await service.Link(input,ct) }));
        vk.MapPost("/{id:guid}/key",(Guid id,VkKeyChoice input,VkService service,CancellationToken ct)=>service.SetGroupKey(id,input,ct));
        vk.MapPost("/{id:guid}/sync",(Guid id,VkService service,CancellationToken ct)=>service.Sync(id,ct));
        vk.MapPost("/{id:guid}/days",(Guid id,VkEnteredDay input,VkService service,CancellationToken ct)=>service.SaveDay(id,input,ct));
        vk.MapPost("/{id:guid}/mode",(Guid id,VkMode input,VkService service,CancellationToken ct)=>service.Mode(id,input,ct));
        vk.MapPost("/{id:guid}/unlink",(Guid id,VkService service,CancellationToken ct)=>service.Disconnect(id,ct));
        vk.MapPost("/{id:guid}/posts/{postId:guid}",(Guid id,Guid postId,VkSend input,VkService service,CancellationToken ct)=>
            service.Deliver(id,postId,input,ct));
    }
}
