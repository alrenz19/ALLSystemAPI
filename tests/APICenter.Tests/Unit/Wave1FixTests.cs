using System.Text.RegularExpressions;
using APICenter.Api.Admin;
using APICenter.Modules.Attendtrack;
using APICenter.Modules.HrLabor;
using APICenter.Modules.Kit;
using APICenter.Modules.ToyoRecruitment;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace APICenter.Tests.Unit;

/// <summary>Regression tests for the Wave 1 step 6/7 findings (wave1-fix).</summary>
public class Wave1SensitiveMarksTests
{
    /// <summary>(db, table) -> S columns, from the DATABASE_SCHEMA.md Wave 1 per-resource tables.</summary>
    internal static Dictionary<(string Db, string Table), HashSet<string>> SchemaS()
    {
        var lines = File.ReadAllLines(Path.Combine(ArchitectureTests.RepoRoot(), ".claude", "DATABASE_SCHEMA.md"));
        var map = new Dictionary<(string, string), HashSet<string>>();
        string? db = null;
        foreach (var line in lines.SkipWhile(l => !l.StartsWith("# Wave 1", StringComparison.Ordinal)))
        {
            var h = Regex.Match(line, @"^### (attendtrack|hr-labor|toyo_recruitment)\b");
            if (h.Success) { db = h.Groups[1].Value; continue; }
            if (line.StartsWith("## ", StringComparison.Ordinal) && !line.StartsWith("## W1.B", StringComparison.Ordinal)) db = null;
            if (db is null || !line.StartsWith("| `", StringComparison.Ordinal)) continue;
            var cells = SplitTop(line.Trim().Trim('|'), '|');
            if (cells.Count != 7) continue; // the filter/sort tables have 5 cells
            var table = Regex.Match(cells[0], "`([^`]+)`").Groups[1].Value;
            map[(db, table)] = [.. SplitTop(cells[4], ',').Select(Column).Where(c => c.Length > 0 && c != "none")];
        }
        return map;
    }

    /// <summary>Splits on <paramref name="sep"/> outside (), [] and {}: "total_wage (decimal 10,2), x" is two items, not three.</summary>
    internal static List<string> SplitTop(string s, char sep)
    {
        var parts = new List<string>(); var depth = 0; var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            else if (c == sep && depth == 0) { parts.Add(s[start..i].Trim()); start = i + 1; }
        }
        parts.Add(s[start..].Trim());
        return parts;
    }

    /// <summary>"overall_score (dec 6,2)" -> overall_score; "birth_date*" -> birth_date; "**x**" -> x.</summary>
    private static string Column(string item) => Regex.Match(item.Replace("*", "").Replace("`", ""), @"^\s*([A-Za-z0-9_]+)").Groups[1].Value.ToLowerInvariant();

    [Fact]
    public void SplitTop_KeepsCommasInsideTypeBrackets()
    {
        Assert.Equal(["basic_wage", "total_wage (decimal 10,2)", "x"], SplitTop("basic_wage, total_wage (decimal 10,2), x", ','));
        Assert.Equal(["raw_score", "overall_score (dec 6,2)", "score_details (longtext, `utf8mb4_bin`)"], SplitTop("raw_score, overall_score (dec 6,2), score_details (longtext, `utf8mb4_bin`)", ','));
    }

    [Fact] // fails before the fix: final_dispositions.total_wage, applicant_pipeline_score.overall_score/score_details had no [S]
    public void EveryEntity_SMarks_MatchTheSchemaSColumn()
    {
        var schema = SchemaS();
        Assert.True(schema.Count >= 50, $"schema parse found only {schema.Count} tables");
        var problems = new List<string>();
        foreach (var (db, _, _, make) in W1.Modules)
        {
            using var ctx = make();
            foreach (var et in ctx.Model.GetEntityTypes())
            {
                var table = et.GetTableName()!;
                if (!schema.TryGetValue((db, table), out var s)) continue; // internal sources (users, tokens) are not resources
                foreach (var p in et.GetProperties())
                {
                    var col = p.GetColumnName().ToLowerInvariant();
                    var marked = p.PropertyInfo?.IsDefined(typeof(SAttribute), false) == true;
                    if (marked != s.Contains(col)) problems.Add($"{db}.{table}.{col}: entity S={marked}, schema S={s.Contains(col)}");
                }
            }
        }
        Assert.Empty(problems);
    }
}

/// <summary>Fake legacy server: connection opens are suppressed, every command is captured and answered from <see cref="Answer"/>.</summary>
internal sealed class FakeLegacy : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
{
    public readonly List<(string Sql, object?[] Params)> Commands = [];
    public Func<string, System.Data.DataTable>? Answer { get; init; }

    private sealed class NoOpen : Microsoft.EntityFrameworkCore.Diagnostics.DbConnectionInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> ConnectionOpeningAsync(System.Data.Common.DbConnection c, Microsoft.EntityFrameworkCore.Diagnostics.ConnectionEventData e, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult r, CancellationToken ct = default) =>
            ValueTask.FromResult(Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult.Suppress());
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> ConnectionClosingAsync(System.Data.Common.DbConnection c, Microsoft.EntityFrameworkCore.Diagnostics.ConnectionEventData e, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult r) =>
            ValueTask.FromResult(Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult.Suppress());
    }

    public DbContextOptions<T> Options<T>() where T : DbContext =>
        new DbContextOptionsBuilder<T>().UseMySQL(W1.FakeCs).AddInterceptors(this, new NoOpen()).Options;

    public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken ct = default)
    {
        Commands.Add((command.CommandText, [.. command.Parameters.Cast<System.Data.Common.DbParameter>().Select(p => p.Value)]));
        var table = Answer?.Invoke(command.CommandText) ?? new System.Data.DataTable();
        return ValueTask.FromResult(Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>.SuppressWithResult(table.CreateDataReader()));
    }

    public static System.Data.DataTable One(long v) { var t = new System.Data.DataTable(); t.Columns.Add("v", typeof(long)); t.Rows.Add(v); return t; }
}

public class Wave1FixTests
{
    // item 2: keyed version
    [Fact] // fails before the fix: version was the plain SHA-256 of the canonical text, computable by anyone who knows the values
    public void Version_IsKeyed_NotAPlainHashOfTheValues()
    {
        var plain = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("2:Sx|")));
        Assert.NotEqual(plain, RowVersion.Compute("x"));
        Assert.Equal(RowVersion.Compute("x"), RowVersion.Compute("x")); // stable within the process
    }

    [Theory]
    [InlineData("Production", null, false)]
    [InlineData("Staging", "", false)]
    [InlineData("Production", "c2hvcnQ=", false)] // base64 but too short
    [InlineData("Production", "not base64!", false)]
    [InlineData("Development", null, true)]
    [InlineData("Testing", null, true)]
    public void VersionKey_RequiredOutsideDevAndTesting(string env, string? key, bool ok)
    {
        var e = new HostEnv(env);
        if (ok) APICenter.Api.Infrastructure.StartupChecks.RequireVersionKey(e, key);
        else Assert.Throws<InvalidOperationException>(() => APICenter.Api.Infrastructure.StartupChecks.RequireVersionKey(e, key));
    }

    private sealed class HostEnv(string name) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    // item 3: patched packages pinned centrally
    [Theory] // fails before the fix: 10.0.15 / not pinned (Bcl.Cryptography resolved 10.0.2)
    [InlineData("Microsoft.AspNetCore.Identity.EntityFrameworkCore")]
    [InlineData("Microsoft.Extensions.Identity.Core")]
    [InlineData("Microsoft.Bcl.Cryptography")]
    public void VulnerablePackages_ArePinnedToPatchedVersions(string id)
    {
        var props = File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot(), "Directory.Packages.props"));
        var m = Regex.Match(props, $@"Include=""{Regex.Escape(id)}"" Version=""([^""]+)""");
        Assert.True(m.Success, $"{id} is not pinned");
        Assert.True(Version.Parse(m.Groups[1].Value) >= new Version(10, 0, 16), $"{id} {m.Groups[1].Value}");
    }

    // item 5: canonical links for every system, declared by the module
    [Fact] // fails before the fix: attendtrack accepted "0123" and "ab-1" next to "123"/"AB-1"
    public void LinkIds_AreCanonicalForEverySystem()
    {
        Assert.True(SystemsEndpoints.LinkIdInvalid(AttendtrackModule.Definition, "0123"));
        Assert.True(SystemsEndpoints.LinkIdInvalid(AttendtrackModule.Definition, "ab-1"));
        Assert.True(SystemsEndpoints.LinkIdInvalid(AttendtrackModule.Definition, " AB-1"));
        Assert.False(SystemsEndpoints.LinkIdInvalid(AttendtrackModule.Definition, "123"));
        Assert.False(SystemsEndpoints.LinkIdInvalid(AttendtrackModule.Definition, "AB-1"));
        Assert.True(SystemsEndpoints.LinkIdInvalid(HrLaborModule.Definition, "AB-1"));   // integer system
        Assert.True(SystemsEndpoints.LinkIdInvalid(null, "0123"));                       // unknown module: default text rule
        Assert.Equal(["123", "0123", "00123"], LegacyIds.Variants("123").Take(3));
        Assert.Equal(["AB-1"], LegacyIds.Variants("ab-1"));
        Assert.Empty(LegacyIds.Variants(" "));
    }

    // item 6: time zones
    public sealed class Row
    {
        public int Id { get; set; }
        public DateTime Stamp { get; set; }                                   // MySQL timestamp (default)
        public DateTime? Stamp2 { get; set; }
        [System.ComponentModel.DataAnnotations.Schema.Column(TypeName = "datetime")] public DateTime Wall { get; set; }
    }

    private sealed class Ctx(DbContextOptions<Ctx> o) : DbContext(o)
    {
        protected override void OnModelCreating(ModelBuilder mb) { mb.Entity<Row>(); LegacyDb.Conventions(mb, TimeZoneInfo.FindSystemTimeZoneById("Asia/Manila")); }
    }

    [Fact] // fails before the fix: a timestamp column was shifted by the module zone although a '+00:00' session returns UTC
    public void Timestamp_IsUtcAsRead_DatetimeUsesTheAppZone()
    {
        using var c = new Ctx(new DbContextOptionsBuilder<Ctx>().UseMySQL(W1.FakeCs).Options);
        var et = c.Model.FindEntityType(typeof(Row))!;
        var at8 = new DateTime(2026, 1, 5, 8, 0, 0);
        var ts = (DateTime)et.FindProperty(nameof(Row.Stamp))!.GetValueConverter()!.ConvertFromProvider(at8)!;
        Assert.Equal((at8, DateTimeKind.Utc), (ts, ts.Kind));
        var ts2 = (DateTime)et.FindProperty(nameof(Row.Stamp2))!.GetValueConverter()!.ConvertToProvider(new DateTime(2026, 1, 5, 8, 0, 0, DateTimeKind.Utc))!;
        Assert.Equal(at8, ts2); // a UTC parameter goes out unshifted (token expiry compare against UtcNow)
        var wall = (DateTime)et.FindProperty(nameof(Row.Wall))!.GetValueConverter()!.ConvertFromProvider(at8)!;
        Assert.Equal(new DateTime(2026, 1, 5, 0, 0, 0), wall); // Manila 08:00 = 00:00 UTC
    }

    [Fact]
    public void Toyo_OnlyScheduleDateIsDatetime_TokenExpiryIsTimestamp()
    {
        using var c = new ToyoDb(new DbContextOptionsBuilder<ToyoDb>().UseMySQL(W1.FakeCs).Options);
        var dt = c.Model.GetEntityTypes().SelectMany(e => e.GetProperties()).Where(p => p.GetColumnType() == "datetime").Select(p => $"{p.DeclaringType.ClrType.Name}.{p.Name}");
        Assert.Equal(["ApplicantPipeline.ScheduleDate"], dt);
        var exp = c.Model.FindEntityType(typeof(PersonnelApprovalTokens))!.FindProperty(nameof(PersonnelApprovalTokens.ExpiresAt))!.GetValueConverter()!;
        var now = new DateTime(2026, 1, 5, 8, 0, 0, DateTimeKind.Utc);
        Assert.Equal(now, (DateTime)exp.ConvertToProvider(now)!);
    }

    [Fact] // fails before the fix: no session time zone was set
    public void LegacyContexts_SetTheSessionZoneToUtc()
    {
        var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:HrLabor"] = W1.FakeCs }).Build();
        var s = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        LegacyDb.Add<HrLaborDb>(s, cfg, "HrLabor");
        using var sp = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(s);
        using var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(sp);
        var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<HrLaborDb>(scope.ServiceProvider);
        var core = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions>(db)
            .FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()!;
        Assert.Contains(UtcSessionInterceptor.Instance, core.Interceptors!);
        Assert.Equal("SET time_zone = '+00:00'", UtcSessionInterceptor.Sql);
    }

    // item 7: inbox reads filtered in SQL and bounded
    [Fact] // fails before the fix: forms were read as the 2000 newest pending rows (LIMIT) and the ids filtered in C#; batches compared employee_id exactly
    // wave1-fix2: the read is now filtered by the caller's ids AND capped (AttendtrackApprovalSource.CandidateCap, logged when hit)
    public async Task Attendtrack_FiltersByTheCallersIdVariantsInSql_NoWindow()
    {
        var fake = new FakeLegacy();
        using var ctx = new AttendtrackDb(fake.Options<AttendtrackDb>());
        await new AttendtrackApprovalSource(ctx).ListPendingAsync(new ApprovalQuery(null, 0, 10, "123"), default);
        var forms = fake.Commands.Single(c => c.Sql.Contains("FROM `request_forms`", StringComparison.Ordinal));
        Assert.Contains("`checked_by_employee_id` IN", forms.Sql);
        Assert.Contains("`approved_by_employee_id` IN", forms.Sql);
        Assert.Contains("request_form_checkers", forms.Sql);
        Assert.Contains("0123", forms.Params);
        var users = fake.Commands.Single(c => c.Sql.Contains("FROM `users`", StringComparison.Ordinal));
        Assert.Contains("`employee_id` IN", users.Sql);
        Assert.Contains("0123", users.Params);
    }

    [Fact] // fails before the fix: users.company_id was scanned once per flow (4x) and token/disposition/offer reads had no bound
    public async Task Toyo_CompanyIdOncePerCall_AndEveryFlowReadIsBounded()
    {
        var fake = new FakeLegacy { Answer = sql => sql.Contains("FROM `users`", StringComparison.Ordinal) ? FakeLegacy.One(7) : sql.Contains("FROM `hr_staff`", StringComparison.Ordinal) ? FakeLegacy.One(9) : new() };
        using var ctx = new ToyoDb(fake.Options<ToyoDb>());
        await new ToyoApprovalSource(ctx).ListPendingAsync(new ApprovalQuery(null, 0, 10, "45"), default);
        Assert.Single(fake.Commands, c => c.Sql.Contains("`company_id`", StringComparison.Ordinal));
        foreach (var t in new[] { "personnel_approval_tokens", "employee_transfer_approval_tokens", "job_offers" })
        {
            var cmd = fake.Commands.Single(c => c.Sql.Contains($"FROM `{t}`", StringComparison.Ordinal));
            Assert.Contains("LIMIT", cmd.Sql);
            Assert.Contains(" IN ", cmd.Sql);
        }
        var mine = fake.Commands.First(c => c.Sql.Contains("FROM `disposition_approvers`", StringComparison.Ordinal));
        Assert.Contains("LIMIT", mine.Sql);
        Assert.Matches("`user_id` (IN|=) ", mine.Sql); // one staff id: EF sends = instead of IN
    }

    // item 8: generic disciplinary title without :sensitive
    [Fact] // fails before the fix: the title was "{case type} {case number}" for every caller
    public void HrLabor_Title_IsGenericWithoutSensitive()
    {
        Assert.Equal("Disciplinary case", HrLaborApprovalSource.Title("Written Warning", "C-0042", sensitive: false));
        Assert.Equal("Written Warning C-0042", HrLaborApprovalSource.Title("Written Warning", "C-0042", sensitive: true));
        using var ctx = new HrLaborDb(new DbContextOptionsBuilder<HrLaborDb>().UseMySQL(W1.FakeCs).Options);
        HrLaborApprovalSource Src(params string[] scopes)
        {
            var http = new DefaultHttpContext();
            http.SetCaller(new CallerContext(Guid.NewGuid(), "c", scopes.ToHashSet(), "", "1", []));
            return new HrLaborApprovalSource(ctx, new HttpContextAccessor { HttpContext = http });
        }
        Assert.False(Src("hr-labor:approve").Sensitive);
        Assert.True(Src("hr-labor:approve", "hr-labor:sensitive").Sensitive);
        Assert.False(new HrLaborApprovalSource(ctx, new HttpContextAccessor { HttpContext = null }).Sensitive); // no caller: no scope (the accessor is AsyncLocal: clear it)
    }

    // items 10 and 11: OpenAPI notes
    [Fact]
    public void OpenApi_DocumentsCaseApprovalsNaming_AndInboxWithoutRead()
    {
        var app = WebApplication.CreateBuilder().Build();
        var g = app.MapGroup("/api/v1/hr-labor");
        HrLaborModule.Definition.Map(g);
        ApprovalEndpoints.Map(g, HrLaborModule.Code);
        var eps = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        string? Desc(string route) => eps.First(e => e.RoutePattern.RawText!.Contains(route, StringComparison.Ordinal)).Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IEndpointDescriptionMetadata>()?.Description;
        Assert.Contains("table `approvals`", Desc("/case_approvals")!);
        Assert.Contains("hr-labor:read is not needed", Desc("/api/v1/hr-labor/approvals")!);
    }
}
