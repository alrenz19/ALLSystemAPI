using APICenter.Modules.Kit;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace APICenter.Modules.HrLabor;

/// <summary>
/// Flow 3 (W1.4): hr-labor `approvals` is one row per case. It is pending for the person in `approvals.username` (an int employee id)
/// while status = 'pending' and level is not 'done' ('done' + 'pending' = awaiting the final PDF). The title is case type + number only,
/// and only for callers holding hr-labor:sensitive; everyone else sees "Disciplinary case". Never a name, an offense or a message.
/// disciplinary_report_approvals and violation_cases never appear here (orphans, W1.4).
/// </summary>
internal sealed class HrLaborApprovalSource(HrLaborDb db, IHttpContextAccessor http) : FlowApprovalSource
{
    public const string Type = "disciplinary_case", GenericTitle = "Disciplinary case";

    /// <summary>Case type and number are disciplinary data: shown only with {system}:sensitive. No caller context = no scope.</summary>
    internal static string Title(string? caseType, string? caseNumber, bool sensitive) =>
        sensitive && $"{caseType} {caseNumber}".Trim() is { Length: > 0 } t ? t : GenericTitle;

    internal bool Sensitive => http.HttpContext?.FindCaller()?.Scopes.Contains($"{HrLaborModule.Code}:sensitive") == true;

    public override string SystemCode => HrLaborModule.Code;
    public override IReadOnlyList<string> ApprovalTypes { get; } = [Type];

    protected override IEnumerable<(string, string[], Func<string, CancellationToken, Task<List<ApprovalItem>>>)> Flows => [("case:", [Type], CasesAsync)];

    protected override DbContext Db => db;

    protected override bool CanMatch(string legacyUserId) => LegacyIds.TryInt(legacyUserId, out _);

    /// <summary>The pending predicate (flow 3). Kept as an expression so a test can run it in memory and read its SQL.</summary>
    internal static System.Linq.Expressions.Expression<Func<Approvals, bool>> MyTurn(int username) =>
        a => a.Username == username && a.Status == "pending" && a.Level != "done";

    private async Task<List<ApprovalItem>> CasesAsync(string me, CancellationToken ct)
    {
        if (!LegacyIds.TryInt(me, out var n)) return []; // int column: the id must be canonical decimal text, never compared as text
        var rows = await db.Set<Approvals>().AsNoTracking().Where(MyTurn(n))
            .OrderByDescending(a => a.Id).Take(FlowCap)
            .Select(a => new { a.Id, a.CaseType, a.CaseNumber, a.PreparedByUsername, a.CreatedAt, a.UpdatedAt, a.Level, a.LevelIndicator, a.Status, a.Username }).ToListAsync(ct);
        var sensitive = Sensitive;
        return [.. rows.Select(a => new ApprovalItem(SystemCode, $"case:{a.Id}", Type, Title(a.CaseType, a.CaseNumber, sensitive), a.PreparedByUsername?.ToString() ?? "", null,
            When(a.CreatedAt), ApprovalStatus.Pending, null, RowVersion.Compute(a.Level, a.LevelIndicator, a.Status, a.Username, a.UpdatedAt), ""))];
    }
}
