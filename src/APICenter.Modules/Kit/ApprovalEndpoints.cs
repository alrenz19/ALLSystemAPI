using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Modules.Kit;

public sealed record ApproveRequest(string? Version, string? Comment);
public sealed record RejectRequest(string? Version, string? Reason);

public sealed class ApproveRequestValidator : AbstractValidator<ApproveRequest>
{
    public ApproveRequestValidator()
    {
        RuleFor(x => x.Version).NotEmpty().MaximumLength(64);
        RuleFor(x => x.Comment).MaximumLength(500);
    }
}

public sealed class RejectRequestValidator : AbstractValidator<RejectRequest>
{
    public RejectRequestValidator()
    {
        RuleFor(x => x.Version).NotEmpty().MaximumLength(64);
        RuleFor(x => x.Reason).NotEmpty().MaximumLength(500);
    }
}

public static class ApprovalEndpoints
{
    /// <summary>
    /// Generates the per-system routes under `{group}/approvals`. The two GET routes always; approve and reject only when
    /// `writes` is true (config Modules:{Key}:ApprovalWrites, default false until the legacy side effects are copied).
    /// </summary>
    public static void Map(RouteGroupBuilder module, string code, bool writes = false)
    {
        var g = module.MapGroup("/approvals").WithTags("approvals").WithMetadata(new ApprovalRouteMarker())
            .WithDescription($"The caller's approvals inbox. Needs {code}:approve, an active link and an approver right; {code}:read is not needed (decision D4: regular employees get only their inbox).");

        g.MapGet("/", async (HttpContext ctx, IConfiguration cfg, IEnumerable<IApprovalSource> sources, CancellationToken ct) =>
        {
            var caller = ctx.GetCaller();
            if (caller.ApprovalTypes.Count == 0) throw ApiProblem.Forbidden();
            var src = Source(sources, code);
            var page = PageQuery.Parse(ctx.Request.Query, RouteKit.MaxPageSize(cfg));
            var type = ctx.Request.Query["type"].FirstOrDefault();
            if (type is not null && !caller.MayDecide(type)) throw ApiProblem.Forbidden();
            var types = type is not null ? [type] : caller.ApprovalTypes.Contains("*") ? null : caller.ApprovalTypes;
            var r = await src.ListPendingAsync(new ApprovalQuery(types, page.Skip, page.PageSize, caller.LegacyUserId), ct);
            return Results.Ok(new PagedResult<ApprovalItem>([.. r.Items.Select(ApprovalRules.WithSelf)], page.Page, page.PageSize, r.Total));
        });

        g.MapGet("/{id}", async (string id, HttpContext ctx, IEnumerable<IApprovalSource> sources, CancellationToken ct) =>
        {
            var caller = ctx.GetCaller();
            if (caller.ApprovalTypes.Count == 0) throw ApiProblem.Forbidden(); // same as the list: no approver right at all
            var types = caller.ApprovalTypes.Contains("*") ? null : caller.ApprovalTypes;
            var item = await Source(sources, code).GetAsync(id, caller.LegacyUserId, types, ct) ?? throw ApiProblem.NotFound();
            if (!caller.MayDecide(item.Type)) throw ApiProblem.NotFound(); // a source that ignored the types: still no existence leak
            return Results.Ok(ApprovalRules.WithSelf(item));
        });

        if (!writes) return;

        g.MapPost("/{id}/approve", async (string id, ApproveRequest body, HttpContext ctx, IEnumerable<IApprovalSource> sources, CancellationToken ct) =>
        {
            var item = await Source(sources, code).DecideAsync(id, new ApprovalDecision(true, body.Version!, body.Comment, null), ctx.GetCaller(), ct);
            ctx.Audit(id, ["status"], body.Comment, "approve");
            return Results.Ok(ApprovalRules.WithSelf(item));
        }).WithValidation<ApproveRequest>();

        g.MapPost("/{id}/reject", async (string id, RejectRequest body, HttpContext ctx, IEnumerable<IApprovalSource> sources, CancellationToken ct) =>
        {
            var item = await Source(sources, code).DecideAsync(id, new ApprovalDecision(false, body.Version!, null, body.Reason), ctx.GetCaller(), ct);
            ctx.Audit(id, ["status"], body.Reason, "reject");
            return Results.Ok(ApprovalRules.WithSelf(item));
        }).WithValidation<RejectRequest>();
    }

    private static IApprovalSource Source(IEnumerable<IApprovalSource> sources, string code) =>
        sources.FirstOrDefault(s => s.SystemCode == code) ?? throw ApiProblem.NotFound();

    public static void AddValidators(IServiceCollection s) =>
        s.AddSingleton<IValidator<ApproveRequest>, ApproveRequestValidator>().AddSingleton<IValidator<RejectRequest>, RejectRequestValidator>();
}
