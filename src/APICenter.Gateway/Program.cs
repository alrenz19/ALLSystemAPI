using System.Threading.RateLimiting;
using APICenter.Gateway;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Host.UseWindowsService(); // no-op when run from a console
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
// file log only; no request logging, so no IPs, tokens or bodies are written (YARP at Warning)
builder.Host.UseSerilog((_, lc) => lc
    .MinimumLevel.Warning()
    .Enrich.FromLogContext()
    .WriteTo.File(new CompactJsonFormatter(), Path.Combine(config["Logging:Directory"] ?? "logs", "gateway-.json"),
        rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30));

builder.WebHost.ConfigureKestrel(o => { o.AddServerHeader = false; o.Limits.MaxRequestBodySize = 1_048_576; }); // 1 MB cap

builder.Services.AddReverseProxy().LoadFromConfig(config.GetSection("ReverseProxy"));
builder.Services.AddHealthChecks();

var perIp = config.GetValue<int?>("RateLimit:PerIpPerMinute") ?? 300;
var authPerIp = config.GetValue<int?>("RateLimit:AuthPerIpPerMinute") ?? 10;
var authGlobal = config.GetValue<int?>("RateLimit:AuthGlobalPerMinute") ?? 120;
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = (ctx, _) =>
    {
        ctx.HttpContext.Response.Headers.RetryAfter = "60";
        return ValueTask.CompletedTask;
    };
    // per-IP first, then one shared budget for anonymous auth calls (cap on distributed guessing); refresh/client_credentials are exempt
    o.GlobalLimiter = GatewayLimits.AuthGlobal(authPerIp, authGlobal);
    RateLimitPartition<string> ByIp(HttpContext c, int limit, string name) =>
        RateLimitPartition.GetFixedWindowLimiter($"{name}:{c.Connection.RemoteIpAddress}", _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1) });
    o.AddPolicy("perIp", c => ByIp(c, perIp, "all"));
    // stricter on /connect/* and /api/v1/auth/*; refresh calls (a secret token, often many users behind one NAT IP) use the general bucket
    o.AddPolicy("authPerIp", c => GatewayLimits.IsExemptGrant(c.Items[GatewayLimits.GrantItem] as string) ? ByIp(c, perIp, "refresh") : ByIp(c, authPerIp, "auth"));
});

var app = builder.Build();

if (!app.Environment.IsDevelopment()) app.UseHsts();
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});
app.Use(async (ctx, next) => { await GatewayLimits.CaptureGrantAsync(ctx); await next(); }); // grant_type for the limiters
app.UseRateLimiter();
app.MapHealthChecks("/health/live");   // gateway itself only; /health/ready of the API stays on the management port
app.MapReverseProxy();
app.Run();
