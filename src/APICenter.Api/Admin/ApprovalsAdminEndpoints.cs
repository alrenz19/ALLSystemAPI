using APICenter.Api.Auth;
using APICenter.Api.Infrastructure;
using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;

namespace APICenter.Api.Admin;

public sealed record AdminApprovalDto(Guid Id, string Kind, Guid? TargetUserId, int? RightId, Guid RequestedBy, DateTime RequestedAt, string Status,
    int? ScopeGrantId = null, string? ClientId = null, string[]? Scopes = null);

/// <summary>
/// Second-admin approval for SystemAdmin creation, approver-right grants, user scope grants (D4), :read/:write/:sensitive on PII-system clients,
/// email changes of privileged users and disabling a SystemAdmin. Neither the requester nor the target user can decide; requests expire after the TTL.
/// </summary>
internal static class ApprovalsAdminEndpoints
{
    internal const string PendingTemplate = "admin-approval-pending";

    internal static AdminApprovalDto ToDto(AdminApproval a) => new(a.Id, a.Kind, a.TargetUserId, a.RightId, a.RequestedBy, a.RequestedAt, a.Status,
        a.ScopeGrantId, a.ClientId, a.Scopes?.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Mails every other active SystemAdmin that a change waits for them (outbox; payload = kind and approval id, no personal data).
    /// The caller owns the transaction.
    /// </summary>
    internal static async Task NotifyAdminsAsync(IdentityDb db, IEncryptionService enc, AdminApproval a, CancellationToken ct)
    {
        var admins = await (from u in db.Users join ur in db.UserRoles on u.Id equals ur.UserId
                            where ur.RoleId == IdentityDb.SystemAdminRoleId && u.IsActive && u.Id != a.RequestedBy
                            select new { u.Id, u.EmailEnc }).ToListAsync(ct);
        if (admins.Count == 0) return;
        var now = DateTime.UtcNow;
        var mails = admins.Select(x => (Admin: x, Mail: new EmailOutboxItem { Template = PendingTemplate, ToEnc = "", PayloadEnc = "", NextAttemptAt = now, CreatedAt = now })).ToList();
        db.EmailOutbox.AddRange(mails.Select(m => m.Mail));
        await db.SaveChangesAsync(ct);
        foreach (var (admin, mail) in mails) // the outbox id is DB-generated: encrypt after the insert so both ciphertexts are bound to their row
        {
            mail.ToEnc = enc.Encrypt(enc.Decrypt(admin.EmailEnc, PiiContext.Of("Users", "EmailEnc", admin.Id)), PiiContext.Of("EmailOutbox", "ToEnc", mail.Id));
            mail.PayloadEnc = enc.Encrypt(System.Text.Json.JsonSerializer.Serialize(new { kind = a.Kind, approvalId = a.Id }), PiiContext.Of("EmailOutbox", "PayloadEnc", mail.Id));
        }
        await db.SaveChangesAsync(ct);
    }

    public static void Map(RouteGroupBuilder admin)
    {
        var g = admin.MapGroup("/pending-actions").WithTags("admin-approvals");

        g.MapGet("/", async (HttpContext ctx, IdentityDb db, IConfiguration cfg, IOptions<AuthOptions> auth, CancellationToken ct) =>
        {
            var page = PageQuery.Parse(ctx.Request.Query, RouteKit.MaxPageSize(cfg));
            var cutoff = Cutoff(auth.Value);
            var q = db.AdminApprovals.AsNoTracking().Where(a => a.Status == AdminApprovalRules.Pending && a.RequestedAt > cutoff).OrderBy(a => a.RequestedAt).ThenBy(a => a.Id);
            var rows = await q.Skip(page.Skip).Take(page.PageSize).ToListAsync(ct);
            return Results.Ok(new PagedResult<AdminApprovalDto>([.. rows.Select(ToDto)], page.Page, page.PageSize, await q.LongCountAsync(ct)));
        });

        g.MapPost("/{id:guid}/approve", (Guid id, HttpContext ctx, CancellationToken ct) => Decide(id, true, ctx, ctx.RequestServices, ct));
        g.MapPost("/{id:guid}/reject", (Guid id, HttpContext ctx, CancellationToken ct) => Decide(id, false, ctx, ctx.RequestServices, ct));
    }

    /// <summary>Requests at or before this instant have expired (Auth:AdminApprovalTtlHours, default 72).</summary>
    internal static DateTime Cutoff(AuthOptions o) => DateTime.UtcNow.AddHours(-o.AdminApprovalTtlHours);

    private static async Task<IResult> Decide(Guid id, bool approve, HttpContext ctx, IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<IdentityDb>();
        var audit = sp.GetRequiredService<AuditWriter>();
        var a = await db.AdminApprovals.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw ApiProblem.NotFound();
        var me = ctx.User.UserGuid();
        if (AdminApprovalRules.DenyReason(a.RequestedBy, a.TargetUserId, me) is { } reason)
        {
            await audit.WriteAsync(new AuditRecord(approve ? "approve" : "reject", "denied", ProblemMapping.Correlation(ctx), me, ctx.User.FindFirst("client_id")?.Value,
                Resource: "/api/v1/admin/pending-actions", RecordId: id.ToString(), Reason: reason, Ip: ctx.Connection.RemoteIpAddress?.ToString()), ct);
            throw ApiProblem.Forbidden();
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        var cutoff = Cutoff(sp.GetRequiredService<IOptions<AuthOptions>>().Value);
        var status = approve ? AdminApprovalRules.Approved : AdminApprovalRules.Rejected;
        // one atomic UPDATE decides the winner when two admins click at once; an approval also needs the request to be within its TTL
        // and the requester to still be an active SystemAdmin (a reject is always allowed while pending)
        var rows = await db.AdminApprovals.Where(x => x.Id == id && x.Status == AdminApprovalRules.Pending
                && (!approve || (x.RequestedAt > cutoff
                    && db.Users.Any(u => u.Id == x.RequestedBy && u.IsActive && db.UserRoles.Any(r => r.UserId == u.Id && r.RoleId == IdentityDb.SystemAdminRoleId)))))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status).SetProperty(x => x.DecidedBy, me).SetProperty(x => x.DecidedAt, now), ct);
        if (rows != 1)
        {
            if (approve && await db.AdminApprovals.AnyAsync(x => x.Id == id && x.Status == AdminApprovalRules.Pending, ct))
                throw new ApiProblem(409, ProblemCodes.AlreadyDecided, "The request has expired or its requester is no longer an active admin.");
            throw new ApiProblem(409, ProblemCodes.AlreadyDecided);
        }
        var reset = sp.GetRequiredService<PasswordResetService>();
        if (approve)
        {
            if (a.Kind == AdminApprovalRules.CreateAdmin)
            {
                var user = await db.Users.FirstAsync(u => u.Id == a.TargetUserId, ct);
                user.IsActive = true; user.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
                await reset.IssueAsync(user, "password-set", ctx.Connection.RemoteIpAddress?.ToString(), ct); // the set-password email goes out only now
            }
            else if (a.Kind == AdminApprovalRules.GrantScope && a.ScopeGrantId is { } gid)
            {
                await db.UserScopeGrants.Where(x => x.Id == gid).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, true)
                    .SetProperty(x => x.ApprovedBy, me).SetProperty(x => x.ApprovedAt, now), ct);
            }
            else if (a.Kind == AdminApprovalRules.ClientScope && a.ClientId is { } cid)
            {
                await ClientsEndpoints.AddScopesAsync(sp.GetRequiredService<IOpenIddictApplicationManager>(), sp.GetRequiredService<IConfiguration>(),
                    sp.GetServices<ModuleDefinition>(), cid, a.Scopes?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [], ct);
            }
            else if (a.Kind == AdminApprovalRules.ChangeEmail && a.TargetUserId is { } eu && a.PayloadEnc is { } payload)
            {
                var enc = sp.GetRequiredService<IEncryptionService>();
                await UsersEndpoints.ApplyEmailAsync(db, enc, sp.GetRequiredService<BlindIndex>(), reset, eu,
                    enc.Decrypt(payload, PiiContext.Of("AdminApprovals", "PayloadEnc", a.Id)), ct);
            }
            else if (a.Kind == AdminApprovalRules.DisableAdmin && a.TargetUserId is { } du)
            {
                await UsersEndpoints.DisableAdminAsync(db, du, ct);
            }
            else if (a.RightId is { } rid)
            {
                await db.ApproverRights.Where(r => r.Id == rid).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsActive, true).SetProperty(r => r.GrantedAt, now), ct);
            }
        }
        await tx.CommitAsync(ct);
        ctx.Audit(id.ToString(), ["status", a.Kind], action: approve ? "approve" : "reject");
        a.Status = status;
        return Results.Ok(ToDto(a));
    }
}
