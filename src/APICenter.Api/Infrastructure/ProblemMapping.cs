using APICenter.Modules.Kit;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace APICenter.Api.Infrastructure;

public sealed record ProblemInfo(int Status, string Code, IReadOnlyDictionary<string, string[]>? Errors = null, int? RetryAfter = null, string? Detail = null);

/// <summary>Exception to RFC 9457 mapping. Bodies carry a code and a correlation id, never driver or exception text.</summary>
public static class ProblemMapping
{
    public static ProblemInfo Map(Exception e)
    {
        switch (e)
        {
            case ApiProblem p: return new(p.Status, p.Code, p.Errors, p.RetryAfterSeconds, p.Detail); // Detail is generic by contract (e.g. status=approved)
            case FluentValidation.ValidationException v:
                return new(422, ProblemCodes.ValidationFailed, v.Errors.GroupBy(x => x.PropertyName).ToDictionary(g => g.Key, g => g.Select(x => x.ErrorMessage).ToArray()));
            case BadHttpRequestException b: return new(b.StatusCode, ProblemCodes.ValidationFailed);
            case DbUpdateConcurrencyException: return new(409, ProblemCodes.StaleVersion);
        }
        if (SqlServerNumber(e) is 2601 or 2627) return new(409, ProblemCodes.Duplicate);
        if (MySqlFailures.Number(e) is { } n) { var p = ApiProblem.FromMySql(n); return new(p.Status, p.Code, null, p.RetryAfterSeconds); }
        if (MySqlFailures.IsTransient(e)) return new(503, ProblemCodes.ModuleUnavailable, RetryAfter: 30);
        return new(500, ProblemCodes.InternalError);
    }

    public static int? SqlServerNumber(Exception? e)
    {
        for (; e is not null; e = e.InnerException) if (e is SqlException s) return s.Number;
        return null;
    }

    public static string Correlation(HttpContext ctx) =>
        ctx.Items["correlationId"] as string ?? System.Diagnostics.Activity.Current?.TraceId.ToString() ?? ctx.TraceIdentifier;

    public static Task WriteAsync(HttpContext ctx, ProblemInfo p)
    {
        ctx.Response.StatusCode = p.Status;
        if (p.RetryAfter is { } s) ctx.Response.Headers.RetryAfter = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var body = new Dictionary<string, object?>
        {
            ["type"] = $"urn:apicenter:problem:{p.Code}",
            ["title"] = ReasonPhrases.GetReasonPhrase(p.Status),
            ["status"] = p.Status,
            ["code"] = p.Code,
            ["correlationId"] = Correlation(ctx),
        };
        if (p.Detail is not null) body["detail"] = p.Detail;
        if (p.Errors is not null) body["errors"] = p.Errors;
        return ctx.Response.WriteAsJsonAsync(body, (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json");
    }

    /// <summary>Code for a bare status (401, 403, 404, 405, 429...) written by the framework.</summary>
    public static string CodeFor(int status) => status switch
    {
        401 => ProblemCodes.Unauthorized, 403 => ProblemCodes.Forbidden, 404 => ProblemCodes.NotFound,
        405 => ProblemCodes.MethodNotAllowed, 429 => ProblemCodes.RateLimited, >= 500 => ProblemCodes.InternalError,
        _ => ProblemCodes.ValidationFailed,
    };
}
