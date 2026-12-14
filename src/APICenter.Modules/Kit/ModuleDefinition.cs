using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Modules.Kit;

/// <summary>
/// A module is its route group plus its DbContext plus an optional approval source.
/// <paramref name="LegacyIdRule"/> turns an admin-entered legacy user id into the module's canonical form (null = invalid).
/// Default <see cref="LegacyIds.CanonicalText"/>; integer-id systems use <see cref="LegacyIds.CanonicalInt"/>.
/// </summary>
public sealed record ModuleDefinition(
    string Code, string Key,
    Action<IServiceCollection, IConfiguration> AddServices,
    Action<RouteGroupBuilder> Map,
    Type? ApprovalSource,
    bool AuditReads,
    Func<string?, string?>? LegacyIdRule = null)
{
    public string? CanonicalLegacyId(string? raw) => (LegacyIdRule ?? LegacyIds.CanonicalText)(raw);
}

/// <summary>Set by the Api filter once identity checks pass. Modules never touch Identity or AuditLog.</summary>
public sealed record CallerContext(
    Guid? UserId, string ClientId, IReadOnlySet<string> Scopes, string SystemCode,
    string? LegacyUserId, IReadOnlyList<string> ApprovalTypes)
{
    public bool MayDecide(string approvalType) => ApprovalTypes.Contains("*") || ApprovalTypes.Contains(approvalType);
}

public sealed record AuditInfo(string? RecordId, string? Fields, string? Reason, string? Action);

public static class HttpContextKit
{
    private const string CallerKey = "apicenter.caller", AuditKey = "apicenter.audit";

    /// <summary>Explicit token type set at issuance: "user" (password/refresh grants) or "client" (client credentials).</summary>
    public const string TokenKindClaim = "token_kind", UserKind = "user", ClientKind = "client";

    public static CallerContext GetCaller(this HttpContext ctx) =>
        ctx.Items[CallerKey] as CallerContext ?? throw new InvalidOperationException("CallerContext missing: route is not behind the Api filter.");

    public static void SetCaller(this HttpContext ctx, CallerContext caller) => ctx.Items[CallerKey] = caller;

    /// <summary>The caller, or null outside the Api filter (e.g. a background call).</summary>
    public static CallerContext? FindCaller(this HttpContext ctx) => ctx.Items[CallerKey] as CallerContext;

    /// <summary>Handlers report what they changed. Field NAMES only, never values.</summary>
    public static void Audit(this HttpContext ctx, string? recordId, IEnumerable<string>? fields = null, string? reason = null, string? action = null) =>
        ctx.Items[AuditKey] = new AuditInfo(recordId, fields is null ? null : string.Join(',', fields), reason, action);

    public static AuditInfo? GetAudit(this HttpContext ctx) => ctx.Items[AuditKey] as AuditInfo;

    /// <summary>The user id, only for tokens explicitly marked as user tokens. A client token never yields one, whatever its client id looks like.</summary>
    public static Guid? UserGuid(this ClaimsPrincipal p) =>
        p.FindFirstValue(TokenKindClaim) == UserKind && Guid.TryParse(p.FindFirstValue("sub"), out var g) ? g : null;
}
