using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Modules.Kit;

/// <summary>Marks the approvals routes so the Api filter asks for the {system}:approve scope.</summary>
public sealed record ApprovalRouteMarker;

public static class RouteKit
{
    public static int MaxPageSize(IConfiguration c) => c.GetValue<int?>("Paging:MaxPageSize") ?? 100;

    /// <summary>`/{name}` sub-group for one resource. "approvals" is reserved for the generic approval routes.</summary>
    public static RouteGroupBuilder MapResource(this RouteGroupBuilder group, string name)
    {
        if (name.Equals("approvals", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("'approvals' is a reserved resource name.");
        return group.MapGroup("/" + name).WithTags(name);
    }

    /// <summary>FluentValidation on the body argument of type T. Failures become 422 with field errors.</summary>
    public static RouteHandlerBuilder WithValidation<T>(this RouteHandlerBuilder b) where T : class =>
        b.AddEndpointFilter(async (ctx, next) =>
        {
            var arg = ctx.Arguments.OfType<T>().FirstOrDefault();
            if (arg is null) throw ApiProblem.Invalid("body", "request body is required");
            var result = await ctx.HttpContext.RequestServices.GetRequiredService<IValidator<T>>().ValidateAsync(arg, ctx.HttpContext.RequestAborted);
            if (!result.IsValid)
                throw new ApiProblem(422, ProblemCodes.ValidationFailed, errors: result.Errors
                    .GroupBy(e => char.ToLowerInvariant(e.PropertyName[0]) + e.PropertyName[1..])
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()));
            return await next(ctx);
        });
}

/// <summary>Wraps module handlers in that module's breaker: DB down or open breaker gives 503, other modules unaffected.</summary>
public sealed class ModuleGuardFilter(string code) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var res = ctx.HttpContext.RequestServices.GetRequiredService<ModuleResilienceRegistry>().For(code);
        return await res.RunAsync(async _ => await next(ctx), ctx.HttpContext.RequestAborted);
    }
}
