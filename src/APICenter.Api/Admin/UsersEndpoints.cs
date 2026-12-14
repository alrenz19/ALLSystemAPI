using System.Net.Mail;
using APICenter.Api.Auth;
using APICenter.Identity;
using APICenter.Modules.Kit;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace APICenter.Api.Admin;

public sealed record CreateUserRequest(string? CompanyId, string? Email, string? FullName, string? Role);
public sealed record PatchUserRequest(string? Email, string? FullName, string? Role, bool? IsActive, string? Version);
public sealed record UserDto(Guid Id, string CompanyId, string Email, string FullName, string? Role, bool IsActive, bool LockedOut, string Version);

public sealed class CreateUserValidator : AbstractValidator<CreateUserRequest>
{
    public CreateUserValidator(IOptions<AuthOptions> auth)
    {
        RuleFor(x => x.CompanyId).Must(v => CompanyIdRule.IsValid(v?.Trim(), auth.Value.CompanyIdPattern)).WithMessage("companyId has an invalid format");
        RuleFor(x => x.Email).NotEmpty().Must(UsersEndpoints.IsEmail).WithMessage("email is invalid");
        RuleFor(x => x.FullName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Role).NotEmpty().Must(r => RoleNames.All.Contains(r)).WithMessage("role is unknown");
    }
}

public sealed class PatchUserValidator : AbstractValidator<PatchUserRequest>
{
    public PatchUserValidator()
    {
        RuleFor(x => x.Version).NotEmpty().MaximumLength(64);
        RuleFor(x => x.Email!).Must(UsersEndpoints.IsEmail).When(x => x.Email is not null).WithMessage("email is invalid");
        RuleFor(x => x.FullName!).NotEmpty().MaximumLength(200).When(x => x.FullName is not null);
        RuleFor(x => x.Role!).Must(r => RoleNames.All.Contains(r)).When(x => x.Role is not null).WithMessage("role is unknown");
    }
}

internal static class UsersEndpoints
{
    internal static bool IsEmail(string? e) =>
        e is { Length: > 3 and <= 254 } && MailAddress.TryCreate(e.Trim(), out var a) && a.Address == e.Trim() && a.Host.Contains('.', StringComparison.Ordinal);

    private static readonly Dictionary<string, System.Linq.Expressions.Expression<Func<User, object>>> Sorts = new()
    {
        ["companyId"] = u => u.UserName!, ["createdAt"] = u => u.CreatedAt,
    };

    public static void Map(RouteGroupBuilder admin)
    {
        var g = admin.MapGroup("/users").WithTags("admin-users");

        g.MapGet("/", async (HttpContext ctx, IdentityDb db, IEncryptionService enc, BlindIndex blind, IConfiguration cfg, CancellationToken ct) =>
        {
            var q = ctx.Request.Query;
            var page = PageQuery.Parse(q, RouteKit.MaxPageSize(cfg));
            var users = db.Users.AsNoTracking().AsQueryable();
            if (q["companyId"].FirstOrDefault() is { Length: > 0 } c) { var n = c.Trim().ToUpperInvariant(); users = users.Where(u => u.NormalizedUserName == n); }
            if (q["email"].FirstOrDefault() is { Length: > 0 } e) { var h = blind.Hash(e); users = users.Where(u => u.EmailHash == h); }
            if (q["isActive"].FirstOrDefault() is { Length: > 0 } a)
            {
                if (!bool.TryParse(a, out var act)) throw ApiProblem.Invalid("isActive", "must be true or false");
                users = users.Where(u => u.IsActive == act);
            }
            if (q["role"].FirstOrDefault() is { Length: > 0 } r)
                users = users.Where(u => db.UserRoles.Any(ur => ur.UserId == u.Id && db.Roles.Any(x => x.Id == ur.RoleId && x.Name == r)));
            var ordered = Sorting.Apply(users, q["sort"].FirstOrDefault(), Sorts, u => u.Id);
            var total = await ordered.LongCountAsync(ct);
            var rows = await ordered.Skip(page.Skip).Take(page.PageSize).ToListAsync(ct);
            var roles = await RoleMap(db, rows.Select(u => u.Id), ct);
            return Results.Ok(new PagedResult<UserDto>([.. rows.Select(u => ToDto(u, roles.GetValueOrDefault(u.Id), enc))], page.Page, page.PageSize, total));
        });

        g.MapGet("/{id:guid}", async (Guid id, IdentityDb db, IEncryptionService enc, CancellationToken ct) =>
        {
            var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw ApiProblem.NotFound();
            var roles = await RoleMap(db, [id], ct);
            return Results.Ok(ToDto(u, roles.GetValueOrDefault(id), enc));
        });

        g.MapPost("/", async (CreateUserRequest body, HttpContext ctx, IdentityDb db, UserManager<User> um, IEncryptionService enc, BlindIndex blind,
            PasswordResetService reset, CancellationToken ct) =>
        {
            var email = body.Email!.Trim();
            var newId = Guid.NewGuid(); // known before insert: the PII ciphertexts are bound to this row id
            var user = new User
            {
                Id = newId, UserName = body.CompanyId!.Trim(), EmailHash = blind.Hash(email),
                EmailEnc = enc.Encrypt(email, PiiContext.Of("Users", "EmailEnc", newId)),
                FullNameEnc = enc.Encrypt(body.FullName!.Trim(), PiiContext.Of("Users", "FullNameEnc", newId)),
                IsActive = !AdminApprovalRules.NeedsApproval(body.Role), // a new SystemAdmin stays inactive until a second admin approves
            };
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var res = await um.CreateAsync(user);
            if (!res.Succeeded)
                throw res.Errors.Any(x => x.Code.StartsWith("Duplicate", StringComparison.Ordinal)) ? new ApiProblem(409, ProblemCodes.Duplicate) : ApiProblem.Invalid("companyId", "invalid");
            await um.AddToRoleAsync(user, body.Role!);
            AdminApproval? pending = null;
            if (!user.IsActive)
            {
                db.AdminApprovals.Add(pending = new AdminApproval { Kind = AdminApprovalRules.CreateAdmin, TargetUserId = user.Id, RequestedBy = ctx.GetCaller().UserId!.Value });
                await db.SaveChangesAsync(ct);
            }
            else await reset.IssueAsync(user, "password-set", ctx.Connection.RemoteIpAddress?.ToString(), ct); // set-password email via the outbox
            await tx.CommitAsync(ct);
            ctx.Audit(user.Id.ToString(), ["companyId", "email", "fullName", "role"]);
            if (pending is not null) return Results.Accepted($"/api/v1/admin/pending-actions/{pending.Id}", new { approvalId = pending.Id, user = ToDto(user, body.Role, enc) });
            return Results.Created($"/api/v1/admin/users/{user.Id}", ToDto(user, body.Role, enc));
        }).WithValidation<CreateUserRequest>();

        g.MapMethods("/{id:guid}", ["PATCH"], async (Guid id, PatchUserRequest body, HttpContext ctx, IdentityDb db, UserManager<User> um, IEncryptionService enc, BlindIndex blind,
            PasswordResetService reset, IOptions<AuthOptions> auth, CancellationToken ct) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw ApiProblem.NotFound();
            if (user.ConcurrencyStamp != body.Version) throw ApiProblem.Stale();
            var self = ctx.User.UserGuid() == id;
            if (self && (body.IsActive == false || body.Role is not null)) throw ApiProblem.Invalid("isActive", "admins cannot disable or re-role themselves");

            // the second-admin rule must not be bypassable: no promotion to SystemAdmin here, no activating an unapproved admin
            var isAdmin = await db.UserRoles.AnyAsync(r => r.UserId == id && r.RoleId == IdentityDb.SystemAdminRoleId, ct);
            if (AdminApprovalRules.NeedsApproval(body.Role) && !isAdmin)
                throw ApiProblem.Invalid("role", "a SystemAdmin is created with a second admin's approval; it cannot be set here");
            if (body.IsActive == true && await db.AdminApprovals.AnyAsync(a => a.TargetUserId == id && a.Kind == AdminApprovalRules.CreateAdmin && a.Status != AdminApprovalRules.Approved, ct))
                throw ApiProblem.Invalid("isActive", "this admin has not been approved by a second admin");
            // removing an active admin (disable or demote) is never one admin's decision
            if (isAdmin && user.IsActive && body.Role is not null && body.Role != RoleNames.SystemAdmin)
                throw ApiProblem.Invalid("role", "an active SystemAdmin cannot be re-roled; disable it first (second-admin approval)");

            var newEmail = body.Email?.Trim();
            var emailChanges = newEmail is not null && !user.EmailHash.AsSpan().SequenceEqual(blind.Hash(newEmail));
            // email change of a privileged user = takeover path (the public reset goes to the new address): a second admin approves it
            var emailNeedsApproval = emailChanges && await IsPrivilegedAsync(db, id, isAdmin, ct);
            var disableNeedsApproval = isAdmin && user.IsActive && body.IsActive == false;
            var cutoff = ApprovalsAdminEndpoints.Cutoff(auth.Value);
            if (emailNeedsApproval)
            {
                var h = blind.Hash(newEmail!);
                if (await db.Users.AnyAsync(u => u.EmailHash == h && u.Id != id, ct)) throw new ApiProblem(409, ProblemCodes.Duplicate);
                if (await PendingAsync(db, id, AdminApprovalRules.ChangeEmail, cutoff, ct)) throw new ApiProblem(409, ProblemCodes.Duplicate);
            }
            if (disableNeedsApproval)
            {
                if (!AdminApprovalRules.MayDisableAdmin(await OtherActiveAdmins(db, id).CountAsync(ct))) throw ApiProblem.Invalid("isActive", "the last active admin cannot be disabled");
                if (await PendingAsync(db, id, AdminApprovalRules.DisableAdmin, cutoff, ct)) throw new ApiProblem(409, ProblemCodes.Duplicate);
            }

            var fields = new List<string>();
            var rotateStamp = false;
            string? oldEmail = null;
            if (emailChanges && !emailNeedsApproval)
            {
                oldEmail = enc.Decrypt(user.EmailEnc, PiiContext.Of("Users", "EmailEnc", user.Id));
                rotateStamp = true; // an email change is an account-takeover step: old tokens stop working
            }
            if (newEmail is not null && !emailNeedsApproval) { user.EmailEnc = enc.Encrypt(newEmail, PiiContext.Of("Users", "EmailEnc", user.Id)); user.EmailHash = blind.Hash(newEmail); fields.Add("email"); }
            if (body.FullName is not null) { user.FullNameEnc = enc.Encrypt(body.FullName.Trim(), PiiContext.Of("Users", "FullNameEnc", user.Id)); fields.Add("fullName"); }
            if (body.IsActive is { } active && active != user.IsActive && !disableNeedsApproval) { user.IsActive = active; fields.Add("isActive"); rotateStamp = true; }
            var oldRole = (await RoleMap(db, [id], ct)).GetValueOrDefault(id);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (body.Role is not null && body.Role != oldRole)
            {
                if (oldRole is not null) await um.RemoveFromRoleAsync(user, oldRole);
                await um.AddToRoleAsync(user, body.Role);
                fields.Add("role"); rotateStamp = true;
            }
            if (rotateStamp) user.SecurityStamp = Guid.NewGuid().ToString("N"); // old tokens stop working now
            user.UpdatedAt = DateTime.UtcNow;
            var res = await um.UpdateAsync(user);
            if (!res.Succeeded) throw res.Errors.Any(x => x.Code == "ConcurrencyFailure") ? ApiProblem.Stale() : ApiProblem.Invalid("body", "invalid");
            if (oldEmail is not null)
            {
                await reset.VoidOpenTokensAsync(user.Id, ct);                 // a reset link mailed to the old address must not work
                await reset.NotifyEmailChangedAsync(user.Id, oldEmail, ct);   // the old address is told (outbox)
            }
            var pending = new List<AdminApproval>();
            var requester = ctx.GetCaller().UserId!.Value;
            if (emailNeedsApproval)
            {
                var a = new AdminApproval { Kind = AdminApprovalRules.ChangeEmail, TargetUserId = id, RequestedBy = requester };
                a.PayloadEnc = enc.Encrypt(newEmail!, PiiContext.Of("AdminApprovals", "PayloadEnc", a.Id)); // the id is client-generated: bound before the insert
                pending.Add(a);
            }
            if (disableNeedsApproval) pending.Add(new AdminApproval { Kind = AdminApprovalRules.DisableAdmin, TargetUserId = id, RequestedBy = requester });
            if (pending.Count > 0)
            {
                db.AdminApprovals.AddRange(pending);
                await db.SaveChangesAsync(ct);
                foreach (var a in pending) await ApprovalsAdminEndpoints.NotifyAdminsAsync(db, enc, a, ct); // payload: kind and id only
                fields.Add("pending");
            }
            await tx.CommitAsync(ct);
            ctx.Audit(id.ToString(), fields);
            var dto = ToDto(user, body.Role ?? oldRole, enc);
            if (pending.Count > 0) return Results.Accepted($"/api/v1/admin/pending-actions/{pending[0].Id}", new { approvalIds = pending.Select(a => a.Id).ToArray(), user = dto });
            return Results.Ok(dto);
        }).WithValidation<PatchUserRequest>();
    }

    /// <summary>SystemAdmin role, an active scope grant, any approver right, or a pending two-admin request about the user.</summary>
    private static async Task<bool> IsPrivilegedAsync(IdentityDb db, Guid id, bool isAdmin, CancellationToken ct) =>
        isAdmin
        || await db.UserScopeGrants.AnyAsync(g => g.UserId == id && g.IsActive, ct)
        || await db.ApproverRights.AnyAsync(r => r.UserId == id, ct)
        || await db.AdminApprovals.AnyAsync(a => a.TargetUserId == id && a.Status == AdminApprovalRules.Pending, ct);

    private static Task<bool> PendingAsync(IdentityDb db, Guid id, string kind, DateTime cutoff, CancellationToken ct) =>
        db.AdminApprovals.AnyAsync(a => a.TargetUserId == id && a.Kind == kind && a.Status == AdminApprovalRules.Pending && a.RequestedAt > cutoff, ct);

    private static IQueryable<Guid> OtherActiveAdmins(IdentityDb db, Guid id) =>
        from u in db.Users join ur in db.UserRoles on u.Id equals ur.UserId
        where ur.RoleId == IdentityDb.SystemAdminRoleId && u.IsActive && u.Id != id select u.Id;

    /// <summary>change_email approved: apply, rotate the security stamp, void reset tokens, tell the old address. The caller owns the transaction.</summary>
    internal static async Task ApplyEmailAsync(IdentityDb db, IEncryptionService enc, BlindIndex blind, PasswordResetService reset, Guid userId, string newEmail, CancellationToken ct)
    {
        var user = await db.Users.FirstAsync(u => u.Id == userId, ct);
        var hash = blind.Hash(newEmail);
        if (await db.Users.AnyAsync(u => u.EmailHash == hash && u.Id != userId, ct)) throw new ApiProblem(409, ProblemCodes.Duplicate);
        var oldEmail = enc.Decrypt(user.EmailEnc, PiiContext.Of("Users", "EmailEnc", user.Id));
        user.EmailEnc = enc.Encrypt(newEmail, PiiContext.Of("Users", "EmailEnc", user.Id));
        user.EmailHash = hash;
        user.SecurityStamp = Guid.NewGuid().ToString("N"); // old tokens stop working now
        user.ConcurrencyStamp = Guid.NewGuid().ToString("N");
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await reset.VoidOpenTokensAsync(userId, ct);                 // a reset link mailed to the old address must not work
        await reset.NotifyEmailChangedAsync(userId, oldEmail, ct);   // the old address is told (outbox)
    }

    /// <summary>
    /// disable_admin approved. The active admins are locked (UPDLOCK) so two approvals at once cannot together disable the last one.
    /// The caller owns the transaction.
    /// </summary>
    internal static async Task DisableAdminAsync(IdentityDb db, Guid userId, CancellationToken ct)
    {
        var role = IdentityDb.SystemAdminRoleId;
        var active = await db.Database.SqlQuery<Guid>($"""
            SELECT u.Id AS [Value] FROM Users u WITH (UPDLOCK, ROWLOCK)
            WHERE u.IsActive = 1 AND EXISTS (SELECT 1 FROM UserRoles r WHERE r.UserId = u.Id AND r.RoleId = {role})
            ORDER BY u.Id
            """).ToListAsync(ct);
        if (!AdminApprovalRules.MayDisableAdmin(active.Count(x => x != userId))) throw ApiProblem.Invalid("isActive", "the last active admin cannot be disabled");
        var user = await db.Users.FirstAsync(u => u.Id == userId, ct);
        user.IsActive = false;
        user.SecurityStamp = Guid.NewGuid().ToString("N"); // old tokens stop working now
        user.ConcurrencyStamp = Guid.NewGuid().ToString("N");
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private static async Task<Dictionary<Guid, string>> RoleMap(IdentityDb db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.ToList();
        return await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id where list.Contains(ur.UserId) select new { ur.UserId, r.Name })
            .ToDictionaryAsync(x => x.UserId, x => x.Name!, ct);
    }

    private static UserDto ToDto(User u, string? role, IEncryptionService enc) =>
        new(u.Id, u.UserName!, enc.Decrypt(u.EmailEnc, PiiContext.Of("Users", "EmailEnc", u.Id)), enc.Decrypt(u.FullNameEnc, PiiContext.Of("Users", "FullNameEnc", u.Id)), role, u.IsActive,
            u.LockoutEnd is { } e && e > DateTimeOffset.UtcNow, u.ConcurrencyStamp!);
}
