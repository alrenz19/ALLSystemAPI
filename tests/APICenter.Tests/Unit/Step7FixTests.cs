using System.Collections.Immutable;
using System.Diagnostics;
using System.Net.Mail;
using System.Security.Claims;
using APICenter.Api.Admin;
using APICenter.Api.Auth;
using APICenter.Api.Infrastructure;
using APICenter.Gateway;
using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace APICenter.Tests.Unit;

// Step 7 security fixes. Each test fails on the code before the fix (most of them do not even compile without it).
public class Step7FixTests
{
    private static IConfiguration Cfg(params (string k, string v)[] kv) =>
        new ConfigurationBuilder().AddInMemoryCollection(kv.Select(x => new KeyValuePair<string, string?>(x.k, x.v))).Build();

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    // 1. lockout DoS
    [Fact]
    public void OneIp_IsDelayed_AtThePerIpLimit_AccountLockIsMuchHigher()
    {
        var o = new AuthOptions();
        Assert.Equal(TimeSpan.Zero, LockoutPolicy.IpDelay(o.LockoutPerIpMaxAttempts - 1, o));
        Assert.True(LockoutPolicy.IpDelay(o.LockoutPerIpMaxAttempts, o) > TimeSpan.Zero);
        Assert.True(LockoutPolicy.AccountThreshold(o) > o.LockoutPerIpMaxAttempts * 2);   // a few guesses cannot lock the owner out
    }

    [Fact]
    public void IpFailureCount_IsPerAccountAndIp_AndOnlyCountsFailedLogins()
    {
        using var db = new IdentityDb(new DbContextOptionsBuilder<IdentityDb>().UseSqlServer("Server=never_opened;Database=x").Options);
        var sql = AccessQueries.IpFailures(db, Guid.NewGuid(), "203.0.113.9", DateTime.UtcNow).ToQueryString();
        Assert.Contains("[Ip]", sql);
        Assert.Contains("[UserId]", sql);
        Assert.Contains("login", sql);
    }

    [Theory]
    [InlineData("/connect/token", true)]
    [InlineData("/api/v1/auth/password-reset/request", true)]
    [InlineData("/api/v1/sample/items", false)]
    [InlineData("/health/live", false)]
    public void Gateway_GlobalAuthLimit_CoversOnlyTheAuthSurface(string path, bool expected) =>
        Assert.Equal(expected, GatewayLimits.IsAuthPath(new PathString(path)));

    [Fact]
    public void GatewayProgram_InstallsTheGlobalAuthLimiter() =>
        Assert.Contains("GlobalLimiter", File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot(), "src", "APICenter.Gateway", "Program.cs")));

    // 2. self-link and self-grant
    [Fact]
    public void AdminActingOnSelf_IsDetected()
    {
        var me = Guid.NewGuid();
        Assert.True(SystemsEndpoints.IsSelf(me, me));
        Assert.False(SystemsEndpoints.IsSelf(me, Guid.NewGuid()));
        Assert.False(SystemsEndpoints.IsSelf(null, me));
    }

    // 3. machine read on PII systems
    [Fact]
    public void MachineRead_OnPiiSystem_IsBlockedUnlessTheModuleFlagIsTrue()
    {
        Assert.False(MachineReadPolicy.Allowed(Cfg(), "hr-labor", "HrLabor"));
        Assert.False(MachineReadPolicy.Allowed(Cfg(("Modules:HrLabor:AllowMachineRead", "false")), "hr-labor", "HrLabor"));
        Assert.True(MachineReadPolicy.Allowed(Cfg(("Modules:HrLabor:AllowMachineRead", "true")), "hr-labor", "HrLabor"));
        Assert.True(MachineReadPolicy.Allowed(Cfg(), "eorder-approval", "EorderApproval"));   // not a PII system
    }

    [Fact]
    public void BlockedScopes_UseTheCompiledModuleKey()
    {
        var def = new ModuleDefinition("hr-labor", "HrLabor", (_, _) => { }, _ => { }, null, false);
        Assert.Equal(["hr-labor:read"], MachineReadPolicy.Blocked(Cfg(), ["hr-labor:read", "other:read"], [def]));
        Assert.Empty(MachineReadPolicy.Blocked(Cfg(("Modules:HrLabor:AllowMachineRead", "true")), ["hr-labor:read"], [def]));
    }

    // 4. approval writes flag
    private static List<string> ApprovalRoutes(bool writes)
    {
        var app = WebApplication.CreateBuilder().Build();
        ApprovalEndpoints.Map(app.MapGroup("/m"), "m", writes);
        return [.. ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => m + " " + e.RoutePattern.RawText))];
    }

    [Fact]
    public void ApprovalWrites_AreNotMapped_ByDefault()
    {
        var routes = ApprovalRoutes(writes: false);
        Assert.Contains("GET /m/approvals/", routes);
        Assert.DoesNotContain(routes, r => r.StartsWith("POST", StringComparison.Ordinal));
        Assert.Contains(ApprovalRoutes(writes: true), r => r.EndsWith("/approve", StringComparison.Ordinal));
        Assert.False(ApprovalPolicy.WritesEnabled(Cfg(), "Sample"));
        Assert.True(ApprovalPolicy.WritesEnabled(Cfg(("Modules:Sample:ApprovalWrites", "true")), "Sample"));
    }

    // 5. SMTP
    [Fact]
    public void Smtp_DefaultsToTls_EvenOnPort25()
    {
        using var smtp = new SmtpClient();
        SmtpPolicy.Apply(smtp, Cfg(("Smtp:Host", "relay.example.invalid"), ("Smtp:Port", "25")));
        Assert.True(smtp.EnableSsl);
    }

    [Fact]
    public void Smtp_PlainRelay_NeedsTheFlag_AndNeverWithCredentials()
    {
        using var smtp = new SmtpClient();
        SmtpPolicy.Apply(smtp, Cfg(("Smtp:Host", "relay.example.invalid"), ("Smtp:AllowPlainRelay", "true")));
        Assert.False(smtp.EnableSsl);
        using var s2 = new SmtpClient();
        Assert.Throws<InvalidOperationException>(() =>
            SmtpPolicy.Apply(s2, Cfg(("Smtp:Host", "h"), ("Smtp:AllowPlainRelay", "true"), ("Smtp:User", "u"), ("Smtp:Password", "p"))));
    }

    // 6. reset timing
    [Fact]
    public async Task ResetRequest_IsPaddedToTheFloor_SoKnownAndUnknownTakeTheSameTime()
    {
        var sw = Stopwatch.StartNew();
        await TimingFloor.PadAsync(Stopwatch.StartNew(), TimeSpan.FromMilliseconds(200), CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds >= 190, sw.ElapsedMilliseconds.ToString());
        var late = Stopwatch.StartNew();
        await TimingFloor.PadAsync(Stopwatch.StartNew(), TimeSpan.Zero, CancellationToken.None);
        Assert.True(late.ElapsedMilliseconds < 100);
        Assert.True(new AuthOptions().ResetMinMilliseconds > 0);
    }

    // 7. management port
    [Fact]
    public void Management_UsesTheLocalPort_NotTheHostHeader()
    {
        Assert.True(HostPolicy.OnManagementPort(7444, "7444"));
        Assert.False(HostPolicy.OnManagementPort(7443, "7444"));
        Assert.True(HostPolicy.OnManagementPort(7443, null));   // Development and Testing: no management port configured
    }

    // 8. token type
    [Fact]
    public void ClientToken_NeverYieldsAUserId_EvenWithAGuidShapedClientId()
    {
        var guid = Guid.NewGuid().ToString();
        var client = TokenEndpoint.BuildClient(guid, ImmutableArray.Create("sample:read"));
        Assert.Null(client.UserGuid());
        Assert.False(TokenKinds.IsValid("client", guid));
        Assert.True(TokenKinds.IsValid("client", "payroll-sync"));
        Assert.False(TokenKinds.IsValid(null, "payroll-sync"));   // unmarked tokens are refused
    }

    [Fact]
    public void UserToken_IsMarkedAsUser()
    {
        var id = Guid.NewGuid();
        var p = TokenEndpoint.Build(id.ToString(), "app", ImmutableArray.Create("offline_access"), "User", "s", DateTimeOffset.UtcNow);
        Assert.Equal(id, p.UserGuid());
        Assert.True(TokenKinds.IsValid(p.FindFirstValue(HttpContextKit.TokenKindClaim), "app"));
        // a principal without the marker is not a user
        Assert.Null(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", id.ToString())])).UserGuid());
    }

    [Theory]
    [InlineData("11111111-2222-3333-4444-555555555555", false)]
    [InlineData("11111111222233334444555555555555", false)]
    [InlineData("payroll-sync", true)]
    public void CreateClient_RejectsGuidShapedClientIds(string clientId, bool valid) =>
        Assert.Equal(valid, new CreateClientValidator().Validate(new CreateClientRequest(clientId, "n", ["client_credentials"], [], true)).Errors.All(e => e.PropertyName != "ClientId"));

    // 9. OpenAPI
    [Theory]
    [InlineData("Development", true)]
    [InlineData("Staging", false)]
    [InlineData("Production", false)]
    public void OpenApi_IsDevelopmentOnly(string env, bool expected) => Assert.Equal(expected, HostPolicy.OpenApiEnabled(new Env(env)));
}
