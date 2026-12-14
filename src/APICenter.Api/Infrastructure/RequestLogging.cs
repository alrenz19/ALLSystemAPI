using System.Diagnostics;
using APICenter.Modules.Kit;
using Microsoft.AspNetCore.Routing;

namespace APICenter.Api.Infrastructure;

/// <summary>Sets the correlation id (trace id) and echoes it as X-Correlation-Id.</summary>
public sealed class CorrelationMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext ctx)
    {
        var id = Activity.Current?.TraceId.ToString() ?? ctx.TraceIdentifier;
        ctx.Items["correlationId"] = id;
        ctx.Response.OnStarting(() => { ctx.Response.Headers["X-Correlation-Id"] = id; return Task.CompletedTask; });
        return next(ctx);
    }
}

/// <summary>
/// One line per request: method, route template, status, ms, client id, user guid, module, exception type, MySQL error number.
/// Never the path values, query string, headers, bodies, tokens, company_id, email, names or exception messages.
/// </summary>
public sealed class RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> log)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        var sw = Stopwatch.StartNew();
        Exception? error = null;
        try { await next(ctx); }
        catch (Exception e) { error = e; throw; }
        finally
        {
            var route = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            var status = error is null ? ctx.Response.StatusCode : ProblemMapping.Map(error).Status;
            var level = status >= 500 ? LogLevel.Error : status >= 400 ? LogLevel.Warning : LogLevel.Information;
            log.Log(level, "{Method} {Route} {Status} {Elapsed}ms client={ClientId} user={UserId} module={Module} correlationId={CorrelationId} exception={ExceptionType} mysql={MySqlError}",
                ctx.Request.Method, route, status, sw.ElapsedMilliseconds,
                ctx.User.FindFirst("client_id")?.Value, ctx.User.UserGuid(), ctx.Items["module"],
                ProblemMapping.Correlation(ctx), error?.GetType().Name, error is null ? null : MySqlFailures.Number(error));
        }
    }
}
