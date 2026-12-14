using APICenter.Api.Auth;
using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.EntityFrameworkCore;

namespace APICenter.Api.Approvals;

internal sealed record SourceResult(string Code, IReadOnlyList<ApprovalItem> Items, bool Failed);

public sealed record PendingResponse(IReadOnlyList<ApprovalItem> Items, IReadOnlyList<string> Unavailable);

internal static class AggregateEndpoint
{
    private static readonly TimeSpan PerSource = TimeSpan.FromSeconds(3);

    public static void Map(RouteGroupBuilder v1)
    {
        // user tokens only; each source is checked for its own {system}:approve scope, link and ApproverRights
        var g = v1.MapGroup("/approvals").WithTags("approvals").AddEndpointFilter(new CallerContextFilter(CallerMode.UserOnly));

        g.MapGet("/pending", async (HttpContext ctx, IdentityDb db, IEnumerable<IApprovalSource> sources, ModuleResilienceRegistry registry, IConfiguration cfg, CancellationToken ct) =>
        {
            var caller = ctx.GetCaller();
            var q = ctx.Request.Query;
            var size = PageQuery.Parse(null, q["pageSize"].FirstOrDefault(), RouteKit.MaxPageSize(cfg)).PageSize;
            var type = q["type"].FirstOrDefault();
            var uid = caller.UserId!.Value;

            var rights = await db.ApproverRights.AsNoTracking().Where(r => r.UserId == uid && r.IsActive && r.System!.IsActive)
                .Select(r => new { Code = r.System!.Code, r.ApprovalType }).ToListAsync(ct);
            var links = await db.UserSystemLinks.AsNoTracking().Where(l => l.UserId == uid && l.IsActive)
                .Select(l => new { Code = l.System!.Code, l.LegacyUserId }).ToDictionaryAsync(l => l.Code, l => l.LegacyUserId, ct);

            var tasks = sources.Select(async src =>
            {
                var types = rights.Where(r => r.Code == src.SystemCode).Select(r => r.ApprovalType).ToList();
                if (types.Count == 0 || !links.TryGetValue(src.SystemCode, out var legacy) || !caller.Scopes.Contains($"{src.SystemCode}:approve"))
                    return new SourceResult(src.SystemCode, [], false);
                var c = caller with { SystemCode = src.SystemCode, LegacyUserId = legacy, ApprovalTypes = types };
                if (type is not null && !c.MayDecide(type)) return new SourceResult(src.SystemCode, [], false);
                var allowed = type is not null ? [type] : types.Contains("*") ? null : (IReadOnlyList<string>)types;
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(PerSource);
                    var page = await registry.For(src.SystemCode).RunAsync(
                        async t => await src.ListPendingAsync(new ApprovalQuery(allowed, 0, size, legacy), t), cts.Token);
                    return new SourceResult(src.SystemCode, [.. page.Items.Select(ApprovalRules.WithSelf)], false);
                }
                catch (Exception) when (!ct.IsCancellationRequested) // timeout, 503 or any source failure: report it, keep the rest
                {
                    return new SourceResult(src.SystemCode, [], true);
                }
            }).ToList();

            var results = await Task.WhenAll(tasks);
            var items = results.SelectMany(r => r.Items.Take(size)).OrderByDescending(i => i.SubmittedAt).ToList();
            return Results.Ok(new PendingResponse(items, [.. results.Where(r => r.Failed).Select(r => r.Code)]));
        });
    }
}
