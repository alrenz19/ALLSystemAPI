using System.Text.RegularExpressions;
using APICenter.Api.Infrastructure;
using APICenter.Identity;
using APICenter.Modules.Kit;
using FluentValidation;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Routing;
using OpenIddict.Abstractions;

namespace APICenter.Api.Admin;

public sealed record CreateSystemRequest(string? Code, string? Name);
public sealed record PatchSystemRequest(string? Name, bool? IsActive, string? Version);
public sealed record SystemDto(string Code, string Name, bool IsActive, DateTime CreatedAt, string Version);
public sealed record LinkRequest(string? LegacyUserId);
public sealed record LinkDto(Guid UserId, string System, string LegacyUserId, bool IsActive, string Version);
public sealed record GrantRequest(Guid? UserId, string? System, string? ApprovalType);
public sealed record RightDto(int Id, Guid UserId, string System, string ApprovalType, bool IsActive, Guid GrantedBy, DateTime GrantedAt);
public sealed record ScopeGrantRequest(Guid? UserId, string? Scope);
public sealed record ScopeGrantDto(int Id, Guid UserId, string Scope, bool IsActive, Guid RequestedBy, DateTime RequestedAt, Guid? ApprovedBy, DateTime? ApprovedAt, DateTime? RevokedAt);

public sealed class CreateSystemValidator : AbstractValidator<CreateSystemRequest>
{
    public CreateSystemValidator()
    {
        RuleFor(x => x.Code).NotEmpty().Matches("^[a-z0-9_-]{1,50}$");
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
    }
}

public sealed class PatchSystemValidator : AbstractValidator<PatchSystemRequest>
{
    public PatchSystemValidator()
    {
        RuleFor(x => x.Version).NotEmpty().MaximumLength(64);
        RuleFor(x => x.Name!).NotEmpty().MaximumLength(200).When(x => x.Name is not null);
    }
}

public sealed class LinkValidator : AbstractValidator<LinkRequest>
{
    public LinkValidator() => RuleFor(x => x.LegacyUserId).NotEmpty().MaximumLength(64).Must(v => v!.Trim() == v).WithMessage("legacyUserId must not have leading or trailing spaces");
}

public sealed class GrantValidator : AbstractValidator<GrantRequest>
{
    public GrantValidator()
    {
        RuleFor(x => x.UserId).NotNull();
        RuleFor(x => x.System).NotEmpty().MaximumLength(50);
        RuleFor(x => x.ApprovalType).NotEmpty().MaximumLength(64);
    }
}

public sealed class ScopeGrantValidator : AbstractValidator<ScopeGrantRequest>
{
    public ScopeGrantValidator()
    {
        RuleFor(x => x.UserId).NotNull();
        RuleFor(x => x.Scope).NotEmpty().MaximumLength(100).Must(s => s is not null && APICenter.Api.Auth.ScopeEntitlements.NeedsGrant(s)).WithMessage("scope must be {system}:read, {system}:write or {system}:sensitive");
    }
}

internal static class SystemsEndpoints
{
    public static string[] ScopesFor(string code) => [$"{code}:read", $"{code}:write", $"{code}:approve", $"{code}:sensitive"];

    /// <summary>
    /// The link must already be in the module's canonical form (the module declares its rule; default trimmed, upper case,
    /// no leading zeros on numbers). 0123/123 or ab-1/AB-1 must never become two links to one person.
    /// </summary>
    internal static bool LinkIdInvalid(ModuleDefinition? module, string? legacyUserId) =>
        (module is null ? LegacyIds.CanonicalText(legacyUserId) : module.CanonicalLegacyId(legacyUserId)) is not { } c || c != legacyUserId;

    /// <summary>An admin may not link themselves to a system or grant themselves approver rights: 422, and the attempt is audited.</summary>
    internal static bool IsSelf(Guid? caller, Guid target) => caller is { } c && c == target;

    private static async Task RefuseSelf(HttpContext ctx, AuditWriter audit, Guid target, string reason, CancellationToken ct)
    {
        if (!IsSelf(ctx.User.UserGuid(), target)) return;
        await audit.WriteAsync(new AuditRecord("create", "denied", ProblemMapping.Correlation(ctx), target, ctx.User.FindFirst("client_id")?.Value,
            Resource: (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText, RecordId: target.ToString(), Reason: reason,
            Ip: ctx.Connection.RemoteIpAddress?.ToString()), ct);
        throw ApiProblem.Invalid("userId", "admins cannot link or grant approver rights to themselves");
    }

    /// <summary>
    /// A changed legacy id is a new identity in that system: one admin must not be able to point live approver rights at another person.
    /// Every active right of the user for the system goes inactive with a pending grant_right AdminApproval (same two-admin flow as a new grant).
    /// </summary>
    internal static async Task<int> SuspendRights(IdentityDb db, Guid userId, int systemId, Guid adminId, CancellationToken ct)
    {
        var active = await db.ApproverRights.Where(r => r.UserId == userId && r.SystemId == systemId && r.IsActive).ToListAsync(ct);
        foreach (var r in active)
        {
            r.IsActive = false;
            if (!await db.AdminApprovals.AnyAsync(a => a.RightId == r.Id && a.Status == AdminApprovalRules.Pending, ct))
                db.AdminApprovals.Add(new AdminApproval { Kind = AdminApprovalRules.GrantRight, TargetUserId = userId, RightId = r.Id, RequestedBy = adminId });
        }
        await db.SaveChangesAsync(ct);
        return active.Count;
    }

    private static string V(byte[] rv) => WebEncoders.Base64UrlEncode(rv);
    private static SystemDto ToDto(AppSystem s) => new(s.Code, s.Name, s.IsActive, s.CreatedAt, V(s.RowVersion));

    public static void Map(RouteGroupBuilder admin)
    {
        var g = admin.MapGroup("/systems").WithTags("admin-systems");

        g.MapGet("/", async (HttpContext ctx, IdentityDb db, IConfiguration cfg, CancellationToken ct) =>
        {
            var page = PageQuery.Parse(ctx.Request.Query, RouteKit.MaxPageSize(cfg));
            var q = db.Systems.AsNoTracking().OrderBy(s => s.Code);
            return Results.Ok(new PagedResult<SystemDto>([.. (await q.Skip(page.Skip).Take(page.PageSize).ToListAsync(ct)).Select(ToDto)], page.Page, page.PageSize, await q.LongCountAsync(ct)));
        });

        g.MapGet("/{code}", async (string code, IdentityDb db, CancellationToken ct) =>
            Results.Ok(ToDto(await db.Systems.AsNoTracking().FirstOrDefaultAsync(s => s.Code == code, ct) ?? throw ApiProblem.NotFound())));

        g.MapPost("/", async (CreateSystemRequest body, HttpContext ctx, IdentityDb db, IEnumerable<ModuleDefinition> modules, IOpenIddictScopeManager scopes, CancellationToken ct) =>
        {
            var code = body.Code!;
            if (!modules.Any(m => m.Code == code)) throw ApiProblem.Invalid("code", "no compiled module has this code");
            if (await db.Systems.AnyAsync(s => s.Code == code, ct)) throw new ApiProblem(409, ProblemCodes.Duplicate);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var s = new AppSystem { Code = code, Name = body.Name!.Trim() };
            db.Systems.Add(s);
            await db.SaveChangesAsync(ct);
            foreach (var scope in ScopesFor(code))
                if (await scopes.FindByNameAsync(scope, ct) is null)
                    await scopes.CreateAsync(new OpenIddictScopeDescriptor { Name = scope, DisplayName = scope }, ct);
            await tx.CommitAsync(ct);
            ctx.Audit(code, ["code", "name"]);
            return Results.Created($"/api/v1/admin/systems/{code}", ToDto(s));
        }).WithValidation<CreateSystemRequest>();

        g.MapMethods("/{code}", ["PATCH"], async (string code, PatchSystemRequest body, HttpContext ctx, IdentityDb db, CancellationToken ct) =>
        {
            var s = await db.Systems.FirstOrDefaultAsync(x => x.Code == code, ct) ?? throw ApiProblem.NotFound();
            byte[] original;
            try { original = WebEncoders.Base64UrlDecode(body.Version!); } catch (FormatException) { throw ApiProblem.Invalid("version", "invalid"); }
            db.Entry(s).Property(x => x.RowVersion).OriginalValue = original; // a stale version fails in the UPDATE (409)
            var fields = new List<string>();
            if (body.Name is not null) { s.Name = body.Name.Trim(); fields.Add("name"); }
            if (body.IsActive is { } a) { s.IsActive = a; fields.Add("isActive"); }
            await db.SaveChangesAsync(ct);
            ctx.Audit(code, fields);
            return Results.Ok(ToDto(s));
        }).WithValidation<PatchSystemRequest>();

        // user to system links: DELETE deactivates (no hard delete, history kept)
        var links = admin.MapGroup("/users/{id:guid}/systems").WithTags("admin-links");

        links.MapPut("/{code}", async (Guid id, string code, LinkRequest body, HttpContext ctx, IdentityDb db, AuditWriter audit, IEnumerable<ModuleDefinition> modules, CancellationToken ct) =>
        {
            await RefuseSelf(ctx, audit, id, "self_link_refused", ct);
            if (!await db.Users.AnyAsync(u => u.Id == id, ct)) throw ApiProblem.NotFound();
            var sys = await db.Systems.FirstOrDefaultAsync(s => s.Code == code, ct) ?? throw ApiProblem.NotFound();
            if (LinkIdInvalid(modules.FirstOrDefault(m => m.Code == code), body.LegacyUserId))
                throw ApiProblem.Invalid("legacyUserId", "use the canonical id of this system (trimmed, upper case, no leading zeros on numbers; integer systems: digits only)");
            var link = await db.UserSystemLinks.FirstOrDefaultAsync(l => l.UserId == id && l.SystemId == sys.Id, ct);
            var created = link is null;
            var moved = link is not null && link.LegacyUserId != body.LegacyUserId; // the link now points at another legacy person
            if (link is null) db.UserSystemLinks.Add(link = new UserSystemLink { UserId = id, SystemId = sys.Id });
            link.LegacyUserId = body.LegacyUserId!;
            link.IsActive = true;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct); // UQ(SystemId, LegacyUserId): a legacy id linked to someone else gives 409
            var suspended = moved ? await SuspendRights(db, id, sys.Id, ctx.GetCaller().UserId!.Value, ct) : 0;
            await tx.CommitAsync(ct);
            ctx.Audit($"{id}/{code}", suspended > 0 ? ["legacyUserId", "isActive", "approverRights"] : ["legacyUserId", "isActive"],
                suspended > 0 ? $"legacy id changed: {suspended} approver right(s) suspended until a second admin approves" : null);
            var dto = new LinkDto(id, code, link.LegacyUserId, true, V(link.RowVersion));
            return created ? Results.Created($"/api/v1/admin/users/{id}/systems/{code}", dto) : Results.Ok(dto);
        }).WithValidation<LinkRequest>();

        links.MapDelete("/{code}", async (Guid id, string code, HttpContext ctx, IdentityDb db, CancellationToken ct) =>
        {
            var link = await db.UserSystemLinks.FirstOrDefaultAsync(l => l.UserId == id && l.System!.Code == code, ct) ?? throw ApiProblem.NotFound();
            link.IsActive = false;
            await db.SaveChangesAsync(ct);
            ctx.Audit($"{id}/{code}", ["isActive"]);
            return Results.NoContent();
        });

        var rights = admin.MapGroup("/approver-rights").WithTags("admin-rights");

        rights.MapGet("/", async (HttpContext ctx, IdentityDb db, IConfiguration cfg, CancellationToken ct) =>
        {
            var q = ctx.Request.Query;
            var page = PageQuery.Parse(q, RouteKit.MaxPageSize(cfg));
            var rq = db.ApproverRights.AsNoTracking().AsQueryable();
            if (Guid.TryParse(q["userId"].FirstOrDefault(), out var uid)) rq = rq.Where(r => r.UserId == uid);
            if (q["system"].FirstOrDefault() is { Length: > 0 } sc) rq = rq.Where(r => r.System!.Code == sc);
            var ordered = rq.OrderBy(r => r.Id);
            var rows = await ordered.Skip(page.Skip).Take(page.PageSize).Select(r => new RightDto(r.Id, r.UserId, r.System!.Code, r.ApprovalType, r.IsActive, r.GrantedBy, r.GrantedAt)).ToListAsync(ct);
            return Results.Ok(new PagedResult<RightDto>(rows, page.Page, page.PageSize, await ordered.LongCountAsync(ct)));
        });

        rights.MapPost("/", async (GrantRequest body, HttpContext ctx, IdentityDb db, IEnumerable<IApprovalSource> sources, AuditWriter audit, CancellationToken ct) =>
        {
            var adminId = ctx.GetCaller().UserId!.Value;
            await RefuseSelf(ctx, audit, body.UserId ?? Guid.Empty, "self_grant_refused", ct);
            if (!await db.Users.AnyAsync(u => u.Id == body.UserId, ct)) throw ApiProblem.Invalid("userId", "unknown user");
            var sys = await db.Systems.FirstOrDefaultAsync(s => s.Code == body.System, ct) ?? throw ApiProblem.Invalid("system", "unknown system");
            var src = sources.FirstOrDefault(s => s.SystemCode == sys.Code);
            if (body.ApprovalType != "*" && (src is null || !src.ApprovalTypes.Contains(body.ApprovalType!)))
                throw ApiProblem.Invalid("approvalType", "type is unknown to the approval adapter");
            var right = await db.ApproverRights.FirstOrDefaultAsync(r => r.UserId == body.UserId && r.SystemId == sys.Id && r.ApprovalType == body.ApprovalType, ct);
            if (right is { IsActive: true }) throw new ApiProblem(409, ProblemCodes.Duplicate);
            if (right is not null && await db.AdminApprovals.AnyAsync(a => a.RightId == right.Id && a.Status == AdminApprovalRules.Pending, ct)) throw new ApiProblem(409, ProblemCodes.Duplicate);
            if (right is null) db.ApproverRights.Add(right = new ApproverRight { UserId = body.UserId!.Value, SystemId = sys.Id, ApprovalType = body.ApprovalType! });
            right.IsActive = false; right.GrantedBy = adminId; right.GrantedAt = DateTime.UtcNow; // a re-grant reuses the same row; it only goes live when a second admin approves
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct);
            var pending = new AdminApproval { Kind = AdminApprovalRules.GrantRight, TargetUserId = right.UserId, RightId = right.Id, RequestedBy = adminId };
            db.AdminApprovals.Add(pending);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            ctx.Audit(right.Id.ToString(), ["approvalType", "pending"]);
            return Results.Accepted($"/api/v1/admin/pending-actions/{pending.Id}", new { approvalId = pending.Id, right = new RightDto(right.Id, right.UserId, sys.Code, right.ApprovalType, false, adminId, right.GrantedAt) });
        }).WithValidation<GrantRequest>();

        rights.MapDelete("/{id:int}", async (int id, HttpContext ctx, IdentityDb db, CancellationToken ct) =>
        {
            var right = await db.ApproverRights.FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw ApiProblem.NotFound();
            right.IsActive = false; // deactivate, no DELETE grant
            await db.SaveChangesAsync(ct);
            ctx.Audit(id.ToString(), ["isActive"]);
            return Results.NoContent();
        });

        MapScopeGrants(admin);
    }

    private static ScopeGrantDto ToDto(UserScopeGrant g) => new(g.Id, g.UserId, g.Scope, g.IsActive, g.RequestedBy, g.RequestedAt, g.ApprovedBy, g.ApprovedAt, g.RevokedAt);

    /// <summary>
    /// Decision D4: who holds `{system}:read` / `:write` / `:sensitive`. A grant waits for a second admin (grant_scope AdminApproval, the
    /// other admins are mailed); revoking is one admin and counts on the next request (CallerContextFilter) and the next refresh.
    /// </summary>
    private static void MapScopeGrants(RouteGroupBuilder admin)
    {
        var grants = admin.MapGroup("/scope-grants").WithTags("admin-scope-grants");

        grants.MapGet("/", async (HttpContext ctx, IdentityDb db, IConfiguration cfg, CancellationToken ct) =>
        {
            var q = ctx.Request.Query;
            var page = PageQuery.Parse(q, RouteKit.MaxPageSize(cfg));
            var gq = db.UserScopeGrants.AsNoTracking().AsQueryable();
            if (Guid.TryParse(q["userId"].FirstOrDefault(), out var uid)) gq = gq.Where(g => g.UserId == uid);
            var ordered = gq.OrderBy(g => g.Id);
            var rows = await ordered.Skip(page.Skip).Take(page.PageSize).ToListAsync(ct);
            return Results.Ok(new PagedResult<ScopeGrantDto>([.. rows.Select(ToDto)], page.Page, page.PageSize, await ordered.LongCountAsync(ct)));
        });

        grants.MapPost("/", async (ScopeGrantRequest body, HttpContext ctx, IdentityDb db, AuditWriter audit, IEncryptionService enc, CancellationToken ct) =>
        {
            var adminId = ctx.GetCaller().UserId!.Value;
            await RefuseSelf(ctx, audit, body.UserId ?? Guid.Empty, "self_scope_refused", ct);
            if (!await db.Users.AnyAsync(u => u.Id == body.UserId, ct)) throw ApiProblem.Invalid("userId", "unknown user");
            var (code, _) = APICenter.Api.Auth.ScopeEntitlements.Split(body.Scope!)!.Value;
            // exact code (the DB collation is case-insensitive, scope names are not)
            if (await db.Systems.Where(s => s.Code == code).Select(s => s.Code).FirstOrDefaultAsync(ct) != code) throw ApiProblem.Invalid("scope", "unknown system");
            var g = await db.UserScopeGrants.FirstOrDefaultAsync(x => x.UserId == body.UserId && x.Scope == body.Scope, ct);
            if (g is { IsActive: true }) throw new ApiProblem(409, ProblemCodes.Duplicate);
            if (g is not null && await db.AdminApprovals.AnyAsync(a => a.ScopeGrantId == g.Id && a.Status == AdminApprovalRules.Pending, ct)) throw new ApiProblem(409, ProblemCodes.Duplicate);
            if (g is null) db.UserScopeGrants.Add(g = new UserScopeGrant { UserId = body.UserId!.Value, Scope = body.Scope! });
            g.IsActive = false; g.RequestedBy = adminId; g.RequestedAt = DateTime.UtcNow; g.ApprovedBy = null; g.ApprovedAt = null; // live only after a second admin
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct);
            var pending = new AdminApproval { Kind = AdminApprovalRules.GrantScope, TargetUserId = g.UserId, ScopeGrantId = g.Id, RequestedBy = adminId };
            db.AdminApprovals.Add(pending);
            await db.SaveChangesAsync(ct);
            await ApprovalsAdminEndpoints.NotifyAdminsAsync(db, enc, pending, ct);
            await tx.CommitAsync(ct);
            ctx.Audit(g.Id.ToString(), ["scope", "pending"]);
            return Results.Accepted($"/api/v1/admin/pending-actions/{pending.Id}", new { approvalId = pending.Id, grant = ToDto(g) });
        }).WithValidation<ScopeGrantRequest>();

        grants.MapDelete("/{id:int}", async (int id, HttpContext ctx, IdentityDb db, CancellationToken ct) =>
        {
            var adminId = ctx.GetCaller().UserId!.Value;
            var g = await db.UserScopeGrants.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw ApiProblem.NotFound();
            var now = DateTime.UtcNow;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            g.IsActive = false; g.RevokedBy = adminId; g.RevokedAt = now;
            await db.SaveChangesAsync(ct);
            // a grant still waiting for its second admin must not go live after the revoke
            await db.AdminApprovals.Where(a => a.ScopeGrantId == id && a.Status == AdminApprovalRules.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AdminApprovalRules.Rejected).SetProperty(a => a.DecidedBy, adminId).SetProperty(a => a.DecidedAt, now), ct);
            await tx.CommitAsync(ct);
            ctx.Audit(id.ToString(), ["isActive"]);
            return Results.NoContent();
        });
    }
}
