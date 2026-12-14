using System.Data;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MySql.Data.MySqlClient;

namespace APICenter.Modules.Kit;

public static class LegacyTime
{
    /// <summary>UTC now cut to whole seconds: legacy DATETIME has no fraction, so a rounded value would change the row version we just returned.</summary>
    public static DateTime NowUtc() { var n = DateTime.UtcNow; return n.AddTicks(-(n.Ticks % TimeSpan.TicksPerSecond)); }

    // ConvertZeroDateTime turns 0000-00-00 into DateTime.MinValue: leave it alone, it has no zone.
    public static DateTime ToUtc(DateTime local, TimeZoneInfo tz) =>
        local == DateTime.MinValue ? local : DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz), DateTimeKind.Utc);

    public static DateTime ToLocal(DateTime utc, TimeZoneInfo tz) =>
        utc == DateTime.MinValue ? utc : DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz), DateTimeKind.Unspecified);
}

public static class LegacyDb
{
    public const string DefaultTimeZone = "Asia/Manila";

    /// <summary>
    /// Registers a pooled context for one legacy database. The connection string comes from ConnectionStrings__{key}
    /// (startup fails if missing). No server probing at startup, so a DB that is down never blocks the host.
    /// No EnableRetryOnFailure: the module breaker decides.
    /// </summary>
    public static void Add<TDb>(IServiceCollection services, IConfiguration config, string key) where TDb : DbContext
    {
        var cs = config.GetConnectionString(key);
        if (string.IsNullOrWhiteSpace(cs)) throw new InvalidOperationException($"ConnectionStrings__{key} is not set.");
        var b = new MySqlConnectionStringBuilder(cs) { ConnectionTimeout = 5, DefaultCommandTimeout = 15, ConvertZeroDateTime = true };
        var final = b.ConnectionString;
        services.AddDbContextPool<TDb>(o => o.UseMySQL(final).AddInterceptors(UtcSessionInterceptor.Instance));
        services.TryAddSingleton<ModuleResilienceRegistry>();
    }

    public static TimeZoneInfo TimeZone(IConfiguration config, string key) =>
        TimeZoneInfo.FindSystemTimeZoneById(config[$"Modules:{key}:TimeZone"] ?? config["Legacy:TimeZone"] ?? DefaultTimeZone);

    /// <summary>
    /// Call from OnModelCreating. The model holds UTC. Every legacy session runs with time_zone '+00:00' (<see cref="UtcSessionInterceptor"/>),
    /// so MySQL `timestamp` columns (the default for an unannotated DateTime) arrive as UTC and get no shift. Only columns declared
    /// `datetime` ([Column(TypeName = "datetime")] or HasColumnType) hold the app's wall-clock time and are converted with <paramref name="tz"/>.
    /// A property named UpdatedAt becomes the concurrency token. Tables the dba marks contended should
    /// compare every column instead (call IsConcurrencyToken on each mapped property).
    /// </summary>
    public static void Conventions(ModelBuilder mb, TimeZoneInfo tz)
    {
        foreach (var et in mb.Model.GetEntityTypes())
            foreach (var p in et.GetProperties())
            {
                if (IsDateColumn(p)) continue; // a `date` has no time and no zone: shifting it moves the calendar day
                var zone = IsColumnType(p, "datetime") ? tz : TimeZoneInfo.Utc; // timestamp: already UTC in a '+00:00' session
                if (p.ClrType == typeof(DateTime))
                    p.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(v => LegacyTime.ToLocal(v, zone), v => LegacyTime.ToUtc(v, zone)));
                else if (p.ClrType == typeof(DateTime?))
                    p.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
                        v => v == null ? null : LegacyTime.ToLocal(v.Value, zone), v => v == null ? null : LegacyTime.ToUtc(v.Value, zone)));
                if (p.Name == "UpdatedAt") p.IsConcurrencyToken = true;
            }
    }

    /// <summary>
    /// Whole read model for a legacy module in one call: every [Table] class of the namespace, snake_case columns, soft-delete filters,
    /// time-zone conventions. The classes hold only granted columns, so a query can never select a G or X column.
    /// </summary>
    public static void MapEntities(ModelBuilder mb, System.Reflection.Assembly assembly, string ns, TimeZoneInfo tz)
    {
        foreach (var t in assembly.GetTypes().Where(t => t.Namespace == ns && t.IsDefined(typeof(System.ComponentModel.DataAnnotations.Schema.TableAttribute), false))) mb.Entity(t);
        SnakeCaseColumns(mb);
        SoftDeleteByColumn(mb);
        Conventions(mb, tz);
    }

    /// <summary>Module time zone: Modules:{key}:TimeZone, else the given default (the zone the legacy app writes in).</summary>
    public static TimeZoneInfo TimeZoneOr(IConfiguration config, string key, string fallback) =>
        TimeZoneInfo.FindSystemTimeZoneById(config[$"Modules:{key}:TimeZone"] ?? fallback);

    /// <summary>True when the column is declared `date` (HasColumnType or [Column(TypeName)]). DateOnly properties are never DateTime, so the loop skips them anyway.</summary>
    internal static bool IsDateColumn(Microsoft.EntityFrameworkCore.Metadata.IMutableProperty p) => IsColumnType(p, "date");

    private static bool IsColumnType(Microsoft.EntityFrameworkCore.Metadata.IMutableProperty p, string type) =>
        string.Equals(p.FindAnnotation(Microsoft.EntityFrameworkCore.Metadata.RelationalAnnotationNames.ColumnType)?.Value as string, type, StringComparison.OrdinalIgnoreCase);

    /// <summary>Column name = snake_case of the property unless the property carries [Column("...")]. Call before <see cref="Conventions"/>.</summary>
    public static void SnakeCaseColumns(ModelBuilder mb)
    {
        foreach (var p in mb.Model.GetEntityTypes().SelectMany(et => et.GetProperties()))
            if (p.PropertyInfo?.GetCustomAttribute<System.ComponentModel.DataAnnotations.Schema.ColumnAttribute>()?.Name is null)
                p.SetColumnName(System.Text.RegularExpressions.Regex.Replace(p.Name, "(?<!^)([A-Z])", "_$1").ToLowerInvariant());
    }

    /// <summary>
    /// Soft delete by proven column name on every entity that has it: `Removed` (bool, bool?, byte, byte?: not 1/true),
    /// `DeletedAt` (null) and `IsTest` (not 1/true). Rows that are removed, deleted or test data never leave a read.
    /// </summary>
    public static void SoftDeleteByColumn(ModelBuilder mb)
    {
        foreach (var et in mb.Model.GetEntityTypes().Where(e => !e.ClrType.IsAbstract).ToList())
        {
            var x = Expression.Parameter(et.ClrType, "e");
            var parts = new List<Expression>();
            foreach (var name in new[] { "Removed", "IsTest", "DeletedAt" })
            {
                var pi = et.ClrType.GetProperty(name);
                if (pi is null) continue;
                var m = Expression.Property(x, pi);
                var t = pi.PropertyType;
                parts.Add(name == "DeletedAt" ? Expression.Equal(m, Expression.Constant(null, t))
                    : t == typeof(bool) || t == typeof(bool?) ? Expression.NotEqual(m, Expression.Constant(true, t))
                    : Expression.NotEqual(m, Expression.Constant(Convert.ChangeType(1, Nullable.GetUnderlyingType(t) ?? t), t)));
            }
            if (parts.Count == 0) continue;
            mb.Entity(et.ClrType).HasQueryFilter(Expression.Lambda(parts.Aggregate(Expression.AndAlso), x));
        }
    }

    /// <summary>Soft delete: a global filter on the existing column (e.g. e => e.DeletedAt == null). Never invent a column.</summary>
    public static void SoftDelete<TEntity>(ModelBuilder mb, Expression<Func<TEntity, bool>> notDeleted) where TEntity : class =>
        mb.Entity<TEntity>().HasQueryFilter(notDeleted);

    /// <summary>
    /// Runs <paramref name="work"/> on ONE open connection. EF otherwise opens and closes per query and every open runs the session
    /// SET of <see cref="UtcSessionInterceptor"/> again (one extra round trip per query). Closed in finally, so a pooled context never
    /// goes back to the pool holding a physical connection. Null context: just runs the work.
    /// </summary>
    public static async Task<T> OneConnectionAsync<T>(DbContext? db, Func<Task<T>> work, CancellationToken ct)
    {
        if (db is null) return await work();
        await db.Database.OpenConnectionAsync(ct);
        try { return await work(); }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>DELETE on a table without a proven soft-delete column that is not flagged deletable.</summary>
    public static ApiProblem NotDeletable() => new(405, ProblemCodes.MethodNotAllowed);
}

/// <summary>
/// Runs SET time_zone = '+00:00' on every legacy connection open: `timestamp` values then come back (and are compared) in UTC,
/// whatever the server's global zone is. `datetime` values are not affected by the session zone.
/// MySql.Data has no connection-string option for the session zone, and EF opens a connection per query, so multi-query reads
/// (approval flows, list + count) hold one connection with <see cref="LegacyDb.OneConnectionAsync"/>: one SET per request, not per query.
/// It cannot be skipped per physical connection: the pool may hand out a fresh connection on any open.
/// </summary>
public sealed class UtcSessionInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.DbConnectionInterceptor
{
    public const string Sql = "SET time_zone = '+00:00'";
    public static readonly UtcSessionInterceptor Instance = new();

    public override void ConnectionOpened(System.Data.Common.DbConnection connection, Microsoft.EntityFrameworkCore.Diagnostics.ConnectionEndEventData eventData)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = Sql;
        cmd.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(System.Data.Common.DbConnection connection, Microsoft.EntityFrameworkCore.Diagnostics.ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = Sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}

public static class Locking
{
    /// <summary>
    /// Loads and locks rows: <c>await Locking.RowsAsync(db.Items, $"SELECT * FROM items WHERE id = {id} FOR UPDATE", ct)</c>.
    /// The SQL is sent exactly as written (parameterized). Any LINQ composed on FromSql, including a soft-delete query
    /// filter, makes EF wrap it in a derived table (<c>SELECT .. FROM (SELECT .. FOR UPDATE) AS s</c>), which MySQL 5.7
    /// rejects and other versions may not lock as intended. So: no query filters, no Where/First, materialise here.
    /// Put the soft-delete predicate in the SQL itself.
    /// </summary>
    public static Task<List<T>> RowsAsync<T>(DbSet<T> set, FormattableString sql, CancellationToken ct) where T : class =>
        RowsQuery(set, sql).ToListAsync(ct);

    internal static IQueryable<T> RowsQuery<T>(DbSet<T> set, FormattableString sql) where T : class =>
        sql.Format.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase)
            ? set.FromSql(sql).IgnoreQueryFilters().AsTracking()
            : throw new ArgumentException("Locking SQL must end with FOR UPDATE.", nameof(sql));

    /// <summary>
    /// Short ReadCommitted transaction with lock wait 5 s. Inside <paramref name="work"/> lock rows with <see cref="RowsAsync"/>
    /// by primary key, several rows in ascending PK order.
    /// Check the rule, SaveChanges, return. Error 1205/1213 gets one retry, then 409.
    /// </summary>
    public const string SetLockWaitSql = "SET SESSION innodb_lock_wait_timeout = 5", RestoreLockWaitSql = "SET SESSION innodb_lock_wait_timeout = DEFAULT";

    public static async Task<T> ForUpdateAsync<T>(DbContext db, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        // held open across the transaction(s) so the restore below runs on the same physical connection before it goes back to the pool
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                try
                {
                    await db.Database.ExecuteSqlRawAsync(SetLockWaitSql, ct);
                    var result = await work(ct);
                    await tx.CommitAsync(ct);
                    return result;
                }
                catch (Exception e) when (MySqlFailures.IsLockConflict(e))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    db.ChangeTracker.Clear();
                    if (attempt >= 1) throw ApiProblem.Stale();
                }
            }
        }
        finally
        {
            // the 5 s session value must not leak to the next user of the pooled connection
            try { await db.Database.ExecuteSqlRawAsync(RestoreLockWaitSql, CancellationToken.None); }
            catch (System.Data.Common.DbException) { } // broken connection: the pool discards it
            await db.Database.CloseConnectionAsync();
        }
    }
}
