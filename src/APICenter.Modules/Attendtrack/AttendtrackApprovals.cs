using APICenter.Modules.Kit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace APICenter.Modules.Attendtrack;

/// <summary>
/// Pending predicates from BUSINESS_FLOW W1.4 (flows 1 and 2). The caller's id is the employee id (D1); matching is by employee id only
/// (no e-mail, no printed name: W1.9 Q2). Read-only: no token, signature or decision column is ever selected.
/// </summary>
internal sealed class AttendtrackApprovalSource(AttendtrackDb db, ILogger<AttendtrackApprovalSource>? log = null) : FlowApprovalSource
{
    /// <summary>Safety cap on the candidate read (pending forms naming the caller anywhere in the chain). Hitting it is logged: it means data to clean up.</summary>
    public const int CandidateCap = 2000;

    public const string PendingChecked = "pending_checked", PendingApproved = "pending_approved";
    // OPEN item default (W1.9 Q5): every pending batch is shown to the roles that may decide it (User.php:326-335)
    internal static readonly string[] BatchRoles = ["hr_admin", "hr_admin_head", "hr_admin_staff", "top_management"];

    public override string SystemCode => AttendtrackModule.Code;
    public override IReadOnlyList<string> ApprovalTypes { get; } = ["shift_change", "overtime", "schedule_batch"];

    protected override IEnumerable<(string, string[], Func<string, CancellationToken, Task<List<ApprovalItem>>>)> Flows =>
    [
        ("form:", ["shift_change", "overtime"], RequestFormsAsync),
        ("batch:", ["schedule_batch"], BatchesAsync),
    ];

    protected override DbContext Db => db;

    internal sealed record FormRow(long Id, string FormType, string Status, string Reference, string? RequestNumber, long? FiledBy, DateTime? SubmittedAt,
        DateTime? CreatedAt, DateTime? UpdatedAt, long RevisionCount, string? CheckedByEmployeeId, string? CheckedByDecision, bool CheckedBySkipped, string? ApprovedByEmployeeId);

    internal sealed record CheckerRow(long RequestFormId, int Position, string? EmployeeId, string? Decision);

    /// <summary>Flow 1 predicate (RequestForm.php:1143-1175). Pure: tested without a database.</summary>
    internal static bool IsMyTurn(FormRow f, IReadOnlyList<CheckerRow> checkers, string me)
    {
        if (f.Status == PendingApproved) return LegacyIds.Same(f.ApprovedByEmployeeId, me);                                  // C
        if (f.Status != PendingChecked) return false;
        var decided = f.CheckedByDecision;
        if (string.IsNullOrWhiteSpace(decided)) return !f.CheckedBySkipped && LegacyIds.Same(f.CheckedByEmployeeId, me);       // A
        if (!decided.Equals("approved", StringComparison.OrdinalIgnoreCase)) return false;
        var next = checkers.OrderBy(c => c.Position).FirstOrDefault(c => string.IsNullOrWhiteSpace(c.Decision));               // B: first undecided checker
        return next is not null && LegacyIds.Same(next.EmployeeId, me);
    }

    /// <summary>
    /// Pending forms that name the caller anywhere in their chain: checker, approver or an extra checker. The id variants go to SQL as IN,
    /// newest first, capped at <see cref="CandidateCap"/> rows in SQL (a warning is logged when the cap is hit); IsMyTurn then decides whose turn it is.
    /// </summary>
    internal static IQueryable<FormRow> CandidateForms(DbContext db, string me)
    {
        var ids = LegacyIds.Variants(me);
        return db.Set<RequestForms>().AsNoTracking()
            .Where(f => (f.Status == PendingChecked || f.Status == PendingApproved)
                && (ids.Contains(f.CheckedByEmployeeId!) || ids.Contains(f.ApprovedByEmployeeId!)
                    || db.Set<RequestFormCheckers>().Any(c => c.RequestFormId == f.Id && ids.Contains(c.EmployeeId!))))
            .OrderByDescending(f => f.Id)
            .Take(CandidateCap)
            .Select(f => new FormRow(f.Id, f.FormType, f.Status, f.Reference, f.RequestNumber, f.FiledBy, f.SubmittedAt, f.CreatedAt, f.UpdatedAt, f.RevisionCount,
                f.CheckedByEmployeeId, f.CheckedByDecision, f.CheckedBySkipped, f.ApprovedByEmployeeId));
    }

    private async Task<List<ApprovalItem>> RequestFormsAsync(string me, CancellationToken ct)
    {
        var forms = await CandidateForms(db, me).ToListAsync(ct);
        if (forms.Count >= CandidateCap)
            log?.LogWarning("attendtrack inbox candidate cap {Cap} reached: older pending forms are not shown. Clean up stale pending forms.", CandidateCap); // no ids, no names
        var needCheckers = forms.Where(f => f.Status == PendingChecked && string.Equals(f.CheckedByDecision, "approved", StringComparison.OrdinalIgnoreCase)).Select(f => f.Id).ToList();
        var checkers = needCheckers.Count == 0 ? [] : await db.Set<RequestFormCheckers>().AsNoTracking().Where(c => needCheckers.Contains(c.RequestFormId))
            .Select(c => new CheckerRow(c.RequestFormId, c.Position, c.EmployeeId, c.Decision)).ToListAsync(ct);
        var mine = forms.Where(f => IsMyTurn(f, [.. checkers.Where(c => c.RequestFormId == f.Id)], me)).Take(FlowCap).ToList();

        var filers = mine.Where(f => f.FiledBy is not null).Select(f => f.FiledBy!.Value).Distinct().ToList();
        var filerIds = filers.Count == 0 ? [] : await db.Set<Users>().AsNoTracking().Where(u => filers.Contains(u.Id)).Select(u => new { u.Id, u.EmployeeId }).ToDictionaryAsync(u => u.Id, u => u.EmployeeId, ct);
        return [.. mine.Select(f => new ApprovalItem(SystemCode, $"form:{f.Id}", f.FormType, $"{f.FormType} request {f.RequestNumber ?? f.Reference}",
            f.FiledBy is { } id && filerIds.TryGetValue(id, out var emp) ? emp ?? "" : "", null, When(f.SubmittedAt ?? f.CreatedAt), ApprovalStatus.Pending, null,
            RowVersion.Compute(f.Id, f.Status, f.UpdatedAt, f.RevisionCount), ""))];
    }

    private async Task<List<ApprovalItem>> BatchesAsync(string me, CancellationToken ct)
    {
        var ids = LegacyIds.Variants(me); // same normalised compare as the forms: 0123 and 123 are one person
        var rows = (await db.Set<Users>().AsNoTracking().Where(u => ids.Contains(u.EmployeeId!) && u.IsActive).Select(u => new { u.Id, u.EmployeeId, u.Role }).Take(20).ToListAsync(ct))
            .Where(u => LegacyIds.Same(u.EmployeeId, me)).ToList();
        // "123" and "0123" on two active rows: which role is the caller's is a guess, so it is a mapping error (same as toyo)
        if (rows.Select(u => u.Id).Distinct().Count() > 1) throw new ApiProblem(409, ProblemCodes.MappingError);
        var role = rows.FirstOrDefault()?.Role;
        if (role is null || !BatchRoles.Contains(role.Trim(), StringComparer.OrdinalIgnoreCase)) return [];
        var batches = await db.Set<ScheduleChangeBatches>().AsNoTracking().Where(b => b.Status == "pending").OrderByDescending(b => b.Id).Take(FlowCap)
            .Select(b => new { b.Id, b.BatchReference, b.FiledBy, b.CreatedAt, b.UpdatedAt, b.Status, b.ProcessedRecords }).ToListAsync(ct);
        var filers = batches.Select(b => b.FiledBy).Distinct().ToList();
        var filerIds = filers.Count == 0 ? [] : await db.Set<Users>().AsNoTracking().Where(u => filers.Contains(u.Id)).Select(u => new { u.Id, u.EmployeeId }).ToDictionaryAsync(u => u.Id, u => u.EmployeeId, ct);
        return [.. batches.Select(b => new ApprovalItem(SystemCode, $"batch:{b.Id}", "schedule_batch", $"Schedule change {b.BatchReference}",
            filerIds.GetValueOrDefault(b.FiledBy) ?? "", null, When(b.CreatedAt), ApprovalStatus.Pending, null, RowVersion.Compute(b.Id, b.Status, b.UpdatedAt, b.ProcessedRecords), ""))];
    }
}
