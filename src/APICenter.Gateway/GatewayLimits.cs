using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace APICenter.Gateway;

public static class GatewayLimits
{
    public const string GrantItem = "apicenter.grant";

    /// <summary>The anonymous auth surface: token endpoint and password reset. They share one global budget.</summary>
    public static bool IsAuthPath(PathString path) =>
        path.StartsWithSegments("/connect") || path.StartsWithSegments("/api/v1/auth");

    /// <summary>Refresh and client-credentials calls carry a secret token or client secret, not a guessable password: they stay out of the shared budget.</summary>
    public static bool IsExemptGrant(string? grant) => grant is "refresh_token" or "client_credentials";

    /// <summary>Reads grant_type from a small token request body (then rewinds it for the proxy). Null when absent, duplicated, too big or not a form.</summary>
    public static async Task CaptureGrantAsync(HttpContext ctx)
    {
        var r = ctx.Request;
        if (!HttpMethods.IsPost(r.Method) || !r.Path.StartsWithSegments("/connect/token") || !r.HasFormContentType || r.ContentLength is not (> 0 and <= 8192)) return;
        r.EnableBuffering();
        using var reader = new StreamReader(r.Body, System.Text.Encoding.UTF8, false, 1024, leaveOpen: true);
        var text = await reader.ReadToEndAsync();
        r.Body.Position = 0;
        if (QueryHelpers.ParseQuery(text).TryGetValue("grant_type", out var g) && g.Count == 1) ctx.Items[GrantItem] = g[0];
    }

    /// <summary>
    /// Per-IP first, then the shared budget: a caller already over its own cap is refused before it can spend the global permits.
    /// Both stages skip refresh and client-credentials grants.
    /// </summary>
    public static PartitionedRateLimiter<HttpContext> AuthGlobal(int authPerIp, int authGlobal)
    {
        static bool Counts(HttpContext c) => IsAuthPath(c.Request.Path) && !IsExemptGrant(c.Items[GrantItem] as string);
        static FixedWindowRateLimiterOptions Opt(int n) => new() { PermitLimit = n, Window = TimeSpan.FromMinutes(1) };
        return PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, string>(c => Counts(c)
                ? RateLimitPartition.GetFixedWindowLimiter("ip:" + c.Connection.RemoteIpAddress, _ => Opt(authPerIp))
                : RateLimitPartition.GetNoLimiter("none")),
            PartitionedRateLimiter.Create<HttpContext, string>(c => Counts(c)
                ? RateLimitPartition.GetFixedWindowLimiter("auth-global", _ => Opt(authGlobal))
                : RateLimitPartition.GetNoLimiter("none")));
    }
}
