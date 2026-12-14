namespace APICenter.Modules.Kit;

public static class ApprovalStatus
{
    public const string Pending = "pending", Approved = "approved", Rejected = "rejected";
}

public sealed record ApprovalItem(
    string System, string Id, string Type, string Title, string RequesterLegacyId, string? RequesterName,
    DateTime SubmittedAt, string Status, decimal? Amount, string Version, string Self);

/// <summary>LegacyUserId = the caller's linked legacy id: sources that only show "my turn" items need it. Null = no link, no items.</summary>
public sealed record ApprovalQuery(IReadOnlyList<string>? Types, int Skip, int Take, string? LegacyUserId = null);

public sealed record ApprovalDecision(bool Approve, string Version, string? Comment, string? Reason);

/// <summary>
/// One per system that has approvals. DecideAsync must use Locking.ForUpdateAsync, read the row,
/// call ApprovalRules.Check, then write the legacy status columns and allowed transitions.
/// </summary>
public interface IApprovalSource
{
    string SystemCode { get; }
    IReadOnlyList<string> ApprovalTypes { get; }
    /// <summary>Pending items of the allowed types, newest first. Self is left empty (the Kit fills it).</summary>
    Task<PagedResult<ApprovalItem>> ListPendingAsync(ApprovalQuery query, CancellationToken ct);
    /// <summary>
    /// One item by id. <paramref name="legacyUserId"/> is the caller's link: a source that is per-approver must return null for anyone else's item.
    /// <paramref name="types"/> = the caller's approval types (null = all): an item of another type is null too (404, never 403: no existence leak).
    /// </summary>
    Task<ApprovalItem?> GetAsync(string id, string? legacyUserId, IReadOnlyList<string>? types, CancellationToken ct);
    Task<ApprovalItem> DecideAsync(string id, ApprovalDecision decision, CallerContext caller, CancellationToken ct);
}

public static class ApprovalRules
{
    /// <summary>Order matters: do not reveal the status to someone who has no right to the item.</summary>
    public static void Check(ApprovalItem item, CallerContext caller, ApprovalDecision decision)
    {
        if (caller.LegacyUserId is null || !caller.MayDecide(item.Type)) throw ApiProblem.Forbidden();
        if (string.Equals(item.RequesterLegacyId?.Trim(), caller.LegacyUserId.Trim(), StringComparison.OrdinalIgnoreCase)) throw ApiProblem.Forbidden(); // no self-approval; legacy MySQL ids compare case-insensitively, so must we
        if (item.Status != ApprovalStatus.Pending) throw new ApiProblem(409, ProblemCodes.AlreadyDecided, detail: $"status={item.Status}");
        try { RowVersion.Check(item.Version, decision.Version); }
        catch (ApiProblem) { throw new ApiProblem(409, ProblemCodes.StaleVersion, detail: $"status={item.Status}"); }
    }

    public static ApprovalItem WithSelf(ApprovalItem i) => i with { Self = $"/api/v1/{i.System}/approvals/{Uri.EscapeDataString(i.Id)}" };
}
