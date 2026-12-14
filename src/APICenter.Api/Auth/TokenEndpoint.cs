using System.Collections.Immutable;
using System.Security.Claims;
using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace APICenter.Api.Auth;

/// <summary>
/// Token endpoint (OpenIddict passthrough). Wrong password, unknown company_id, disabled and locked accounts
/// all return the same invalid_grant (no 423, no enumeration); the real reason goes to the audit log.
/// </summary>
/// <summary>Refresh-grant limit per client and user (per instance, like the other limiters).</summary>
public sealed class RefreshThrottle(int perMinute)
{
    private readonly System.Threading.RateLimiting.PartitionedRateLimiter<string> limiter =
        System.Threading.RateLimiting.PartitionedRateLimiter.Create<string, string>(k => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(k,
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));

    public bool TryAcquire(string clientId, Guid userId) => limiter.AttemptAcquire(clientId + ":" + userId).IsAcquired;
}

/// <summary>
/// Decision D4 per user: `{system}:read`, `{system}:write` and `{system}:sensitive` need an active UserScopeGrant (granted by two admins),
/// `{system}:approve` an active link to the active system, `apicenter:admin` the SystemAdmin role. Other scopes (offline_access)
/// stay governed by the client's permissions. Client credentials are not checked here.
/// </summary>
public static class ScopeEntitlements
{
    public const string Read = "read", Write = "write", Sensitive = "sensitive", Approve = "approve";

    /// <summary>"hr-labor:read" gives ("hr-labor", "read"); null when the scope has no system prefix.</summary>
    public static (string Code, string Kind)? Split(string scope)
    {
        var i = scope.IndexOf(':', StringComparison.Ordinal);
        return i <= 0 || i == scope.Length - 1 ? null : (scope[..i], scope[(i + 1)..]);
    }

    /// <summary>A scope that needs a per-user entitlement row.</summary>
    public static bool NeedsGrant(string scope) => scope != ApiAuth.AdminScope && Split(scope) is { Kind: Read or Write or Sensitive };

    /// <summary>The requested scopes the user may not hold. Pure: tested without a database.</summary>
    public static List<string> Denied(IEnumerable<string> requested, string? role, IReadOnlySet<string> granted, IReadOnlySet<string> linkedSystems) =>
    [.. requested.Where(s => s == ApiAuth.AdminScope ? role != RoleNames.SystemAdmin
        : Split(s) is { } p && (p.Kind is Read or Write or Sensitive ? !granted.Contains(s) : p.Kind == Approve && !linkedSystems.Contains(p.Code)))];

    public static async Task<List<string>> DeniedAsync(IdentityDb db, Guid userId, string? role, IEnumerable<string> scopes, CancellationToken ct)
    {
        var list = scopes.ToList();
        HashSet<string> granted = list.Any(NeedsGrant) ? [.. await AccessQueries.GrantedScopes(db, userId).ToListAsync(ct)] : [];
        HashSet<string> linked = list.Any(s => s != ApiAuth.AdminScope && Split(s) is { Kind: Approve }) ? [.. await AccessQueries.LinkedSystems(db, userId).ToListAsync(ct)] : [];
        return Denied(list, role, granted, linked);
    }
}

internal static class TokenEndpoint
{
    private const string Scheme = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;
    internal const string StampClaim = "stamp", AuthTimeClaim = "auth_time";
    private const string BadCredentials = "The credentials are invalid.";

    public static void Map(IEndpointRouteBuilder app) =>
        app.MapPost("/connect/token", Handle).AllowAnonymous().RequireRateLimiting("auth").ExcludeFromDescription();

    private static async Task<IResult> Handle(HttpContext ctx, IdentityDb db, AuditWriter audit, ILookupNormalizer normalizer,
        IPasswordHasher<User> hasher, IOptions<AuthOptions> opt, IOpenIddictApplicationManager apps, RefreshThrottle refreshThrottle, CancellationToken ct)
    {
        var request = ctx.GetOpenIddictServerRequest() ?? throw new InvalidOperationException("OpenIddict request is missing.");
        var ip = ctx.Connection.RemoteIpAddress?.ToString();
        var auth = opt.Value;

        // OpenIddict has no enabled flag: a client disabled by the admin API must not get new tokens
        if (request.ClientId is { } cid && await apps.FindByClientIdAsync(cid, ct) is { } app
            && (await apps.GetPropertiesAsync(app, ct)).ContainsKey("disabled"))
            return Fail(Errors.InvalidClient, "The client is disabled.");

        if (request.IsPasswordGrantType()) return await Password(ctx, request, db, audit, normalizer, hasher, auth, ip, ct);
        if (request.IsRefreshTokenGrantType()) return await Refresh(ctx, request, db, audit, auth, refreshThrottle, ip, ct);
        if (request.IsClientCredentialsGrantType()) return await ClientCredentials(ctx, request, audit, ip, ct);
        return Fail(Errors.UnsupportedGrantType, "The grant type is not supported.");
    }

    private static async Task<IResult> Password(HttpContext ctx, OpenIddictRequest request, IdentityDb db, AuditWriter audit,
        ILookupNormalizer normalizer, IPasswordHasher<User> hasher, AuthOptions auth, string? ip, CancellationToken ct)
    {
        var company = request.Username?.Trim();
        var password = request.Password ?? "";
        var clientId = request.ClientId;
        var cid = ProblemCorrelation(ctx);

        Task Audit(string result, Guid? userId = null) => audit.WriteAsync(new AuditRecord("login", result, cid, userId, clientId, company, Ip: ip), ct);

        if (string.IsNullOrEmpty(company) || company.Length > 64 || password.Length is 0 or > PasswordPolicy.Max)
        {
            await Argon2PasswordHasher.RunBoundedAsync(() => { Argon2PasswordHasher.BurnTime(password.Length > PasswordPolicy.Max ? "x" : password); return 0; }, ct);
            await Audit("failure");
            return Fail(Errors.InvalidGrant, BadCredentials);
        }

        var norm = normalizer.NormalizeName(company);
        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedUserName == norm, ct);
        if (user is null)
        {
            await Argon2PasswordHasher.RunBoundedAsync(() => { Argon2PasswordHasher.BurnTime(password); return 0; }, ct);
            await Audit("failure");
            return Fail(Errors.InvalidGrant, BadCredentials);
        }

        // always verify, so locked and disabled accounts cost the same as a wrong password
        var verified = await Argon2PasswordHasher.RunBoundedAsync(() => hasher.VerifyHashedPassword(user, user.PasswordHash!, password), ct); // null is handled by the hasher (dummy verify)
        var passwordOk = verified != PasswordVerificationResult.Failed;
        var locked = user.LockoutEnd is { } end && end > DateTimeOffset.UtcNow;

        if (locked) { await Audit("locked", user.Id); return Fail(Errors.InvalidGrant, BadCredentials); }
        if (!user.IsActive) { await Audit("disabled", user.Id); return Fail(Errors.InvalidGrant, BadCredentials); }
        // per account+IP: an IP that keeps failing is slowed down (same delay for right and wrong passwords), never refused,
        // so a coworker on the same NAT address cannot lock the owner out
        var since = DateTime.UtcNow.AddMinutes(-auth.LockoutMinutes);
        var delay = LockoutPolicy.IpDelay(await AccessQueries.IpFailures(db, user.Id, ip, since).CountAsync(ct), auth);
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
        if (!passwordOk)
        {
            // account-wide lock needs many failures across all IPs (atomic UPDATE, unchanged)
            var r = await AccessQueries.RegisterFailureAsync(db, user.Id, LockoutPolicy.AccountThreshold(auth), TimeSpan.FromMinutes(auth.LockoutMinutes), ct);
            await Audit(r is { FailedCount: 0 } ? "lockout" : "failure", user.Id);
            return Fail(Errors.InvalidGrant, BadCredentials);
        }

        await AccessQueries.ResetFailuresAsync(db, user.Id, ct);
        if (verified == PasswordVerificationResult.SuccessRehashNeeded)
        {
            var rehashed = await Argon2PasswordHasher.RunBoundedAsync(() => hasher.HashPassword(user, password), ct);
            await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, rehashed), ct);
        }

        var role = await RoleOf(db, user.Id, ct);
        var scopes = request.GetScopes();
        // D4: admin needs the role, {system}:read/:sensitive an entitlement, {system}:approve an active link; one refused scope fails the request
        var denied = await ScopeEntitlements.DeniedAsync(db, user.Id, role, scopes, ct);
        if (denied.Count > 0)
        {
            await audit.WriteAsync(new AuditRecord("login", "denied_scope", cid, user.Id, clientId, company, Fields: string.Join(',', denied), Ip: ip), ct);
            return Fail(Errors.InvalidScope, "The requested scope is not allowed.");
        }

        // the contract always returns a refresh token for the password grant; OpenIddict issues one only with offline_access
        if (!scopes.Contains(Scopes.OfflineAccess)) scopes = scopes.Add(Scopes.OfflineAccess);
        var principal = Build(user.Id.ToString(), clientId!, scopes, role, user.SecurityStamp, DateTimeOffset.UtcNow);
        await Audit("success", user.Id);
        return Results.SignIn(principal, authenticationScheme: Scheme);
    }

    private static async Task<IResult> Refresh(HttpContext ctx, OpenIddictRequest request, IdentityDb db, AuditWriter audit, AuthOptions auth, RefreshThrottle throttle, string? ip, CancellationToken ct)
    {
        var info = await ctx.AuthenticateAsync(Scheme);
        if (info.Principal is not { } old || old.GetClaim(HttpContextKit.TokenKindClaim) != HttpContextKit.UserKind
            || !Guid.TryParse(old.GetClaim(Claims.Subject), out var userId))
            return Fail(Errors.InvalidGrant, "The refresh token is invalid.");

        // limited per client+user (found in the token), not per IP: many users share one office address
        if (!throttle.TryAcquire(old.GetClaim("client_id") ?? request.ClientId ?? "", userId)) throw new ApiProblem(429, ProblemCodes.RateLimited, retryAfterSeconds: 60);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        var authTime = long.TryParse(old.GetClaim(AuthTimeClaim), out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : DateTimeOffset.MinValue;
        if (user is null || !user.IsActive || user.SecurityStamp != old.GetClaim(StampClaim)
            || (user.LockoutEnd is { } end && end > DateTimeOffset.UtcNow)
            || authTime.AddHours(auth.SessionMaxHours) < DateTimeOffset.UtcNow)
            return Fail(Errors.InvalidGrant, "The refresh token is invalid.");

        var role = await RoleOf(db, userId, ct);
        // a revoked entitlement or link must not come back through a refresh: same rule as the password grant
        var denied = await ScopeEntitlements.DeniedAsync(db, userId, role, old.GetScopes(), ct);
        if (denied.Count > 0)
        {
            await audit.WriteAsync(new AuditRecord("refresh", "denied_scope", ProblemCorrelation(ctx), userId, old.GetClaim("client_id") ?? request.ClientId,
                Fields: string.Join(',', denied), Ip: ip), ct);
            return Fail(Errors.InvalidScope, "The requested scope is not allowed.");
        }
        // keep the authorization id: otherwise OpenIddict makes a new ad-hoc authorization per refresh and
        // reuse of an old token no longer revokes the newer tokens of the same family
        var p = Build(userId.ToString(), old.GetClaim("client_id") ?? request.ClientId!, old.GetScopes(), role, user.SecurityStamp, authTime, old.GetAuthorizationId());
        return Results.SignIn(p, authenticationScheme: Scheme);
    }

    private static async Task<IResult> ClientCredentials(HttpContext ctx, OpenIddictRequest request, AuditWriter audit, string? ip, CancellationToken ct)
    {
        var scopes = request.GetScopes();
        if (scopes.IsDefaultOrEmpty || scopes.Any(s => !s.EndsWith(":read", StringComparison.Ordinal)))
        {
            await audit.WriteAsync(new AuditRecord("client_token", "denied_scope", ProblemCorrelation(ctx), ClientId: request.ClientId, Ip: ip), ct);
            return Fail(Errors.InvalidScope, "Client credentials may only request read scopes.");
        }
        if (request.ClientId is null || ApiAuth.IsGuidShaped(request.ClientId))
        {
            await audit.WriteAsync(new AuditRecord("client_token", "denied_client", ProblemCorrelation(ctx), Ip: ip), ct);
            return Fail(Errors.InvalidClient, "The client is not allowed.");
        }
        var p = BuildClient(request.ClientId, scopes);
        await audit.WriteAsync(new AuditRecord("client_token", "success", ProblemCorrelation(ctx), ClientId: request.ClientId, Ip: ip), ct);
        return Results.SignIn(p, authenticationScheme: Scheme);
    }

    internal static ClaimsPrincipal BuildClient(string clientId, ImmutableArray<string> scopes)
    {
        var id = new ClaimsIdentity(Scheme, Claims.Name, Claims.Role);
        id.SetClaim(Claims.Subject, clientId).SetClaim("client_id", clientId).SetClaim(HttpContextKit.TokenKindClaim, HttpContextKit.ClientKind);
        var p = new ClaimsPrincipal(id);
        p.SetScopes(scopes);
        p.SetDestinations(_ => [Destinations.AccessToken]);
        return p;
    }

    internal static ClaimsPrincipal Build(string sub, string clientId, ImmutableArray<string> scopes, string? role, string? stamp, DateTimeOffset authTime, string? authorizationId = null)
    {
        var id = new ClaimsIdentity(Scheme, Claims.Name, Claims.Role);
        id.SetClaim(Claims.Subject, sub).SetClaim("client_id", clientId).SetClaim(StampClaim, stamp).SetClaim(HttpContextKit.TokenKindClaim, HttpContextKit.UserKind)
          .SetClaim(AuthTimeClaim, authTime.ToUnixTimeSeconds()); // OpenIddict requires an integer-typed auth_time (a string claim is a 500)
        if (role is not null) id.SetClaim(Claims.Role, role);
        var p = new ClaimsPrincipal(id);
        p.SetScopes(scopes);
        if (authorizationId is not null) p.SetAuthorizationId(authorizationId);
        p.SetDestinations(_ => [Destinations.AccessToken]); // no company_id, name or email in tokens
        return p;
    }

    private static Task<string?> RoleOf(IdentityDb db, Guid userId, CancellationToken ct) =>
        (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id where ur.UserId == userId select r.Name).FirstOrDefaultAsync(ct);

    private static IResult Fail(string error, string description) =>
        Results.Forbid(new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
        }), [Scheme]);

    private static string ProblemCorrelation(HttpContext ctx) => APICenter.Api.Infrastructure.ProblemMapping.Correlation(ctx);
}
