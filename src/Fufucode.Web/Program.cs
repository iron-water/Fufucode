using System.Net;
using System.Security.Cryptography;
using Fufucode.Core;
using Fufucode.Web;

if (args.Contains("--help"))
{
    Console.WriteLine("Fufucode.Web [--project <目录>] [--data-root <目录>] [--port <端口>]");
    return;
}
var options = new Dictionary<string, string>();
for (var i = 0; i < args.Length; i += 2)
{
    if (i + 1 >= args.Length || args[i] is not ("--project" or "--data-root" or "--port"))
        throw new ArgumentException("参数无效，运行 --help 查看用法。");
    options.Add(args[i], args[i + 1]);
}
var port = int.Parse(options.GetValueOrDefault("--port", "53124"));
var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.WebHost.ConfigureKestrel(server =>
{
    server.Listen(IPAddress.Loopback, port);
    server.Limits.MaxRequestBodySize = 256 * 1024;
});
await using var project = new WebProject(options.GetValueOrDefault("--project", Environment.CurrentDirectory),
    new AppDataLayout(options.GetValueOrDefault("--data-root")));
await using var app = builder.Build();
var pairing = new WebPairing();
app.UseWebSockets();
app.Use(async (ctx, next) =>
{
    var req = ctx.Request;
    var host = req.Host.Host;
    if (host != "127.0.0.1" && host != "localhost" || ctx.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer))
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    var origin = req.Headers.Origin.ToString();
    var extension = Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme == "chrome-extension";
    if (origin.Length > 0 && !extension && origin != $"{req.Scheme}://{req.Host}")
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    if (extension)
    {
        ctx.Response.Headers.AccessControlAllowOrigin = origin;
        ctx.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
        ctx.Response.Headers.AccessControlAllowHeaders = "Authorization, Content-Type";
    }
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    ctx.Response.Headers.ContentSecurityPolicy = "default-src 'self'; connect-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'";
    if (req.Method == "OPTIONS") { ctx.Response.StatusCode = 204; return; }
    if (req.Path.StartsWithSegments("/api") && req.Path != "/api/pair" &&
        !(req.Headers.Authorization == "Bearer " + pairing.Token ||
          ctx.WebSockets.IsWebSocketRequest && ctx.WebSockets.WebSocketRequestedProtocols.Contains(pairing.Token)))
    {
        ctx.Response.StatusCode = 401;
        return;
    }
    try { await next(); }
    catch (InvalidOperationException e) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = 409;
        await ctx.Response.WriteAsJsonAsync(new { accepted = false, message = e.Message });
    }
});

foreach (var (route, file, mime) in new[] {
    ("/", "index.html", "text/html"), ("/workbench.css", "workbench.css", "text/css"),
    ("/workbench.js", "workbench.js", "text/javascript") })
    app.MapGet(route, () => Results.Stream(typeof(WebProject).Assembly.GetManifestResourceStream("client/" + file)!, mime + "; charset=utf-8"));

app.MapPost("/api/pair", (PairRequest body) => pairing.Pair(body.Pin));
app.MapGet("/api/sessions", () => new { sessions = project.Sessions().Select(s => new
    { id = s.Id, title = s.Name ?? "新会话", backend = "FUMO", project = Path.GetFileName(options.GetValueOrDefault("--project", Environment.CurrentDirectory)) }) });
app.MapPost("/api/sessions", async (CancellationToken ct) => new { id = (await project.OpenAsync(null, ct))!.Id });
app.MapPost("/api/sessions/{id}/message", async (string id, MessageRequest body, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(body.Text)) return Results.BadRequest(new { message = "请输入消息。" });
    if (await project.OpenAsync(id, ct) is not { } session) return Results.NotFound();
    if (!session.Chat.CanSend) return Results.Conflict(new { message = "当前会话无法发送。" });
    await session.Chat.SendAsync(body.Text, app.Lifetime.ApplicationStopping);
    return Results.Ok(new { accepted = true });
});
app.MapPost("/api/sessions/{id}/stop", async (string id, CancellationToken ct) =>
{
    if (await project.OpenAsync(id, ct) is not { } session) return Results.NotFound();
    if (!session.Chat.CanStop) return Results.Conflict(new { message = "会话已经停止。" });
    await session.Chat.StopAsync(ct);
    return Results.Ok(new { accepted = true });
});
app.MapPost("/api/sessions/{id}/approval", async (string id, ApprovalRequest body, CancellationToken ct) =>
{
    if (body.Decision is not ("approve" or "approve-session" or "deny")) return Results.BadRequest();
    if (await project.OpenAsync(id, ct) is not { } session) return Results.NotFound();
    return await session.DecideAsync(body.ApprovalId, body.Decision != "deny", body.Decision == "approve-session", ct)
        is { } error ? Results.Conflict(new { message = error }) : Results.Ok(new { accepted = true });
});
app.MapGet("/api/sessions/{id}/events", async (string id, HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest || !ctx.WebSockets.WebSocketRequestedProtocols.Contains("fufucode"))
    { ctx.Response.StatusCode = 400; return; }
    if (await project.OpenAsync(id, ctx.RequestAborted) is not { } session)
    { ctx.Response.StatusCode = 404; return; }
    using var socket = await ctx.WebSockets.AcceptWebSocketAsync("fufucode");
    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, app.Lifetime.ApplicationStopping);
    await session.StreamAsync(socket, lifetime.Token);
});
await app.StartAsync();
Console.WriteLine($"Fufucode Web  {app.Urls.Single()}  PIN {pairing.Pin}");
await app.WaitForShutdownAsync();

internal sealed record PairRequest(string Pin);
internal sealed record MessageRequest(string Text);
internal sealed record ApprovalRequest(string ApprovalId, string Decision);

internal sealed class WebPairing
{
    public string Pin { get; } = RandomNumberGenerator.GetInt32(10000).ToString("D4");
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly object sync = new();
    private int failures;
    private DateTimeOffset lockedUntil;

    public IResult Pair(string pin)
    {
        lock (sync)
        {
            if (DateTimeOffset.UtcNow < lockedUntil) return Results.StatusCode(429);
            if (pin == Pin) { failures = 0; return Results.Ok(new { success = true, token = Token }); }
            if (++failures >= 5)
            {
                lockedUntil = DateTimeOffset.UtcNow.AddMinutes(1);
                failures = 0;
                return Results.StatusCode(429);
            }
            return Results.Unauthorized();
        }
    }
}
