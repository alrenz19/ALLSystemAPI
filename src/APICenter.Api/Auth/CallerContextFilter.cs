using APICenter.Api.Infrastructure;
using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace APICenter.Api.Auth;

public enum CallerMode { Admin, System, UserOnly }

/// <summary>
/// Per-request access check: client scope AND user state, from the identity DB on every call, so
/// disable, role change, password reset and system or client deactivation take effect immediately.
/// 401 stale or unknown user, 403 scope or link, 404 inactive system. Audits denials and successful writes.
/// </summary>
public sealed class CallerContextFilter(CallerMode mode, string? systemCode = null, bool auditReads = false) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext fc, EndpointFilterDelegate next)
    {
        var http = fc.HttpContext;
        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<IdentityDb>();
        var audit = http.RequestServices.GetRequiredService<AuditWriter>();
        var user = http.User;
        var clientId = user.FindFirst("client_id")?.Value ?? "";
        var kind = user.FindFirst(HttpContextKit.TokenKindClaim)?.Value;
        // explicit token type: anything but a marked user or client token is refused; a Guid-shaped client id never passes as a client
        if (!TokenKinds.IsValid(kind, clientId)) throw new ApiProblem(401, ProblemCodes.Unauthorized);
        var userId = user.UserGuid();
        var scopes = user.GetScopes().ToHashSet(StringComparer.Ordinal);
        var method = http.Request.Method;
        var isRead = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        var approvalRoute = http.GetEndpoint()?.Metadata.GetMetadata<ApprovalRouteMarker>() is not null;
        var module = mode == CallerMode.System ? systemCode : null;
        http.Items["module"] = module;

        async Task<ApiProblem> Deny(ApiProblem p)
        {
            await Audit(audit, http, userId, clientId, module, "denied", null);
            return p;
        }

        // 1. scope from the route and HTTP method
        var need = $"{systemCode}:{(approvalRoute ? "approve" : isRead ? "read" : "write")}";
        if (mode == CallerMode.Admin)
        {
            if (!scopes.Contains(ApiAuth.AdminScope) || userId is null) throw await Deny(ApiProblem.Forbidden(ProblemCodes.MissingScope));
        }
        else if (mode == CallerMode.System)
        {
            if (!scopes.Contains(need)) throw await Deny(ApiProblem.Forbidden(ProblemCodes.MissingScope));
        }
        else if (userId is null) throw await Deny(ApiProblem.Forbidden());

        // 2. identity state
        string? legacyId = null;
        if (userId is { } uid)
        {
            var snap = await AccessQueries.Snapshot(db, uid, clientId, systemCode).FirstOrDefaultAsync(ct);
            if (snap is null || !snap.UserActive || snap.SecurityStamp != user.GetClaim("stamp")
                || (snap.LockoutEnd is { } end && end > DateTimeOffset.UtcNow) || AccessQueries.ClientDisabled(snap.ClientProperties))
                throw new ApiProblem(401, ProblemCodes.Unauthorized);
            if (mode == CallerMode.Admin && snap.Role != RoleNames.SystemAdmin) throw await Deny(ApiProblem.Forbidden());
            if (mode == CallerMode.System)
            {
                if (snap.SystemActive != true) throw ApiProblem.NotFound();
                if (snap.LinkActive != true) throw await Deny(ApiProblem.Forbidden(ProblemCodes.NotLinked));
                legacyId = snap.LegacyUserId;
                // D4: a revoked entitlement counts now, not at token expiry
                if (!snap.ReadGranted) scopes.Remove($"{systemCode}:{ScopeEntitlements.Read}");
                if (!snap.SensitiveGranted) scopes.Remove($"{systemCode}:{ScopeEntitlements.Sensitive}");
                if (!snap.WriteGranted) scopes.Remove($"{systemCode}:{ScopeEntitlements.Write}");
                if (!scopes.Contains(need)) throw await Deny(ApiProblem.Forbidden(ProblemCodes.MissingScope));
            }
            else if (scopes.Any(ScopeEntitlements.NeedsGrant))
            {
                var granted = (await AccessQueries.GrantedScopes(db, uid).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
                scopes.RemoveWhere(s => ScopeEntitlements.NeedsGrant(s) && !granted.Contains(s));
            }
        }
        else
        {
            // client credentials: read scope only, no user, sees every row of the granted scope
            if (mode == CallerMode.System && !isRead) throw await Deny(ApiProblem.Forbidden(ProblemCodes.MissingScope));
            if (mode == CallerMode.System && !MachineReadPolicy.Allowed(http.RequestServices.GetRequiredService<IConfiguration>(), systemCode!,
                    http.RequestServices.GetServices<ModuleDefinition>().FirstOrDefault(m => m.Code == systemCode)?.Key ?? systemCode!))
                throw await Deny(ApiProblem.Forbidden(ProblemCodes.MissingScope)); // PII system: machine read needs Modules__{key}__AllowMachineRead
            var c = await AccessQueries.Client(db, clientId, systemCode).FirstOrDefaultAsync(ct);
            if (c is null || AccessQueries.ClientDisabled(c.ClientProperties)) throw new ApiProblem(401, ProblemCodes.Unauthorized);
            if (mode == CallerMode.System && c.SystemActive != true) throw ApiProblem.NotFound();
        }

        IReadOnlyList<string> types = [];
        if (mode == CallerMode.System && approvalRoute && userId is { } u2)
            types = await AccessQueries.ApprovalTypes(db, u2, systemCode!).ToListAsync(ct);

        http.SetCaller(new CallerContext(userId, clientId, scopes, systemCode ?? "", legacyId, types));

        object? result;
        try { result = await next(fc); }
        catch (ApiProblem p) when (p.Status == 403)
        {
            await Audit(audit, http, userId, clientId, module, "denied", http.GetAudit());
            throw;
        }

        if (!isRead || auditReads)
            await Audit(audit, http, userId, clientId, module, "success", http.GetAudit());
        return result;
    }

    private static async Task Audit(AuditWriter audit, HttpContext http, Guid? userId, string clientId, string? module, string result, AuditInfo? info)
    {
        try
        {
            var m = http.Request.Method;
            var action = info?.Action ?? (HttpMethods.IsGet(m) ? "read" : HttpMethods.IsPost(m) ? "create" : HttpMethods.IsDelete(m) ? "delete" : "update");
            var route = (http.GetEndpoint() as Microsoft.AspNetCore.Routing.RouteEndpoint)?.RoutePattern.RawText;
            await audit.WriteAsync(new AuditRecord(action, result, ProblemMapping.Correlation(http), userId, clientId, SystemCode: module,
                Resource: route, RecordId: info?.RecordId, Fields: info?.Fields, Reason: info?.Reason, Ip: http.Connection.RemoteIpAddress?.ToString()));
        }
        catch (Exception e)
        {
            // data is already committed: keep the success response, raise a critical log (type only, no PII)
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Audit")
                .LogCritical("Audit write failed after the operation. correlationId={CorrelationId} exception={ExceptionType}", ProblemMapping.Correlation(http), e.GetType().Name);
        }
    }
}

public static class TokenKinds
{
    /// <summary>"user" always; "client" only when the client id is not Guid-shaped. Missing or unknown kind is invalid.</summary>
    public static bool IsValid(string? kind, string clientId) =>
        kind == HttpContextKit.UserKind || (kind == HttpContextKit.ClientKind && clientId.Length > 0 && !ApiAuth.IsGuidShaped(clientId));
}
