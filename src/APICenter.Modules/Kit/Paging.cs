using System.Linq.Expressions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace APICenter.Modules.Kit;

/// <param name="Count">False when the caller sent `count=false`: no COUNT(*) is run and `total` is null unless the page proves it.</param>
public sealed record PageQuery(int Page, int PageSize, bool Count = true)
{
    public const int DefaultPageSize = 25;
    public const string CountParam = "count";
    /// <summary>Deepest row offset a caller may ask for (422 beyond): OFFSET scans every skipped row. Narrow with a filter instead.</summary>
    public const int MaxSkip = 10_000;
    public int Skip => (int)Math.Min((long)(Page - 1) * PageSize, int.MaxValue);

    /// <summary>page, pageSize and count from the query string. Bad numbers, a size above max or an offset above <see cref="MaxSkip"/> give 422.</summary>
    public static PageQuery Parse(IQueryCollection q, int maxPageSize)
    {
        var p = Parse(q["page"].FirstOrDefault(), q["pageSize"].FirstOrDefault(), maxPageSize);
        var c = q[CountParam].FirstOrDefault();
        if (c is null) return p;
        return bool.TryParse(c, out var count) ? p with { Count = count } : throw ApiProblem.Invalid(CountParam, "must be true or false");
    }

    public static PageQuery Parse(string? page, string? pageSize, int maxPageSize)
    {
        var errors = new Dictionary<string, string[]>();
        var p = 1; var s = DefaultPageSize;
        if (page is not null && (!int.TryParse(page, out p) || p < 1)) errors["page"] = ["page must be 1 or more"];
        if (pageSize is not null && (!int.TryParse(pageSize, out s) || s < 1 || s > maxPageSize)) errors["pageSize"] = [$"pageSize must be between 1 and {maxPageSize}"];
        if (errors.Count == 0 && (long)(p - 1) * s > MaxSkip) errors["page"] = [$"page is out of range (offset above {MaxSkip}): narrow the list with a filter"]; // long math: int * int overflows
        if (errors.Count > 0) throw new ApiProblem(422, ProblemCodes.ValidationFailed, errors: errors);
        return new PageQuery(p, s);
    }
}

/// <summary>
/// Paged list. Contract fields unchanged: items, page, pageSize, total. `total` is the exact row count; it is null only when the caller
/// sent `count=false` and the page does not prove it (a short or empty first page always gives the exact total, without a COUNT(*)).
/// </summary>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, long? Total)
{
    /// <summary>Total rows when the fetched page proves it (a short page, or an empty first page); null when a COUNT is needed.</summary>
    public static long? KnownTotal(int fetched, PageQuery page) =>
        fetched > 0 && fetched < page.PageSize ? (long)page.Skip + fetched : fetched == 0 && page.Page == 1 ? 0 : null;

    public static async Task<PagedResult<T>> FromAsync(IQueryable<T> ordered, PageQuery page, CancellationToken ct)
    {
        var items = await ordered.Skip(page.Skip).Take(page.PageSize).ToListAsync(ct);
        // a short, non-empty page is the last one: the total is known without a COUNT(*) round trip; count=false skips it entirely
        var total = KnownTotal(items.Count, page) ?? (page.Count ? await ordered.LongCountAsync(ct) : null);
        return new(items, page.Page, page.PageSize, total);
    }
}

public sealed record SortTerm(string Field, bool Descending);

public static class Sorting
{
    /// <summary>`sort=name,-created` into terms. A field outside the allowlist gives 422.</summary>
    public static IReadOnlyList<SortTerm> Parse(string? sort, IReadOnlyCollection<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(sort)) return [];
        var terms = new List<SortTerm>();
        foreach (var raw in sort.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var desc = raw.StartsWith('-');
            var field = desc ? raw[1..] : raw;
            if (!allowed.Contains(field, StringComparer.OrdinalIgnoreCase)) throw ApiProblem.Invalid("sort", $"unknown sort field '{Sanitize(field)}'");
            terms.Add(new SortTerm(field, desc));
        }
        return terms;
    }

    private static string Sanitize(string s) => new(s.Where(char.IsLetterOrDigit).Take(40).ToArray());

    /// <summary>Applies the sort through an allowlist of expressions. Always include a unique default (e.g. the key) for stable paging.</summary>
    public static IOrderedQueryable<T> Apply<T>(IQueryable<T> query, string? sort,
        IReadOnlyDictionary<string, Expression<Func<T, object>>> allowlist, Expression<Func<T, object>> defaultKey)
    {
        var map = new Dictionary<string, Expression<Func<T, object>>>(allowlist, StringComparer.OrdinalIgnoreCase);
        IOrderedQueryable<T>? ordered = null;
        foreach (var t in Parse(sort, [.. map.Keys]))
        {
            var key = map[t.Field];
            ordered = ordered is null
                ? (t.Descending ? query.OrderByDescending(key) : query.OrderBy(key))
                : (t.Descending ? ordered.ThenByDescending(key) : ordered.ThenBy(key));
        }
        return ordered is null ? query.OrderBy(defaultKey) : ordered.ThenBy(defaultKey);
    }
}
