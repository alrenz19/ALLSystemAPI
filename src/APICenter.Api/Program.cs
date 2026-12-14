using APICenter.Api;
using APICenter.Api.Admin;
using APICenter.Api.Approvals;
using APICenter.Api.Auth;
using APICenter.Api.Infrastructure;
using APICenter.Identity;
using APICenter.Modules.Kit;
using FluentValidation;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
var env = builder.Environment;

builder.Host.UseSerilog((_, lc) => lc
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", LogEventLevel.Fatal) // its text can carry exception messages
    .Enrich.FromLogContext()
    .WriteTo.File(new CompactJsonFormatter(), Path.Combine(config["Logging:Directory"] ?? "logs", "api-.json"),
        rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30));

builder.Host.UseWindowsService(); // no-op when run from a console
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30)); // workers finish their cycle, then stop

builder.WebHost.ConfigureKestrel(o => { o.AddServerHeader = false; o.Limits.MaxRequestBodySize = 1_048_576; });

builder.Services.AddApiAuth(config, env);
builder.Services.AddValidatorsFromAssemblyContaining<Program>(includeInternalTypes: true);
ApprovalEndpoints.AddValidators(builder.Services);
builder.Services.AddScoped<PasswordResetService>();
if (config.GetValue("Workers:Enabled", true))
{
    builder.Services.AddHostedService<EmailOutboxWorker>();
    builder.Services.AddHostedService<TokenPruneWorker>();
}
builder.Services.AddSingleton<ModuleResilienceRegistry>();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks().AddCheck("identity-db", new IdentityDbCheck(config));
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
    o.KnownProxies.Clear(); o.KnownIPNetworks.Clear();
    foreach (var ip in (config["ForwardedHeaders:KnownProxies"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        o.KnownProxies.Add(System.Net.IPAddress.Parse(ip)); // gateway IPs only; nothing else is trusted
});
foreach (var m in ModuleCatalog.All) ModuleHost.Register(builder.Services, config, m);

var app = builder.Build();
if (string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("Identity"))) throw new InvalidOperationException("ConnectionStrings__Identity is not set.");

if (Cli.IsCommand(args)) return await Cli.RunAsync(app.Services, args);
StartupChecks.RequireKnownProxies(env, config["ForwardedHeaders:KnownProxies"]); // fail fast; CLI commands do not need it
StartupChecks.RequireVersionKey(env, config[RowVersion.KeyVariable]);

app.UseForwardedHeaders();
app.UseMiddleware<CorrelationMiddleware>();
app.UseExceptionHandler(e => e.Run(ctx =>
    ProblemMapping.WriteAsync(ctx, ProblemMapping.Map(ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error ?? new Exception()))));
app.UseMiddleware<RequestLoggingMiddleware>();
if (!env.IsDevelopment()) app.UseHsts();
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h.XContentTypeOptions = "nosniff"; h.CacheControl = "no-store"; h.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'"; h["Referrer-Policy"] = "no-referrer";
    await next();
});
app.UseStatusCodePages(ctx => ProblemMapping.WriteAsync(ctx.HttpContext, new ProblemInfo(ctx.HttpContext.Response.StatusCode, ProblemMapping.CodeFor(ctx.HttpContext.Response.StatusCode))));
// management endpoints: reachable only on the management port (firewall: gateway only). The socket's local port decides, not the Host header.
var mgmt = config["MgmtPort"];
if (string.IsNullOrWhiteSpace(mgmt) && !env.IsDevelopment() && !env.IsEnvironment("Testing"))
    throw new InvalidOperationException("MgmtPort is not set: health endpoints must not sit on the public port.");
if (!env.IsDevelopment() && !env.IsEnvironment("Testing"))
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        var bound = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses ?? [];
        if (StartupChecks.MgmtPortBound(mgmt, bound)) return;
        app.Logger.LogCritical("MgmtPort {MgmtPort} is not bound by any Kestrel endpoint: health checks are unreachable. Stopping.", mgmt);
        Environment.ExitCode = 1;
        app.Lifetime.StopApplication();
    });
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/health") && !HostPolicy.OnManagementPort(ctx.Connection.LocalPort, mgmt)) { ctx.Response.StatusCode = 404; return; }
    await next();
});
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

var health = app.MapGroup("/health").AllowAnonymous();
health.MapHealthChecks("/live", new() { Predicate = _ => false });
health.MapHealthChecks("/ready"); // identity DB only: a module outage never removes an instance from rotation

TokenEndpoint.Map(app);

var v1 = app.MapGroup("/api/v1").RequireRateLimiting("client");
PasswordResetEndpoints.Map(v1);
AggregateEndpoint.Map(v1);

var admin = v1.MapGroup("/admin").RequireAuthorization(ApiAuth.AdminPolicy).AddEndpointFilter(new CallerContextFilter(CallerMode.Admin));
UsersEndpoints.Map(admin);
SystemsEndpoints.Map(admin);
ClientsEndpoints.Map(admin);
AuditEndpoints.Map(admin);
ApprovalsAdminEndpoints.Map(admin);

foreach (var def in app.Services.GetServices<ModuleDefinition>())
{
    var group = v1.MapGroup("/" + def.Code).WithTags(def.Code);
    group.AddEndpointFilter(new CallerContextFilter(CallerMode.System, def.Code, def.AuditReads)); // identity and scope first
    group.AddEndpointFilter(new ModuleGuardFilter(def.Code));                                      // then this module's breaker
    def.Map(group);
    if (def.ApprovalSource is not null) ApprovalEndpoints.Map(group, def.Code, ApprovalPolicy.WritesEnabled(config, def.Key));
}

if (HostPolicy.OpenApiEnabled(env)) app.MapOpenApi().AllowAnonymous();

app.Run();
return 0;

public partial class Program;

internal sealed class IdentityDbCheck(IConfiguration config) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        await using var db = new IdentityDb(new DbContextOptionsBuilder<IdentityDb>().UseSqlServer(config.GetConnectionString("Identity")).Options);
        return await db.Database.CanConnectAsync(ct) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
    }
}
