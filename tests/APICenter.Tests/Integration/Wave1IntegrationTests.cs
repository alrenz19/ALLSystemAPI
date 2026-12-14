using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MySql.Data.MySqlClient;

namespace APICenter.Tests.Integration;

public sealed class NeedsMySqlFact : FactAttribute
{
    public NeedsMySqlFact([System.Runtime.CompilerServices.CallerFilePath] string? sourceFilePath = null, [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    { Skip = "Set APICENTER_TEST_MYSQL (throwaway server, user limited to apic_test_%) to run."; SkipUnless = nameof(Env.HasMySql); SkipType = typeof(Env); }
}

/// <summary>The migration seeds the three Wave 1 systems and their scopes (Identity DB only).</summary>
[Trait("Category", "Integration")]
public class Wave1SeedTests(IdentityFixture f) : IClassFixture<IdentityFixture>
{
    [NeedsIdentityDbFact]
    public async Task Migration_SeedsThreeSystems_AndFourScopesEach()
    {
        await using var scope = f.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        var codes = await db.Systems.AsNoTracking().Select(s => s.Code).ToListAsync();
        Assert.Contains("attendtrack", codes); Assert.Contains("hr-labor", codes); Assert.Contains("toyo_recruitment", codes);
        var scopes = scope.ServiceProvider.GetRequiredService<OpenIddict.Abstractions.IOpenIddictScopeManager>();
        foreach (var code in new[] { "attendtrack", "hr-labor", "toyo_recruitment" })
            foreach (var s in new[] { "read", "write", "approve", "sensitive" })
                Assert.NotNull(await scopes.FindByNameAsync($"{code}:{s}"));
    }
}

/// <summary>Needs a throwaway MySQL. Proves the type pitfalls the unit tests can only model: bigint unsigned, date, timestamp zone, zero date.</summary>
[Trait("Category", "Integration")]
public class Wave1MySqlTests
{
    private sealed class Probe { public long Id { get; set; } public DateOnly Hired { get; set; } public DateTime Stamp { get; set; } public DateOnly? Zero { get; set; } }

    private sealed class ProbeDb(DbContextOptions<ProbeDb> o) : DbContext(o)
    {
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Probe>(b => { b.ToTable("w1_probe"); b.Property(p => p.Id).HasColumnName("id"); b.Property(p => p.Hired).HasColumnName("hired"); b.Property(p => p.Stamp).HasColumnName("stamp").HasColumnType("datetime"); b.Property(p => p.Zero).HasColumnName("zero_date"); });
            LegacyDb.Conventions(mb, TimeZoneInfo.FindSystemTimeZoneById("Asia/Manila"));
        }
    }

    [NeedsMySqlFact]
    public async Task BigIntUnsigned_DateOnly_AndManilaTimestamp_RoundTrip()
    {
        var name = "apic_test_w1_" + Guid.NewGuid().ToString("N");
        await using var admin = new MySqlConnection(Env.MySql!);
        await admin.OpenAsync();
        await Exec(admin, $"CREATE DATABASE `{name}`");
        try
        {
            var cs = new MySqlConnectionStringBuilder(Env.MySql!) { Database = name, ConvertZeroDateTime = true }.ConnectionString;
            await using (var c = new MySqlConnection(cs))
            {
                await c.OpenAsync();
                await Exec(c, "CREATE TABLE w1_probe (id BIGINT UNSIGNED NOT NULL PRIMARY KEY, hired DATE NOT NULL, stamp DATETIME NOT NULL, zero_date DATE NULL)");
                await Exec(c, "INSERT INTO w1_probe VALUES (18446744073709, '2026-01-05', '2026-01-05 08:00:00', NULL)");
            }
            await using var db = new ProbeDb(new DbContextOptionsBuilder<ProbeDb>().UseMySQL(cs).Options);
            var p = await db.Set<Probe>().AsNoTracking().SingleAsync();
            Assert.Equal(18446744073709L, p.Id);
            Assert.Equal(new DateOnly(2026, 1, 5), p.Hired);                            // a date never moves with the zone
            Assert.Equal(new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc), p.Stamp); // Manila 08:00 = 00:00 UTC
            Assert.Null(p.Zero);
        }
        finally { await Exec(admin, $"DROP DATABASE IF EXISTS `{name}`"); }
    }

    private static async Task Exec(MySqlConnection c, string sql) { await using var cmd = c.CreateCommand(); cmd.CommandText = sql; await cmd.ExecuteNonQueryAsync(); }
}
