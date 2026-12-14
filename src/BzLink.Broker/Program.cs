using System.Net.WebSockets;
using BzLink.Broker;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var hub = new SessionHub();

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30),
});

app.MapGet("/", () => Results.Text("BZ Link broker — WebSocket endpoint: /ws\n"));
app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "bz-link-broker" }));

app.Map("/ws", async (HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await ctx.Response.WriteAsync("Expected WebSocket upgrade.");
        return;
    }

    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    try
    {
        await hub.HandleAsync(ws, ctx.RequestAborted);
    }
    catch (WebSocketException)
    {
    }
    catch (OperationCanceledException)
    {
    }
});

app.Run();
