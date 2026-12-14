using System.Net;
using System.Text.Json;
using APICenter.Api.Admin;
using APICenter.Api.Auth;
using APICenter.Api.Infrastructure;
using APICenter.Gateway;
using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace APICenter.Tests.Unit;

// Step 10 red-team and Step 13 readiness fixes. Each test fails (or does not compile) on the code before its fix.
public class Step10FixTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static HttpContext Req(string ip, string path = "/connect/token", string? grant = null)
    {
        var c = new DefaultHttpContext();
        c.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        c.Request.Path = path;
        if (grant is not null) c.Items[GatewayLimits.GrantItem] = grant;
        return c;
    }

    // 1. gateway: per-IP first, then the shared budget; refresh and client_credentials stay out
    [Fact]
    public void Gateway_OneNoisyIp_CannotDrainTheSharedAuthBudget()
    {
        using var limiter = GatewayLimits.AuthGlobal(authPerIp: 3, authGlobal: 5);
        var noisy = Enumerable.Range(0, 50).Count(_ => limiter.AttemptAcquire(Req("203.0.113.1")).IsAcquired);
        Assert.Equal(3, noisy);                                   // stopped by its own cap, only 3 shared permits spent
        var others = Enumerable.Range(0, 5).Count(i => limiter.AttemptAcquire(Req("203.0.113." + (10 + i))).IsAcquired);
        Assert.Equal(2, others);                                  // the 2 left are still available to other callers
    }

    [Theory]
    [InlineData("refresh_token")]
    [InlineData("client_credentials")]
    public void Gateway_RefreshAndClientCredentials_AreOutsideTheSharedBudget(string grant)
    {
        using var limiter = GatewayLimits.AuthGlobal(2, 2);
        Assert.All(Enumerable.Range(0, 100), _ => Assert.True(limiter.AttemptAcquire(Req("203.0.113.5", grant: grant)).IsAcquired));
        Assert.True(limiter.AttemptAcquire(Req("203.0.113.6", grant: "password")).IsAcquired);   // password grant still has its budget
    }

    [Fact]
    public async Task Gateway_ReadsGrantType_AndRewindsTheBodyForTheProxy()
    {
        var c = Req("203.0.113.7");
        var bytes = System.Text.Encoding.UTF8.GetBytes("grant_type=refresh_token&client_id=app");
        c.Request.Method = "POST"; c.Request.ContentType = "application/x-www-form-urlencoded"; c.Request.ContentLength = bytes.Length;
        c.Request.Body = new MemoryStream(bytes);
        await GatewayLimits.CaptureGrantAsync(c);
        Assert.Equal("refresh_token", c.Items[GatewayLimits.GrantItem]);
        Assert.Equal(0, c.Request.Body.Position);
    }

    // 2. NAT
    [Fact]
    public void IpFailures_SlowDown_ButNeverRefuse_AndAreCapped()
    {
        var o = new AuthOptions();
        Assert.Equal(TimeSpan.Zero, LockoutPolicy.IpDelay(o.LockoutPerIpMaxAttempts - 1, o));
        var first = LockoutPolicy.IpDelay(o.LockoutPerIpMaxAttempts, o);
        Assert.True(first > TimeSpan.Zero && LockoutPolicy.IpDelay(o.LockoutPerIpMaxAttempts + 2, o) > first);
        Assert.Equal(TimeSpan.FromSeconds(LockoutPolicy.MaxIpDelaySeconds), LockoutPolicy.IpDelay(10_000, o));
        Assert.DoesNotContain("locked_ip", File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot(), "src", "APICenter.Api", "Auth", "TokenEndpoint.cs")));
    }

    [Fact]
    public void RefreshLimit_IsPerClientAndUser_NotPerIp()
    {
        Assert.DoesNotContain("203.0.113.9", ApiAuth.AuthKey("refresh_token", "app", "203.0.113.9"));
        Assert.Contains("203.0.113.9", ApiAuth.AuthKey("password", "app", "203.0.113.9"));
        var t = new RefreshThrottle(2);
        var user = Guid.NewGuid();
        Assert.True(t.TryAcquire("app", user)); Assert.True(t.TryAcquire("app", user));
        Assert.False(t.TryAcquire("app", user));
        Assert.True(t.TryAcquire("app", Guid.NewGuid()));   // a coworker on the same address is not affected
    }

    // 3. proxies and management port
    [Theory]
    [InlineData("Production", "", false)]
    [InlineData("Production", " , ", false)]
    [InlineData("Production", "10.0.0.5", true)]
    [InlineData("Staging", null, false)]
    [InlineData("Development", "", true)]
    [InlineData("Testing", null, true)]
    public void KnownProxies_EmptyOutsideDevAndTesting_FailsFast(string env, string? proxies, bool ok)
    {
        if (ok) StartupChecks.RequireKnownProxies(new Env(env), proxies);
        else Assert.Throws<InvalidOperationException>(() => StartupChecks.RequireKnownProxies(new Env(env), proxies));
    }

    [Fact]
    public void MgmtPort_MustBeAmongTheBoundAddresses()
    {
        Assert.True(StartupChecks.MgmtPortBound("7444", ["https://[::]:7443", "https://[::]:7444"]));
        Assert.True(StartupChecks.MgmtPortBound("7444", ["http://localhost:7444/"]));
        Assert.False(StartupChecks.MgmtPortBound("7444", ["https://*:7443"]));
        Assert.False(StartupChecks.MgmtPortBound("abc", ["https://*:7443"]));
        Assert.False(StartupChecks.MgmtPortBound(null, ["https://*:7443"]));
    }

    // 4. second admin
    [Fact]
    public void SystemAdminCreation_NeedsApproval_AndRequesterCannotApprove()
    {
        Assert.True(AdminApprovalRules.NeedsApproval(RoleNames.SystemAdmin));
        Assert.False(AdminApprovalRules.NeedsApproval(RoleNames.Approver));
        var a = Guid.NewGuid();
        Assert.False(AdminApprovalRules.CanDecide(a, null, a));
        Assert.False(AdminApprovalRules.CanDecide(a, null, null));
        Assert.True(AdminApprovalRules.CanDecide(a, null, Guid.NewGuid()));
    }

    // 5. self-approval: legacy ids compare like MySQL does
    [Theory]
    [InlineData("a-1", "A-1")]
    [InlineData(" A-1", "A-1 ")]
    public void SelfApproval_IsRefused_RegardlessOfCaseAndSpaces(string requester, string caller)
    {
        var item = new ApprovalItem("sample", "7", "leave", "t", requester, null, DateTime.UtcNow, ApprovalStatus.Pending, null, RowVersion.Compute(7, ApprovalStatus.Pending), "");
        var ctx = new CallerContext(Guid.NewGuid(), "client", new HashSet<string>(), "sample", caller, ["*"]);
        Assert.Equal(403, Assert.Throws<ApiProblem>(() => ApprovalRules.Check(item, ctx, new ApprovalDecision(true, item.Version, null, null))).Status);
    }

    // 6. client narrowing
    [Fact]
    public void ClientPatch_RemovingAScopeOrGrant_IsDetected()
    {
        Assert.True(ClientsEndpoints.Narrowed(["password", "refresh_token"], ["a:read", "b:read"], ["password", "refresh_token"], ["a:read"]));
        Assert.True(ClientsEndpoints.Narrowed(["password", "refresh_token"], ["a:read"], ["password"], ["a:read"]));
        Assert.False(ClientsEndpoints.Narrowed(["password"], ["a:read"], ["password", "client_credentials"], ["a:read", "b:read"]));
    }

    // 7. reset
    [Fact]
    public void Reset_ALiveToken_IsNotReplaced_AndTheIpIsThrottledToo()
    {
        var o = new AuthOptions();
        Assert.Equal("pending", ResetPolicy.Decide(true, 0, 0, o));
        Assert.Equal("throttled", ResetPolicy.Decide(false, o.ResetMaxPerHour, 0, o));
        Assert.Equal("throttled", ResetPolicy.Decide(false, 0, o.ResetMaxPerIpPerHour, o));
        Assert.Equal("issue", ResetPolicy.Decide(false, 0, 0, o));
    }

    // 8. paging
    [Theory]
    [InlineData("2147483647", "100")]
    [InlineData("50000", "100")]
    [InlineData("1000002", "1")]
    public void Paging_PastTheOffsetCap_Is422_NeverANegativeOffset(string page, string size) =>
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => PageQuery.Parse(page, size, 100)).Status);

    [Fact]
    public void Paging_LastAllowedPage_StillWorks() => Assert.Equal(PageQuery.MaxSkip, PageQuery.Parse("101", "100", 100).Skip); // offset 10,000 is the deepest allowed

    // B1, B2, M1
    [Fact]
    public void BothHosts_RunAsWindowsService_WithAShutdownTimeout()
    {
        foreach (var proj in new[] { "APICenter.Api", "APICenter.Gateway" })
        {
            var dir = Path.Combine(ArchitectureTests.RepoRoot(), "src", proj);
            var program = File.ReadAllText(Path.Combine(dir, "Program.cs"));
            Assert.Contains("UseWindowsService()", program);
            Assert.Contains("ShutdownTimeout", program);
            Assert.Contains("Microsoft.Extensions.Hosting.WindowsServices", File.ReadAllText(Path.Combine(dir, proj + ".csproj")));
        }
    }

    [Fact]
    public void Gateway_LogsToARollingFile_WithoutRequestLogging()
    {
        var dir = Path.Combine(ArchitectureTests.RepoRoot(), "src", "APICenter.Gateway");
        var program = File.ReadAllText(Path.Combine(dir, "Program.cs"));
        Assert.Contains("RollingInterval.Day", program);
        Assert.Contains("Logging:Directory", program);
        Assert.DoesNotContain("UseSerilogRequestLogging", program);   // no IPs or identifiers in the log
        Assert.Contains("Serilog.Sinks.File", File.ReadAllText(Path.Combine(dir, "APICenter.Gateway.csproj")));
    }

    [Fact]
    public void ApiProductionTemplate_HasEndpoints_MgmtPort_LogDirectory_AndOnlyPlaceholders()
    {
        var text = File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot(), "src", "APICenter.Api", "appsettings.Production.template.json"));
        var root = JsonDocument.Parse(text).RootElement;
        Assert.Equal("https://*:7443", root.GetProperty("Kestrel").GetProperty("Endpoints").GetProperty("Https").GetProperty("Url").GetString());
        Assert.Equal("https://*:7444", root.GetProperty("Kestrel").GetProperty("Endpoints").GetProperty("Mgmt").GetProperty("Url").GetString());
        Assert.Equal("7444", root.GetProperty("MgmtPort").GetString());
        var cert = root.GetProperty("Kestrel").GetProperty("Certificates").GetProperty("Default");
        Assert.Equal("My", cert.GetProperty("Store").GetString());
        Assert.StartsWith("<", cert.GetProperty("Subject").GetString());
        Assert.StartsWith("<", root.GetProperty("Logging").GetProperty("Directory").GetString());
        Assert.DoesNotMatch("(?i)\"[^\"]*(password|pwd|secret)[^\"]*\"\\s*:", text);   // no secret-named keys
    }
}
