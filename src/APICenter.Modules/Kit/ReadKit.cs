using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Modules.Kit;

/// <summary>Class S (sensitive, RA 10173): left out of the DTO unless the caller holds {system}:sensitive.</summary>
[AttributeUsage(AttributeTargets.Property)] public sealed class SAttribute : Attribute;
/// <summary>JSON text column: emitted as a JSON value when it parses, else as the raw (capped) string.</summary>
[AttributeUsage(AttributeTargets.Property)] public sealed class JsonColAttribute : Attribute;
/// <summary>varchar column that holds a date in an unknown format: parsed tolerantly, null when unparseable. Never filtered or sorted.</summary>
[AttributeUsage(AttributeTargets.Property)] public sealed class LooseDateAttribute : Attribute;

/// <summary>
/// Entity to DTO. The entities hold only granted (N, P, S) columns, so G and X columns cannot appear; S columns appear only with
/// the sensitive flag. Entities are never serialised: the output is a flat dictionary of camelCase names plus `version`.
/// </summary>
public sealed class Projector<T> where T : class
{
    private const int JsonCap = 64 * 1024;
    private static readonly string[] DateFormats = ["yyyy-MM-dd", "M/d/yyyy", "MM/dd/yyyy", "d-MMM-yyyy", "dd-MMM-yyyy", "yyyy/MM/dd", "MMMM d, yyyy", "MMM d, yyyy", "yyyy-MM-dd HH:mm:ss", "M/d/yyyy h:mm:ss tt"];
    private static readonly (Func<T, object?> Get, string Name, bool S, bool Json, bool Loose)[] Props = [.. typeof(T)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Select(p => (Getter(p), JsonNamingPolicy.CamelCase.ConvertName(p.Name), p.IsDefined(typeof(SAttribute)), p.IsDefined(typeof(JsonColAttribute)), p.IsDefined(typeof(LooseDateAttribute))))];

    /// <summary>Compiled once per property: no reflection per row.</summary>
    private static Func<T, object?> Getter(PropertyInfo p)
    {
        var x = Expression.Parameter(typeof(T), "e");
        return Expression.Lambda<Func<T, object?>>(Expression.Convert(Expression.Property(x, p), typeof(object)), x).Compile();
    }

    public static IReadOnlyList<string> Names(bool sensitive) => [.. Props.Where(p => sensitive || !p.S).Select(p => p.Name)];

    /// <summary>
    /// `version` = keyed HMAC over the values this caller can see (S excluded without :sensitive), so a change in an S column is not
    /// visible to a caller without :sensitive. The same row has a different version with and without :sensitive; both are stable.
    /// </summary>
    public static Dictionary<string, object?> Project(T e, bool sensitive)
    {
        var d = new Dictionary<string, object?>(Props.Length + 1);
        var visible = new List<object?>(Props.Length);
        foreach (var (get, name, s, json, loose) in Props)
        {
            if (!sensitive && s) continue;
            var v = get(e); // read once
            visible.Add(v);
            d[name] = Convert(v, json, loose);
        }
        d["version"] = RowVersion.Compute([.. visible]);
        return d;
    }

    private static object? Convert(object? v, bool json, bool loose) => v switch
    {
        null => null,
        string s when string.IsNullOrWhiteSpace(s) => null,
        string s when loose => ParseLooseDate(s),
        string s when json => AsJson(s),
        string s => s.Trim(),
        DateTime d => d == DateTime.MinValue ? null : DateTime.SpecifyKind(d, DateTimeKind.Utc), // zero date has no zone
        DateOnly d => d == DateOnly.MinValue ? null : d,
        _ => v,
    };

    public static DateOnly? ParseLooseDate(string s)
    {
        s = s.Trim();
        if (DateOnly.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d)) return Plausible(d);
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt)) return Plausible(DateOnly.FromDateTime(dt));
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) && serial is > 20000 and < 80000) // Excel serial date
            return DateOnly.FromDateTime(DateTime.FromOADate(serial));
        return null;
    }

    private static DateOnly? Plausible(DateOnly d) => d.Year is >= 1900 and <= 2200 ? d : null; // 0000-00-00 and friends

    private static object AsJson(string s)
    {
        if (s.Length > JsonCap) return s[..JsonCap];
        try { using var doc = JsonDocument.Parse(s); return doc.RootElement.Clone(); }
        catch (JsonException) { return s; }
    }
}

/// <summary>Closure-like holder: EF sends a member of it as a SQL parameter, not as an inlined literal.</summary>
internal sealed class QueryBox<TV>(TV value) { public TV Value { get; } = value; }

/// <summary>
/// Allow-list for one read resource. Grammar (module code is data, not logic):
/// filters "name=Prop" equals, "name~Prop" prefix, "name&gt;=Prop" and "name&lt;=Prop" ranges, optional "@other" = only valid together with filter `other`.
/// sorts "Prop" or "Prop@other"; order "Prop -Prop" is the default (always end with the key). require "a|b" = at least one of those filters.
/// Anything else in the query string is 422: a dropped filter must never silently return unfiltered rows.
/// </summary>
public sealed class ReadSpec<T> where T : class
{
    private sealed record Filter(string Name, PropertyInfo Prop, string Op, string? Needs);
    private sealed record SortDef(string Name, PropertyInfo Prop, string? Needs);
    private static readonly Regex FilterToken = new(@"^(\w+)(>=|<=|=|~)(\w+)(?:@(\w+))?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string Name { get; }
    public bool SensitiveOnly { get; init; }
    /// <summary>OpenAPI description of the resource's routes (naming notes and the like).</summary>
    public string? Description { get; init; }
    public Func<IQueryCollection, DbContext, CancellationToken, Task<IQueryCollection>>? Prepare { get; init; }
    private readonly Dictionary<string, Filter> _filters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SortDef> _sorts = new(StringComparer.OrdinalIgnoreCase);
    private readonly (PropertyInfo Prop, bool Desc)[] _order;
    private readonly string[] _require;
    private readonly PropertyInfo _key = Prop("Id");

    public ReadSpec(string name, string filters = "", string sorts = "Id", string order = "-Id", string require = "")
    {
        Name = name;
        foreach (var tok in filters.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var m = FilterToken.Match(tok);
            if (!m.Success) throw new ArgumentException($"bad filter '{tok}'");
            _filters[m.Groups[1].Value] = new(m.Groups[1].Value, Prop(m.Groups[3].Value), m.Groups[2].Value, m.Groups[4].Success ? m.Groups[4].Value : null);
        }
        foreach (var tok in sorts.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = tok.Split('@');
            var p = Prop(parts[0]);
            _sorts[JsonNamingPolicy.CamelCase.ConvertName(p.Name)] = new(JsonNamingPolicy.CamelCase.ConvertName(p.Name), p, parts.Length > 1 ? parts[1] : null);
        }
        _order = [.. order.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => (Prop(t.TrimStart('-')), t.StartsWith('-')))];
        _require = require.Split('|', StringSplitOptions.RemoveEmptyEntries);
        foreach (var f in _filters.Values.Where(f => f.Needs is not null && !_filters.ContainsKey(f.Needs))) throw new ArgumentException($"filter {f.Name} needs unknown {f.Needs}");
    }

    private static PropertyInfo Prop(string n) => typeof(T).GetProperty(n, BindingFlags.Public | BindingFlags.Instance) ?? throw new ArgumentException($"{typeof(T).Name} has no {n}");

    public IReadOnlyCollection<string> FilterNames => _filters.Keys;
    public IReadOnlyCollection<string> SortNames => _sorts.Keys;

    /// <summary>Applies filters and sort from the query string. 422 for anything outside the allow-list.</summary>
    public IOrderedQueryable<T> Build(IQueryable<T> source, IQueryCollection q)
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var query = source;
        foreach (var (key, values) in q)
        {
            if (key is "page" or "pageSize" or "sort" or PageQuery.CountParam) continue;
            if (!_filters.TryGetValue(key, out var f)) throw ApiProblem.Invalid(Clean(key), "unknown filter");
            if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Length > 100) throw ApiProblem.Invalid(f.Name, "one value of at most 100 characters is required");
            query = query.Where(Predicate(f, values[0]!.Trim()));
            present.Add(f.Name);
        }
        if (_require.Length > 0 && !_require.Any(present.Contains)) throw ApiProblem.Invalid(_require[0], $"filter {string.Join(" or ", _require)} is required");
        foreach (var f in _filters.Values.Where(f => f.Needs is not null && present.Contains(f.Name) && !present.Contains(f.Needs)))
            throw ApiProblem.Invalid(f.Name, $"only valid together with {f.Needs}");

        IOrderedQueryable<T>? ordered = null;
        PropertyInfo? last = null;
        foreach (var t in Sorting.Parse(q["sort"].FirstOrDefault(), [.. _sorts.Keys]))
        {
            var s = _sorts[t.Field];
            if (s.Needs is not null && !present.Contains(s.Needs)) throw ApiProblem.Invalid("sort", $"sort {s.Name} needs filter {s.Needs}");
            ordered = OrderBy(ordered ?? (IQueryable<T>)query, ordered is null, s.Prop, t.Descending); last = s.Prop;
        }
        if (ordered is null) foreach (var (p, d) in _order) { ordered = OrderBy(ordered ?? (IQueryable<T>)query, ordered is null, p, d); last = p; }
        return last == _key ? ordered! : OrderBy(ordered ?? query, ordered is null, _key, false); // the key ends the order: stable paging
    }

    private static string Clean(string s) => new(s.Where(char.IsLetterOrDigit).Take(40).ToArray());

    private static IOrderedQueryable<T> OrderBy(IQueryable<T> q, bool first, PropertyInfo p, bool desc)
    {
        var x = Expression.Parameter(typeof(T), "e");
        var lambda = Expression.Lambda(Expression.Property(x, p), x);
        var name = first ? (desc ? "OrderByDescending" : "OrderBy") : (desc ? "ThenByDescending" : "ThenBy");
        var m = typeof(Queryable).GetMethods().First(m => m.Name == name && m.GetParameters().Length == 2).MakeGenericMethod(typeof(T), p.PropertyType);
        return (IOrderedQueryable<T>)m.Invoke(null, [q, lambda])!;
    }

    private Expression<Func<T, bool>> Predicate(Filter f, string raw)
    {
        var x = Expression.Parameter(typeof(T), "e");
        var type = f.Prop.PropertyType; var core = Nullable.GetUnderlyingType(type) ?? type;
        object value;
        try
        {
            value = core == typeof(string) ? raw
                : core == typeof(DateOnly) ? DateOnly.ParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                : core == typeof(DateTime) ? DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime
                : core == typeof(bool) ? bool.Parse(raw)
                : System.Convert.ChangeType(raw, core, CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is FormatException or OverflowException or InvalidCastException) { throw ApiProblem.Invalid(f.Name, "invalid value"); }
        var box = Activator.CreateInstance(typeof(QueryBox<>).MakeGenericType(core), value)!;
        Expression v = Expression.Property(Expression.Constant(box), "Value");
        Expression member = Expression.Property(x, f.Prop);
        if (core != type) v = Expression.Convert(v, type);
        Expression body = f.Op switch
        {
            "=" => Expression.Equal(member, v),
            ">=" => Expression.GreaterThanOrEqual(member, v),
            "<=" => Expression.LessThanOrEqual(member, v),
            "~" when core == typeof(string) => Expression.Call(member, typeof(string).GetMethod(nameof(string.StartsWith), [typeof(string)])!, v),
            _ => throw new InvalidOperationException("operator not valid for this type"),
        };
        return Expression.Lambda<Func<T, bool>>(body, x);
    }

    /// <summary>`Id == id` for an int or long key, without a cast on the column. An id beyond an int key's range cannot exist.</summary>
    public IQueryable<T> ById(IQueryable<T> source, long id)
    {
        var x = Expression.Parameter(typeof(T), "e");
        var t = _key.PropertyType;
        if (t == typeof(int) && id is > int.MaxValue or < 0) return source.Where(_ => false);
        var box = Activator.CreateInstance(typeof(QueryBox<>).MakeGenericType(t), System.Convert.ChangeType(id, t, CultureInfo.InvariantCulture))!;
        var body = Expression.Equal(Expression.Property(x, _key), Expression.Property(Expression.Constant(box), "Value"));
        return source.Where(Expression.Lambda<Func<T, bool>>(body, x));
    }
}

public static class ReadEndpoints
{
    /// <summary>GET list and GET {id:long} for one resource. No POST, PUT, PATCH or DELETE exist in Wave 1 (405 by routing).</summary>
    public static void MapRead<T, TDb>(this RouteGroupBuilder module, string systemCode, ReadSpec<T> spec) where T : class where TDb : DbContext
    {
        var g = module.MapResource(spec.Name);
        if (spec.Description is not null) g.WithDescription(spec.Description);
        var sensitiveScope = $"{systemCode}:sensitive";

        bool Gate(HttpContext ctx)
        {
            var has = ctx.GetCaller().Scopes.Contains(sensitiveScope);
            if (spec.SensitiveOnly && !has) throw ApiProblem.Forbidden(ProblemCodes.MissingScope); // the Api filter audits this 403
            return has;
        }

        g.MapGet("/", async (HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
        {
            var sensitive = Gate(ctx);
            var db = ctx.RequestServices.GetRequiredService<TDb>();
            var page = PageQuery.Parse(ctx.Request.Query, RouteKit.MaxPageSize(cfg));
            var r = await LegacyDb.OneConnectionAsync(db, async () => // prepare + page + count: one connection, one session SET
            {
                var q = spec.Prepare is null ? ctx.Request.Query : await spec.Prepare(ctx.Request.Query, db, ct);
                return await PagedResult<T>.FromAsync(spec.Build(db.Set<T>().AsNoTracking(), q), page, ct);
            }, ct);
            return Results.Ok(new PagedResult<Dictionary<string, object?>>([.. r.Items.Select(e => Projector<T>.Project(e, sensitive))], r.Page, r.PageSize, r.Total));
        });

        g.MapGet("/{id:long}", async (long id, HttpContext ctx, CancellationToken ct) =>
        {
            var sensitive = Gate(ctx);
            var db = ctx.RequestServices.GetRequiredService<TDb>();
            var e = await spec.ById(db.Set<T>().AsNoTracking(), id).FirstOrDefaultAsync(ct) ?? throw ApiProblem.NotFound();
            ctx.Audit(id.ToString(CultureInfo.InvariantCulture), Projector<T>.Names(sensitive));
            return Results.Ok(Projector<T>.Project(e, sensitive));
        });
    }
}
