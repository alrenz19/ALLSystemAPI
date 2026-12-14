using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Tests.Integration;

/// <summary>
/// Runs the real host with no database: wiring, deny-by-default, error shape, validation before the DB.
/// Not marked Integration because it needs no server.
/// </summary>
public class HostSmokeTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _f;
    public HostSmokeTests(ApiFactory f) => _f = f;

    [Fact]
    public async Task LiveHealth_IsUp_WithoutADatabase()
    {
        var r = await _f.CreateClient().GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/admin/users")]
    [InlineData("/api/v1/admin/health")]
    [InlineData("/api/v1/approvals/pending")]
    [InlineData("/api/v1/sample/items/")]
    [InlineData("/api/v1/sample/approvals")]
    [InlineData("/api/v1/attendtrack/employee_profiles/")]
    [InlineData("/api/v1/attendtrack/approvals")]
    [InlineData("/api/v1/hr-labor/case_approvals/1")]
    [InlineData("/api/v1/toyo_recruitment/job_offers/")]
    public async Task NoToken_Gives401_Problem_WithCorrelationId(string url)
    {
        var r = await _f.CreateClient().GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        var body = await r.Body();
        Assert.Equal("unauthorized", body.GetProperty("code").GetString());
        Assert.Equal(401, body.GetProperty("status").GetInt32());
        Assert.Equal(body.GetProperty("correlationId").GetString(), r.Headers.GetValues("X-Correlation-Id").Single());
    }

    [Fact]
    public async Task UnknownRoute_WithoutToken_Gives401_NotARouteMap()
    {
        // the fallback policy applies to unmatched paths too: anonymous callers cannot probe which routes exist
        var r = await _f.CreateClient().GetAsync("/nope");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("unauthorized", (await r.Body()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task SecurityHeaders_AreSet_AndNoServerHeader()
    {
        var r = await _f.CreateClient().GetAsync("/health/live");
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("no-store", r.Headers.CacheControl?.ToString());
        Assert.Contains("default-src 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.False(r.Headers.Contains("Server"));
    }

    [Fact]
    public async Task ResetRequest_WithoutCompanyId_Is422WithFieldErrors_BeforeAnyDbCall()
    {
        var r = await _f.CreateClient().PostAsJsonAsync("/api/v1/auth/password-reset/request", new { });
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        var body = await r.Body();
        Assert.Equal("validation_failed", body.GetProperty("code").GetString());
        Assert.True(body.GetProperty("errors").TryGetProperty("companyId", out _));
    }

    [Fact]
    public async Task ResetConfirm_WeakPassword_Is422_BeforeConsumingTheToken()
    {
        var r = await _f.CreateClient().PostAsJsonAsync("/api/v1/auth/password-reset/confirm", new { token = "abc", newPassword = "short" });
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        Assert.True((await r.Body()).GetProperty("errors").TryGetProperty("newPassword", out _));
    }

    [Fact]
    public async Task TokenEndpoint_WithoutClientId_IsRejectedAsInvalidClient()
    {
        var r = await _f.CreateClient().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["grant_type"] = "password", ["username"] = "x", ["password"] = "y" }));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("invalid_client", (await r.Body()).GetProperty("error").GetString());
    }

    [Fact]
    public void OnlyLoginResetAndHealthAreAnonymous_EverythingElseFallsToAuthentication()
    {
        var sources = _f.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToList();
        Assert.Contains(sources, e => e.RoutePattern.RawText == "/api/v1/sample/items/");
        Assert.Contains(sources, e => e.RoutePattern.RawText == "/api/v1/sample/approvals/{id}/approve");
        Assert.Contains(sources, e => e.RoutePattern.RawText == "/api/v1/approvals/pending");
        var anonymous = sources.Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null).Select(e => e.RoutePattern.RawText!).ToList();
        Assert.All(anonymous, p => Assert.True(
            p.StartsWith("/health", StringComparison.Ordinal) || p.StartsWith("/api/v1/auth/", StringComparison.Ordinal) || p == "/connect/token", p));
        // admin routes must carry the admin policy, not just the fallback
        Assert.All(sources.Where(e => e.RoutePattern.RawText!.StartsWith("/api/v1/admin", StringComparison.Ordinal)),
            e => Assert.Contains(e.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == "Admin"));
    }
}
