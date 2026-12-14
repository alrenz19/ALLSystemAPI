using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.EntityFrameworkCore;

namespace APICenter.Api.Admin;

public sealed record AuditDto(long Id, DateTime OccurredAt, Guid? UserId, string? ClientId, string? SystemCode, string? Resource, string? RecordId,
    string Action, string Result, string? Fields, string? Reason, string CorrelationId, string? Ip);

internal static class AuditEndpoints
{
    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/audit", async (HttpContext ctx, IdentityDb db, IEncryptionService enc, IConfiguration cfg, CancellationToken ct) =>
        {
            var q = ctx.Request.Query;
            var page = PageQuery.Parse(q, RouteKit.MaxPageSize(cfg));
            var rows = db.AuditLog.AsNoTracking().AsQueryable();
            if (q["from"].FirstOrDefault() is { } f) { if (!DateTime.TryParse(f, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var from)) throw ApiProblem.Invalid("from", "invalid date"); rows = rows.Where(a => a.OccurredAt >= from); }
            if (q["to"].FirstOrDefault() is { } t) { if (!DateTime.TryParse(t, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var to)) throw ApiProblem.Invalid("to", "invalid date"); rows = rows.Where(a => a.OccurredAt <= to); }
            if (q["userId"].FirstOrDefault() is { } u) { if (!Guid.TryParse(u, out var uid)) throw ApiProblem.Invalid("userId", "invalid id"); rows = rows.Where(a => a.UserId == uid); }
            if (q["system"].FirstOrDefault() is { Length: > 0 } s) rows = rows.Where(a => a.SystemCode == s);
            if (q["action"].FirstOrDefault() is { Length: > 0 } act) rows = rows.Where(a => a.Action == act);
            var ordered = rows.OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id);
            var list = await ordered.Skip(page.Skip).Take(page.PageSize).ToListAsync(ct);
            return Results.Ok(new PagedResult<AuditDto>([.. list.Select(a => new AuditDto(a.Id, a.OccurredAt, a.UserId, a.ClientId, a.SystemCode, a.Resource, a.RecordId,
                a.Action, a.Result, a.Fields, a.ReasonEnc is null ? null : enc.Decrypt(a.ReasonEnc, AuditWriter.ReasonContext(a)), a.CorrelationId, a.Ip))], page.Page, page.PageSize, await ordered.LongCountAsync(ct)));
        });

        admin.MapGet("/health", (IEnumerable<ModuleDefinition> modules, ModuleResilienceRegistry registry) =>
            Results.Ok(new
            {
                modules = modules.Select(m =>
                {
                    var r = registry.For(m.Code);
                    return new { code = m.Code, status = r.BreakerState switch { "Closed" => "up", "HalfOpen" => "degraded", _ => "down" }, breaker = r.BreakerState };
                }),
            }));
    }
}
