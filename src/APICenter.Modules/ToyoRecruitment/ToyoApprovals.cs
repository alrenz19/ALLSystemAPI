using APICenter.Modules.Kit;
using Microsoft.EntityFrameworkCore;

namespace APICenter.Modules.ToyoRecruitment;

/// <summary>
/// Flows 4-7 (W1.4). The caller's id is users.company_id (D1). Token flows match approver_employee_id by employee id only (no e-mail:
/// W1.9 Q2). Disposition and job offers hold hr_staff.id, so company_id goes users.id -> hr_staff.user_id -> hr_staff.id; never users.id.
/// Strings are compared in C# (collations differ across these tables); ids are joined as integers. Token and signature columns are not mapped.
/// users.company_id has no index: it is read once per inbox call (the source is scoped per request). Every flow read is bounded by FlowCap.
/// </summary>
internal sealed class ToyoApprovalSource(ToyoDb db) : FlowApprovalSource
{
    public override string SystemCode => ToyoRecruitmentModule.Code;
    public override IReadOnlyList<string> ApprovalTypes { get; } = ["personnel_request", "employee_transfer", "final_disposition", "job_offer"];

    protected override IEnumerable<(string, string[], Func<string, CancellationToken, Task<List<ApprovalItem>>>)> Flows =>
    [
        ("pr:", ["personnel_request"], PersonnelAsync),
        ("et:", ["employee_transfer"], TransfersAsync),
        ("fd:", ["final_disposition"], DispositionsAsync),
        ("jo:", ["job_offer"], JobOffersAsync),
    ];

    protected override DbContext Db => db;

    private (string Me, Task<List<long>> Ids)? _users;

    /// <summary>users.id of the caller, looked up once per request. Two rows for one company_id is a data error: the caller gets a mapping error, never a guess.</summary>
    private Task<List<long>> UserIdsAsync(string me, CancellationToken ct)
    {
        if (_users is not { } u || u.Me != me) _users = u = (me, LoadUserIdsAsync(me, ct));
        return u.Ids;
    }

    private async Task<List<long>> LoadUserIdsAsync(string me, CancellationToken ct)
    {
        if (!LegacyIds.TryInt(me, out var n)) return [];
        var ids = await db.Set<Users>().AsNoTracking().Where(u => u.CompanyId == n).Select(u => u.Id).Take(2).ToListAsync(ct); // removed rows are filtered globally
        return ids.Count > 1 ? throw new ApiProblem(409, ProblemCodes.MappingError) : ids;
    }

    /// <summary>hr_staff.id of the caller (the key the disposition and job-offer columns hold).</summary>
    private async Task<HashSet<long>> StaffIdsAsync(string me, CancellationToken ct)
    {
        var users = await UserIdsAsync(me, ct);
        return users.Count == 0 ? [] : [.. await db.Set<HrStaff>().AsNoTracking().Where(s => users.Contains(s.UserId)).Select(s => s.Id).ToListAsync(ct)];
    }

    internal sealed record Token(long ParentId, byte Step, string? ApproverEmployeeId);
    internal sealed record Parent(long Id, string? Status, byte? CurrentApprovalStep);

    /// <summary>Flows 4 and 5: token pending, request pending_approval, token step = current step (expiry is filtered by the caller of this).</summary>
    internal static List<long> TokensMyTurn(IEnumerable<Token> tokens, IReadOnlyCollection<Parent> parents, string me) =>
    [.. tokens.Where(t => LegacyIds.Same(t.ApproverEmployeeId, me))
        .Where(t => parents.Any(p => p.Id == t.ParentId && p.Status == "pending_approval" && p.CurrentApprovalStep == t.Step))
        .Select(t => t.ParentId).Distinct()];

    private async Task<List<ApprovalItem>> PersonnelAsync(string me, CancellationToken ct)
    {
        await UserIdsAsync(me, ct); // duplicate company_id: mapping error even when tokens exist
        var now = DateTime.UtcNow;
        var mine = LegacyIds.Variants(me);
        var toks = (await db.Set<PersonnelApprovalTokens>().AsNoTracking().Where(t => t.Status == "pending" && (t.ExpiresAt == null || t.ExpiresAt > now) && mine.Contains(t.ApproverEmployeeId!))
            .OrderByDescending(t => t.Id).Take(FlowCap)
            .Select(t => new Token(t.PersonnelRequestId, t.Step, t.ApproverEmployeeId)).ToListAsync(ct)).Where(t => LegacyIds.Same(t.ApproverEmployeeId, me)).ToList();
        var ids = toks.Select(t => t.ParentId).Distinct().ToList();
        if (ids.Count == 0) return [];
        var rows = await db.Set<PersonnelRequests>().AsNoTracking().Where(r => ids.Contains(r.Id) && r.Status == "pending_approval") // is_test filtered globally
            .Select(r => new { r.Id, r.Status, r.CurrentApprovalStep, r.RequisitionControlNo, r.RequesterEmployeeId, r.SubmittedAt, r.CreatedAt, r.UpdatedAt, r.Revision }).ToListAsync(ct);
        var turn = TokensMyTurn(toks, [.. rows.Select(r => new Parent(r.Id, r.Status, r.CurrentApprovalStep))], me);
        return [.. rows.Where(r => turn.Contains(r.Id)).Take(FlowCap).Select(r => new ApprovalItem(SystemCode, $"pr:{r.Id}", "personnel_request",
            $"Manpower request {r.RequisitionControlNo ?? r.Id.ToString()}", r.RequesterEmployeeId ?? "", null, When(r.SubmittedAt ?? r.CreatedAt), ApprovalStatus.Pending, null,
            RowVersion.Compute(r.Id, r.Status, r.CurrentApprovalStep, r.Revision, r.UpdatedAt), ""))];
    }

    private async Task<List<ApprovalItem>> TransfersAsync(string me, CancellationToken ct)
    {
        await UserIdsAsync(me, ct);
        var now = DateTime.UtcNow;
        var mine = LegacyIds.Variants(me);
        var toks = (await db.Set<EmployeeTransferApprovalTokens>().AsNoTracking().Where(t => t.Status == "pending" && (t.ExpiresAt == null || t.ExpiresAt > now) && mine.Contains(t.ApproverEmployeeId!))
            .OrderByDescending(t => t.Id).Take(FlowCap)
            .Select(t => new Token(t.EmployeeTransferId, t.Step, t.ApproverEmployeeId)).ToListAsync(ct)).Where(t => LegacyIds.Same(t.ApproverEmployeeId, me)).ToList();
        var ids = toks.Select(t => t.ParentId).Distinct().ToList();
        if (ids.Count == 0) return [];
        // pending_hr_check (chain paused at the HR gate) is not "pending_approval": nobody has it in their inbox
        var rows = await db.Set<EmployeeTransfers>().AsNoTracking().Where(r => ids.Contains(r.Id) && r.Status == "pending_approval")
            .Select(r => new { r.Id, r.Status, r.CurrentApprovalStep, r.TransferControlNo, r.RequesterEmployeeId, r.SubmittedAt, r.CreatedAt, r.UpdatedAt, r.Revision }).ToListAsync(ct);
        var turn = TokensMyTurn(toks, [.. rows.Select(r => new Parent(r.Id, r.Status, r.CurrentApprovalStep))], me);
        return [.. rows.Where(r => turn.Contains(r.Id)).Take(FlowCap).Select(r => new ApprovalItem(SystemCode, $"et:{r.Id}", "employee_transfer",
            $"Employee transfer {r.TransferControlNo ?? r.Id.ToString()}", r.RequesterEmployeeId ?? "", null, When(r.SubmittedAt ?? r.CreatedAt), ApprovalStatus.Pending, null,
            RowVersion.Compute(r.Id, r.Status, r.CurrentApprovalStep, r.Revision, r.UpdatedAt), ""))];
    }

    internal sealed record Approver(long Id, long DispositionId, long UserId, int RoleOrder);

    /// <summary>Flow 6: my row is pending and no row with a lower role_order is still pending. `pending` holds every pending, non-removed approver row.</summary>
    internal static List<Approver> DispositionMyTurn(IReadOnlyCollection<Approver> pending, IReadOnlySet<long> staffIds) =>
        [.. pending.Where(a => staffIds.Contains(a.UserId) && !pending.Any(o => o.DispositionId == a.DispositionId && o.RoleOrder < a.RoleOrder))];

    private async Task<List<ApprovalItem>> DispositionsAsync(string me, CancellationToken ct)
    {
        var staff = await StaffIdsAsync(me, ct);
        if (staff.Count == 0) return [];
        // my pending approver rows first (user_id index), then every pending row of those dispositions (the lower role_order check)
        var staffIds = staff.Where(s => s <= int.MaxValue).Select(s => (int)s).ToList();
        var dispIds = await db.Set<DispositionApprovers>().AsNoTracking().Where(a => a.Status == "pending" && staffIds.Contains(a.UserId))
            .OrderByDescending(a => a.Id).Take(FlowCap).Select(a => a.DispositionId).ToListAsync(ct);
        if (dispIds.Count == 0) return [];
        var pending = await db.Set<DispositionApprovers>().AsNoTracking().Where(a => a.Status == "pending" && dispIds.Contains(a.DispositionId))
            .Select(a => new Approver(a.Id, a.DispositionId, a.UserId, a.RoleOrder)).ToListAsync(ct);
        var mine = DispositionMyTurn(pending, staff).Take(FlowCap).ToList();
        var ids = mine.Select(a => (int)a.DispositionId).Distinct().ToList();
        if (ids.Count == 0) return [];
        var parents = await db.Set<FinalDispositions>().AsNoTracking().Where(p => ids.Contains(p.Id)) // removed parents are filtered globally
            .Select(p => new { p.Id, p.Status, p.CurrentApprovalOrder, p.CreatedAt, p.UpdatedAt }).ToDictionaryAsync(p => (long)p.Id, ct);
        return [.. mine.Where(a => parents.ContainsKey(a.DispositionId)).Select(a =>
        {
            var p = parents[a.DispositionId];
            // Amount stays null: salary is sensitive. No requester column exists on the table, so the self-approval check cannot be made here.
            return new ApprovalItem(SystemCode, $"fd:{a.Id}", "final_disposition", $"Final disposition {p.Id}", "", null, When(p.CreatedAt), ApprovalStatus.Pending, null,
                RowVersion.Compute(a.Id, p.Status, p.CurrentApprovalOrder, p.UpdatedAt), "");
        })];
    }

    internal sealed record Offer(long Id, string Status, long? ManagementId, long? FmId, long? ApprovedByUserId, long? ReviewById, DateTime? ReviewedAt);

    /// <summary>Flow 7 (ExecutiveApprovalController.php:49-53,1064-1085): approver of the current step, unless a reviewer must go first; plus the reviewer's own view.</summary>
    internal static bool OfferMyTurn(Offer o, IReadOnlySet<long> staff)
    {
        var reviewPending = o.ReviewById is not null && o.ReviewedAt is null;
        if (o.Status == "pending_ceo" && o.ReviewById is { } r && staff.Contains(r) && o.ReviewedAt is null) return true; // reviewer view
        if (reviewPending) return false;
        return o.Status switch
        {
            "pending_management" => o.ManagementId is { } m && staff.Contains(m),
            "pending_fm" => o.FmId is { } f && staff.Contains(f),
            "pending_ceo" => o.ApprovedByUserId is { } a && staff.Contains(a),
            _ => false,
        };
    }

    private async Task<List<ApprovalItem>> JobOffersAsync(string me, CancellationToken ct)
    {
        var staff = await StaffIdsAsync(me, ct);
        if (staff.Count == 0) return [];
        var ids = staff.Select(s => (long?)s).ToList();
        var rows = await db.Set<JobOffers>().AsNoTracking().Where(o => (o.Status == "pending_management" || o.Status == "pending_fm" || o.Status == "pending_ceo") // removed filtered globally
                && (ids.Contains(o.ManagementId) || ids.Contains(o.FmId) || ids.Contains(o.ApprovedByUserId) || ids.Contains(o.ReviewById)))
            .OrderByDescending(o => o.Id).Take(FlowCap)
            .Select(o => new { o.Id, o.Status, o.ManagementId, o.FmId, o.ApprovedByUserId, o.ReviewById, o.ReviewedAt, o.HrId, o.CreatedAt, o.UpdatedAt }).ToListAsync(ct);
        // MUST FIX BEFORE WRITES (wave1-step10 Low): RequesterLegacyId is hr_staff.id, not a company_id, so ApprovalRules.Check
        // cannot block self-approval on job offers. Map hr_staff.id -> users.company_id before ApprovalWrites is enabled for toyo.
        return [.. rows.Where(o => OfferMyTurn(new Offer(o.Id, o.Status, o.ManagementId, o.FmId, o.ApprovedByUserId, o.ReviewById, o.ReviewedAt), staff)).Take(FlowCap)
            .Select(o => new ApprovalItem(SystemCode, $"jo:{o.Id}", "job_offer", $"Job offer {o.Id}", o.HrId.ToString(), null, When(o.CreatedAt), ApprovalStatus.Pending, null,
                RowVersion.Compute(o.Id, o.Status, o.UpdatedAt), ""))];
    }
}
