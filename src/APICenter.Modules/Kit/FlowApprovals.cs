using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace APICenter.Modules.Kit;

/// <summary>Employee-number compare the way the legacy apps do it: trimmed, case-insensitive, leading zeros ignored on numbers.</summary>
public static class LegacyIds
{
    public static string Norm(string? s)
    {
        var t = (s ?? "").Trim();
        if (t.Length > 0 && t.All(char.IsAsciiDigit)) t = t.TrimStart('0').Length == 0 ? "0" : t.TrimStart('0');
        return t.ToUpperInvariant();
    }

    public static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && Norm(a) == Norm(b);

    /// <summary>Default link rule (text ids): <see cref="Norm"/>; blank is invalid. A link stores exactly this, so "0123"/"123" and "ab-1"/"AB-1" cannot become two links.</summary>
    public static string? CanonicalText(string? s) => string.IsNullOrWhiteSpace(s) ? null : Norm(s);

    /// <summary>Link rule for integer-id systems: plain decimal digits, no sign, no leading zeros; anything that is not an int is invalid.</summary>
    public static string? CanonicalInt(string? s) =>
        int.TryParse(s?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n.ToString(CultureInfo.InvariantCulture) : null;

    /// <summary>
    /// The texts a legacy varchar column may hold for this person, for a SQL IN: the canonical id and, for a numeric id, its zero-padded forms.
    /// Case and trailing spaces need no variant (the legacy collations are case-insensitive PAD SPACE); <see cref="Same"/> re-checks in C#.
    /// ponytail: padding stops at 12 characters (legacy employee numbers are shorter); leading spaces in the column are not matched.
    /// </summary>
    public static List<string> Variants(string? s)
    {
        var n = Norm(s);
        if (n.Length == 0) return [];
        List<string> all = [n];
        if (n.All(char.IsAsciiDigit)) for (var w = n.Length + 1; w <= 12; w++) all.Add(n.PadLeft(w, '0'));
        return all;
    }

    /// <summary>Canonical decimal text only ("123", not "0123" or " 123"): the same person must never have two link values.</summary>
    public static bool TryInt(string? s, out int n) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n.ToString(CultureInfo.InvariantCulture) == s;
}

/// <summary>
/// Read-only approval source built from flows (Wave 1, decision D2). A flow lists the items whose CURRENT step belongs to the caller;
/// nothing else is ever returned. Flows run one after the other because one DbContext is not thread-safe, on ONE connection held
/// for the call (<see cref="Db"/>): the session SET runs once, not once per query.
/// </summary>
public abstract class FlowApprovalSource : IApprovalSource
{
    public const int FlowCap = 500; // ponytail: a person's own pending items are few; page the flow if one ever exceeds this

    public abstract string SystemCode { get; }
    public abstract IReadOnlyList<string> ApprovalTypes { get; }

    /// <summary>
    /// Id prefix ("form:", "pr:"...: every item id of the flow starts with it), types the flow can produce, and the loader.
    /// The loader gets the caller's canonical legacy id.
    /// </summary>
    protected abstract IEnumerable<(string Prefix, string[] Types, Func<string, CancellationToken, Task<List<ApprovalItem>>> Load)> Flows { get; }

    /// <summary>The module context the flows read: its connection is opened once per call. Null (tests) = no connection handling.</summary>
    protected virtual DbContext? Db => null;

    /// <summary>False when the caller's id can never match (e.g. not an int on an int-id system): no connection is opened at all.</summary>
    protected virtual bool CanMatch(string legacyUserId) => true;

    public async Task<PagedResult<ApprovalItem>> ListPendingAsync(ApprovalQuery q, CancellationToken ct)
    {
        var all = await LoadAsync(q.LegacyUserId, q.Types, null, ct);
        var take = Math.Max(q.Take, 1);
        return new PagedResult<ApprovalItem>([.. all.Skip(q.Skip).Take(take)], q.Skip / take + 1, take, all.Count);
    }

    /// <summary>One item: only the flow that owns the id prefix runs, and only for the caller's types (anything else is null, so 404).</summary>
    public async Task<ApprovalItem?> GetAsync(string id, string? legacyUserId, IReadOnlyList<string>? types, CancellationToken ct) =>
        (await LoadAsync(legacyUserId, types, id, ct)).FirstOrDefault(i => i.Id == id);

    private async Task<List<ApprovalItem>> LoadAsync(string? legacyUserId, IReadOnlyList<string>? types, string? id, CancellationToken ct)
    {
        var items = new List<ApprovalItem>();
        if (string.IsNullOrWhiteSpace(legacyUserId) || !CanMatch(legacyUserId.Trim())) return items; // not linked: nothing is "theirs"
        var flows = Flows.Where(f => (types is null || f.Types.Any(t => types.Contains(t))) && (id is null || id.StartsWith(f.Prefix, StringComparison.Ordinal))).ToList();
        if (flows.Count == 0) return items;
        await LegacyDb.OneConnectionAsync(Db, async () =>
        {
            foreach (var (_, _, load) in flows) items.AddRange(await load(legacyUserId.Trim(), ct));
            return 0;
        }, ct);
        if (types is not null) items.RemoveAll(i => !types.Contains(i.Type));
        return [.. items.OrderByDescending(i => i.SubmittedAt).ThenByDescending(i => i.Id, StringComparer.Ordinal)];
    }

    /// <summary>Wave 1 is read-only. The routes are not mapped (ApprovalWrites off); this stops a direct call too.</summary>
    public Task<ApprovalItem> DecideAsync(string id, ApprovalDecision decision, CallerContext caller, CancellationToken ct) =>
        throw new ApiProblem(405, ProblemCodes.MethodNotAllowed);

    protected static DateTime When(DateTime? v) => v ?? DateTime.UnixEpoch;
}
