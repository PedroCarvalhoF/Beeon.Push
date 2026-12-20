using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.StaticFiles;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
var directOnly = config["BEEON_DIRECT_ONLY"] is "1" or "true";
var origin = config["BEEON_ORIGIN"]?.TrimEnd('/');
var swaggerEnabled = builder.Environment.IsDevelopment() && origin is null;
var panelKey = config["BEEON_PANEL_KEY"];
var sendKey = config["BEEON_SEND_KEY"];
var subject = config["BEEON_SUBJECT"] ?? "https://beeonmanager.com.br/";
if (origin is null)
    builder.WebHost.UseUrls("http://localhost:5187");
else if (!Uri.TryCreate(origin, UriKind.Absolute, out var url) || url.Scheme != "https" ||
         url.GetLeftPart(UriPartial.Authority) != origin || url.UserInfo != "" || panelKey?.Length is not >= 32)
    throw new InvalidOperationException("Para acesso remoto, configure BEEON_ORIGIN (origem HTTPS) e BEEON_PANEL_KEY com 32 caracteres ou mais.");
if (sendKey is not null && (sendKey.Length < 32 || sendKey == panelKey))
    throw new InvalidOperationException("Use uma BEEON_SEND_KEY exclusiva com 32 caracteres ou mais.");
if (!Uri.TryCreate(subject, UriKind.Absolute, out var contact) ||
    contact.Scheme is not ("https" or "mailto") || contact.IsLoopback)
    throw new InvalidOperationException("Use BEEON_SUBJECT com uma URL HTTPS ou mailto: de contato.");

var dir = Path.GetFullPath(config["BEEON_DATA"] ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Beeon.Push"));
var root = Path.GetFullPath(builder.Environment.WebRootPath ?? "wwwroot");
if ((dir + Path.DirectorySeparatorChar).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Mantenha os dados fora de wwwroot.");
Directory.CreateDirectory(dir);
if (!OperatingSystem.IsWindows() && config["BEEON_DATA"] == null)
    File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
var keys = ServerKeys.Load(dir);
var db = new Store(Path.Combine(dir, "push.db"));
builder.Services.AddSingleton(db);
builder.Services.AddSingleton(_ => new WebGateway(keys, subject, directOnly: directOnly));
builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 4096);
builder.Services.AddHostedService<DispatchWorker>();
if (swaggerEnabled)
    builder.Services.AddOpenApi(SwaggerDocumentation.Configure);
builder.Services.AddRateLimiter(opts =>
{
    opts.RejectionStatusCode = 429;
    opts.AddPolicy("limited", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "-", _ => new FixedWindowRateLimiterOptions
        { PermitLimit = 45, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16 * 1024);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});
var app = builder.Build();
var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Beeon.Push");
const string Cookie = "beeon.push.session";
app.Use(async (ctx, next) =>
{
    var req = ctx.Request;
    if (req.Path.StartsWithSegments("/api"))
    {
        var started = Stopwatch.GetTimestamp();
        ctx.Response.OnCompleted(() =>
        {
            var route = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "/api";
            log.LogInformation("{Method} {Route} → {StatusCode} em {ElapsedMs:F0} ms",
                req.Method, route, ctx.Response.StatusCode, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return Task.CompletedTask;
        });
    }
    var local = origin is null;
    var self = $"{req.Scheme}://{req.Host}";
    var allowed = local
        ? ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip) &&
          self is "http://localhost:5187" or "http://127.0.0.1:5187" or "http://[::1]:5187"
        : req.IsHttps && string.Equals(origin, self, StringComparison.OrdinalIgnoreCase);
    if (!allowed || (req.Headers.TryGetValue("Origin", out var from) &&
        !string.Equals(from.ToString(), self, StringComparison.OrdinalIgnoreCase)))
    { ctx.Response.StatusCode = 403; return; }

    var h = ctx.Response.Headers;
    h.CacheControl = "no-store";
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "no-referrer";
    h.ContentSecurityPolicy = $"default-src 'self'; connect-src 'self' {(req.IsHttps ? "wss" : "ws")}://{req.Host}; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";
    if (req.Path.StartsWithSegments("/api/v1"))
    {
        if (sendKey == null) { ctx.Response.StatusCode = 404; return; }
        if (!Same(req.Headers.Authorization.ToString(), "Bearer " + sendKey))
        { ctx.Response.StatusCode = 401; return; }
    }
    else if (req.Path.StartsWithSegments("/api") || req.Path.StartsWithSegments("/live"))
    {
        if (req.Path.StartsWithSegments("/api") && req.Headers["X-Beeon"] != "panel")
        { ctx.Response.StatusCode = 403; return; }
        string? device = req.Cookies[Cookie] is { Length: 64 } token ? db.FindDevice(Digest(token)) : null;
        if (device == null && req.Path != "/api/session") { ctx.Response.StatusCode = 401; return; }
        ctx.Items["device"] = device;
    }
    await next();
});
var mime = new FileExtensionContentTypeProvider();
mime.Mappings[".webmanifest"] = "application/manifest+json";
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = mime });
app.UseRouting();
app.UseRateLimiter();

if (swaggerEnabled)
{
    app.MapOpenApi("/swagger/{documentName}/swagger.json");
    app.UseSwaggerUI(options =>
    {
        options.DocumentTitle = "Beeon Push API";
        options.SwaggerEndpoint("./v1/swagger.json", "Beeon Push API v1");
    });
}

app.MapPost("/api/session", (HttpContext ctx) =>
{
    if (ctx.Items["device"] is not string device)
    {
        if (origin != null && !Same(ctx.Request.Headers["X-Panel-Key"].ToString(), panelKey!))
            return Results.Unauthorized();
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        device = db.Register(Digest(secret));
        ctx.Response.Cookies.Append(Cookie, secret, new CookieOptions
        {
            HttpOnly = true, Secure = ctx.Request.IsHttps, SameSite = SameSiteMode.Strict,
            Path = "/", MaxAge = TimeSpan.FromDays(30), IsEssential = true
        });
    }
    return Results.Ok(new PanelSession(device, directOnly ? null : keys.PublicKey,
        !directOnly, db.Subscribed(device)));
}).Produces<PanelSession>().RequireRateLimiting("limited");

app.MapGet("/api/history", (HttpContext ctx) => db.History(Device(ctx)));
app.MapPut("/api/subscription", (HttpContext ctx, BrowserSubscription input) =>
{
    if (directOnly) return Results.StatusCode(403);
    if (!WebGateway.Valid(input))
        return Results.BadRequest(new { error = "Assinatura inválida ou provedor ainda não suportado." });
    return db.Subscribe(Device(ctx), input) ? Results.NoContent()
        : Results.Conflict(new { error = "Assinatura vinculada a outra sessão. Desative e ative novamente." });
}).Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status400BadRequest)
    .Produces(StatusCodes.Status409Conflict).RequireRateLimiting("limited");

app.MapDelete("/api/subscription", (HttpContext ctx) =>
{
    db.Unsubscribe(Device(ctx));
    return Results.NoContent();
}).Produces(StatusCodes.Status204NoContent).RequireRateLimiting("limited");

app.MapPost("/api/test/{channel}", (string channel, HttpContext ctx) =>
{
    var message = channel == "push"
        ? new SendRequest(Device(ctx), "Beeon Push", "Teste em segundo plano. Toque para abrir a central.", channel, 15)
        : new SendRequest(Device(ctx), "Estoque", "Há produtos para conferir hoje. Este aviso é um teste.", channel, 0);
    return Queue(message, "test-" + Guid.NewGuid().ToString("N"));
}).Produces<MessageQueued>(StatusCodes.Status202Accepted).Produces(StatusCodes.Status400BadRequest)
    .Produces(StatusCodes.Status404NotFound).Produces(StatusCodes.Status409Conflict).RequireRateLimiting("limited");

// Chave de integração só no servidor. A interface não recebe esse segredo.
app.MapPost("/api/v1/messages", (SendRequest input, HttpContext ctx) =>
    Queue(input, ctx.Request.Headers["Idempotency-Key"].ToString()))
    .Produces<MessageQueued>(StatusCodes.Status202Accepted).Produces(StatusCodes.Status400BadRequest)
    .Produces(StatusCodes.Status401Unauthorized).Produces(StatusCodes.Status403Forbidden)
    .Produces(StatusCodes.Status404NotFound).Produces(StatusCodes.Status409Conflict)
    .RequireRateLimiting("limited");
app.MapHub<LiveHub>("/live");
app.Run();

IResult Queue(SendRequest msg, string key)
{
    if (!msg.Valid() || key.Length is < 1 or > 100 || !key.All(c => char.IsAsciiLetterOrDigit(c) || "-._:".Contains(c)))
        return Results.BadRequest(new { error = "Confira os dados e o cabeçalho Idempotency-Key." });
    if (directOnly && msg.Channel == "push")
        return Results.Json(new { error = "O servidor está em modo direto." }, statusCode: 403);
    var result = db.Enqueue(msg, key);
    IResult? error = result switch
    {
        "missing" => Results.NotFound(new { error = "Dispositivo inexistente." }),
        "unsubscribed" => Results.Conflict(new { error = "Ative o Web Push neste dispositivo." }),
        "conflict" => Results.Conflict(new { error = "Chave de idempotência usada com outro conteúdo." }),
        _ => null
    };
    if (error is not null) return error;

    log.LogInformation("Solicitação aceita para a mensagem {MessageId} ({Channel}, atraso de {DelaySeconds} s)",
        result, msg.Channel, msg.DelaySeconds);
    return Results.Json(new MessageQueued(result), statusCode: 202);
}

static string Device(HttpContext ctx) => (string)ctx.Items["device"]!;
static string Digest(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(
    SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));

public sealed class LiveHub : Hub
{
    public override Task OnConnectedAsync()
    {
        if (Context.GetHttpContext()?.Items["device"] is not string device)
        { Context.Abort(); return Task.CompletedTask; }
        return Groups.AddToGroupAsync(Context.ConnectionId, device);
    }
}
