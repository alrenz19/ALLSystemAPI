using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenIddict.EntityFrameworkCore.Models;

namespace APICenter.Identity;

/// <summary>Everything the per-request check needs, from one identity-DB query.</summary>
public sealed record AccessSnapshot(
    bool UserActive, string? SecurityStamp, string? Role, DateTimeOffset? LockoutEnd,
    bool? SystemActive, bool? LinkActive, string? LegacyUserId, string? ClientProperties,
    bool ReadGranted = false, bool SensitiveGranted = false, bool WriteGranted = false);

public sealed record ClientSnapshot(bool? SystemActive, string? ClientProperties);

public sealed record LockoutResult(int FailedCount, DateTimeOffset? LockoutEnd);

public static class AccessQueries
{
    /// <summary>A client is disabled by the admin API with this marker in the OpenIddict Properties JSON.</summary>
    public const string DisabledMarker = "\"disabled\":true";

    public static bool ClientDisabled(string? properties) => properties?.Contains(DisabledMarker, StringComparison.Ordinal) == true;

    public static IQueryable<ClientSnapshot> Client(IdentityDb db, string clientId, string? systemCode) =>
        db.Set<OpenIddictEntityFrameworkCoreApplication>().AsNoTracking().Where(a => a.ClientId == clientId).Select(a => new ClientSnapshot(
            db.Systems.Where(s => s.Code == systemCode).Select(s => (bool?)s.IsActive).FirstOrDefault(), a.Properties));

    public static IQueryable<AccessSnapshot> Snapshot(IdentityDb db, Guid userId, string clientId, string? systemCode) =>
        db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new AccessSnapshot(
            u.IsActive,
            u.SecurityStamp,
            (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id where ur.UserId == u.Id select r.Name).FirstOrDefault(),
            u.LockoutEnd,
            db.Systems.Where(s => s.Code == systemCode).Select(s => (bool?)s.IsActive).FirstOrDefault(),
            db.UserSystemLinks.Where(l => l.UserId == u.Id && l.System!.Code == systemCode).Select(l => (bool?)l.IsActive).FirstOrDefault(),
            db.UserSystemLinks.Where(l => l.UserId == u.Id && l.System!.Code == systemCode).Select(l => l.LegacyUserId).FirstOrDefault(),
            db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(a => a.ClientId == clientId).Select(a => a.Properties).FirstOrDefault(),
            db.UserScopeGrants.Any(g => g.UserId == u.Id && g.IsActive && g.Scope == systemCode + ":read"),
            db.UserScopeGrants.Any(g => g.UserId == u.Id && g.IsActive && g.Scope == systemCode + ":sensitive"),
            db.UserScopeGrants.Any(g => g.UserId == u.Id && g.IsActive && g.Scope == systemCode + ":write")));

    /// <summary>Active `{system}:read` / `:write` / `:sensitive` entitlements of the user (decision D4).</summary>
    public static IQueryable<string> GrantedScopes(IdentityDb db, Guid userId) =>
        db.UserScopeGrants.AsNoTracking().Where(g => g.UserId == userId && g.IsActive).Select(g => g.Scope);

    /// <summary>Codes of active systems the user has an active link to (`{system}:approve` needs one).</summary>
    public static IQueryable<string> LinkedSystems(IdentityDb db, Guid userId) =>
        db.UserSystemLinks.AsNoTracking().Where(l => l.UserId == userId && l.IsActive && l.System!.IsActive).Select(l => l.System!.Code);

    public static IQueryable<string> ApprovalTypes(IdentityDb db, Guid userId, string systemCode) =>
        db.ApproverRights.AsNoTracking()
            .Where(a => a.UserId == userId && a.IsActive && a.System!.Code == systemCode)
            .Select(a => a.ApprovalType);

    public static IQueryable<string> ApprovalSystems(IdentityDb db, Guid userId) =>
        db.ApproverRights.AsNoTracking()
            .Where(a => a.UserId == userId && a.IsActive && a.System!.IsActive)
            .Select(a => a.System!.Code).Distinct();

    /// <summary>Failed logins by this IP against this account in the window (from the audit log; index UserId+OccurredAt).</summary>
    public static IQueryable<AuditEntry> IpFailures(IdentityDb db, Guid userId, string? ip, DateTime since) =>
        db.AuditLog.AsNoTracking().Where(a => a.UserId == userId && a.Ip == ip && a.Action == "login"
            && (a.Result == "failure" || a.Result == "lockout") && a.OccurredAt > since);

    internal const string RegisterFailureSql = """
        UPDATE Users SET
          AccessFailedCount = CASE WHEN AccessFailedCount + 1 >= @max THEN 0 ELSE AccessFailedCount + 1 END,
          LockoutEnd = CASE WHEN AccessFailedCount + 1 >= @max THEN @lockEnd ELSE LockoutEnd END
        OUTPUT inserted.AccessFailedCount, inserted.LockoutEnd
        WHERE Id = @id
        """;

    /// <summary>
    /// One atomic UPDATE with OUTPUT: parallel wrong guesses on any instance cannot lose an increment.
    /// Returns the failed count after the update (0 when this failure triggered the lockout).
    /// </summary>
    public static async Task<LockoutResult?> RegisterFailureAsync(IdentityDb db, Guid userId, int max, TimeSpan lockFor, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = RegisterFailureSql;
            Add(cmd, "@max", DbType.Int32, max);
            Add(cmd, "@lockEnd", DbType.DateTimeOffset, DateTimeOffset.UtcNow.Add(lockFor));
            Add(cmd, "@id", DbType.Guid, userId);
            if (db.Database.CurrentTransaction is { } tx) cmd.Transaction = tx.GetDbTransaction();
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return null;
            return new LockoutResult(rd.GetInt32(0), rd.IsDBNull(1) ? null : rd.GetFieldValue<DateTimeOffset>(1));
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    public static Task ResetFailuresAsync(IdentityDb db, Guid userId, CancellationToken ct) =>
        db.Users.Where(u => u.Id == userId && (u.AccessFailedCount != 0 || u.LockoutEnd != null))
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.AccessFailedCount, 0).SetProperty(u => u.LockoutEnd, (DateTimeOffset?)null), ct);

    private static void Add(DbCommand cmd, string name, DbType type, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name; p.DbType = type; p.Value = value;
        cmd.Parameters.Add(p);
    }
}
