using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace APICenter.Identity;

public sealed record AuditRecord(
    string Action, string Result, string CorrelationId,
    Guid? UserId = null, string? ClientId = null, string? AttemptedCompanyId = null,
    string? SystemCode = null, string? Resource = null, string? RecordId = null,
    string? Fields = null, string? Reason = null, string? Ip = null);

/// <summary>Append-only audit insert on its own context so it never saves unrelated pending changes.</summary>
public sealed class AuditWriter(IDbContextFactory<IdentityDb> factory, IEncryptionService enc, IOptions<AuthOptions> auth)
{
    public async Task WriteAsync(AuditRecord r, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var entry = new AuditEntry
        {
            OccurredAt = DateTime.UtcNow,
            UserId = r.UserId,
            ClientId = Trim(r.ClientId, 100),
            AttemptedCompanyId = CompanyIdRule.ForAudit(r.AttemptedCompanyId, auth.Value.CompanyIdPattern),
            SystemCode = Trim(r.SystemCode, 50),
            Resource = Trim(r.Resource, 100),
            RecordId = Trim(r.RecordId, 100),
            Action = Trim(r.Action, 64)!,
            Result = Trim(r.Result, 32)!,
            Fields = Trim(r.Fields, 500),
            CorrelationId = Trim(r.CorrelationId, 64) ?? "",
            Ip = Trim(r.Ip, 45),
        };
        // AuditLog is append-only (UPDATE denied) and its id is DB-generated, so the row id is the row's own immutable columns
        if (!string.IsNullOrEmpty(r.Reason)) entry.ReasonEnc = enc.Encrypt(r.Reason, ReasonContext(entry));
        db.AuditLog.Add(entry);
        await db.SaveChangesAsync(ct);
    }

    public static string ReasonContext(AuditEntry e) =>
        PiiContext.Of("AuditLog", "ReasonEnc", $"{e.CorrelationId}|{e.Action}|{e.Resource}|{e.RecordId}|{e.UserId}");

    private static string? Trim(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
