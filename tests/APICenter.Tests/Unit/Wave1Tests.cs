using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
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
using Microsoft.Extensions.Primitives;

namespace APICenter.Tests.Unit;

internal static class W1
{
    public const string FakeCs = "Server=127.0.0.1;Port=1;Database=none;User ID=none;Password=none";

    public static readonly (string Db, string Ns, Assembly Asm, Func<DbContext> Make)[] Modules =
    [
        ("attendtrack", "APICenter.Modules.Attendtrack", typeof(AttendtrackModule).Assembly, () => new AttendtrackDb(new DbContextOptionsBuilder<AttendtrackDb>().UseMySQL(FakeCs).Options)),
        ("hr-labor", "APICenter.Modules.HrLabor", typeof(AttendtrackModule).Assembly, () => new HrLaborDb(new DbContextOptionsBuilder<HrLaborDb>().UseMySQL(FakeCs).Options)),
        ("toyo_recruitment", "APICenter.Modules.ToyoRecruitment", typeof(AttendtrackModule).Assembly, () => new ToyoDb(new DbContextOptionsBuilder<ToyoDb>().UseMySQL(FakeCs).Options)),
    ];

    public static IEnumerable<Type> Entities(string ns, Assembly asm) => asm.GetTypes().Where(t => t.Namespace == ns && t.IsDefined(typeof(TableAttribute), false));

    /// <summary>table -> granted columns, from the owner-facing grant template (the single source of truth for column-level grants).</summary>
    public static Dictionary<(string Db, string Table), HashSet<string>> Grants()
    {
        var text = string.Join('\n', File.ReadAllLines(Path.Combine(ArchitectureTests.RepoRoot(), "deploy", "sql", "mysql-grants.wave1.template.sql")).Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal)));
        return Regex.Matches(text, @"GRANT SELECT \(([^)]*)\)\s*ON `([^`]+)`\.`([^`]+)`")
            .ToDictionary(m => (m.Groups[2].Value, m.Groups[3].Value), m => Regex.Matches(m.Groups[1].Value, "`([^`]+)`").Select(c => c.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    public static IQueryCollection Q(params (string K, string V)[] kv) => new QueryCollection(kv.ToDictionary(x => x.K, x => new StringValues(x.V)));
}

public class Wave1ModelTests
{
    private static readonly Regex Forbidden = new(@"(token|signature|password|otp|_path$|filepath|ip_address|user_agent|tin_no|sss_no|mid_no|philhealth|scan_|secret)", RegexOptions.IgnoreCase);

    [Fact]
    public void EveryMappedColumn_IsGranted_AndNoG_X_ColumnExists()
    {
        var grants = W1.Grants();
        var problems = new List<string>();
        foreach (var (db, ns, asm, make) in W1.Modules)
        {
            using var ctx = make();
            foreach (var et in ctx.Model.GetEntityTypes())
            {
                var table = et.GetTableName()!;
                if (!grants.TryGetValue((db, table), out var cols)) { problems.Add($"{db}.{table}: no grant"); continue; }
                if (et.FindPrimaryKey() is null) problems.Add($"{db}.{table}: no primary key");
                foreach (var p in et.GetProperties())
                {
                    var col = p.GetColumnName()!;
                    if (!cols.Contains(col)) problems.Add($"{db}.{table}.{col}: mapped but not granted");
                    if (Forbidden.IsMatch(col) && !col.EndsWith("_signed", StringComparison.Ordinal) && col is not ("receiver_signature" or "signed_by_employee_id" or "signed_by_user_id" or "signed_on_behalf" or "signed_at" or "requested_by_signed_at" or "checked_by_signed_at" or "approved_by_signed_at" or "approver_employee_id"))
                        problems.Add($"{db}.{table}.{col}: looks like a G/X column");
                }
            }
        }
        Assert.Empty(problems);
    }

    [Fact]
    public void Wave1ColumnsAbsent_ByName()
    {
        foreach (var (_, ns, asm, _) in W1.Modules)
            foreach (var t in W1.Entities(ns, asm))
                foreach (var p in t.GetProperties())
                    Assert.DoesNotContain(p.Name, new[] { "TinNo", "SssNo", "MidNo", "PhilhealthNo", "Token", "BatchToken", "RequesterToken", "SignatureData", "FilePath", "PdfPath", "IpAddress", "UserAgent", "Signature", "ProfilePicture" });
    }

    [Fact]
    public void ResourceCounts_AreTheSpecified_9_19_26()
    {
        var counts = new[] { AttendtrackModule.Definition, HrLaborModule.Definition, ToyoRecruitmentModule.Definition }
            .Select(d => (d.Code, Routes(d).Count(r => !r.Contains("{id:long}")))).ToArray();
        Assert.Equal([("attendtrack", 9), ("hr-labor", 19), ("toyo_recruitment", 26)], counts);
    }

    [Fact]
    public void Routes_AreGetOnly_AndIdsAreLong()
    {
        foreach (var d in new[] { AttendtrackModule.Definition, HrLaborModule.Definition, ToyoRecruitmentModule.Definition })
        {
            var eps = Endpoints(d);
            Assert.All(eps, e => Assert.Equal(["GET"], e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods));
            Assert.All(eps.Where(e => e.RoutePattern.RawText!.Contains("{id")), e => Assert.EndsWith("/{id:long}", e.RoutePattern.RawText));
            Assert.Equal(eps.Count / 2, eps.Count(e => e.RoutePattern.RawText!.EndsWith("/{id:long}", StringComparison.Ordinal))); // one list + one by-id per resource
        }
    }

    [Fact]
    public void SoftDeleteFilters_ExistWhereTheColumnExists()
    {
        foreach (var (_, _, _, make) in W1.Modules)
        {
            using var ctx = make();
            foreach (var et in ctx.Model.GetEntityTypes())
            {
                var has = new[] { "Removed", "IsTest", "DeletedAt" }.Any(n => et.ClrType.GetProperty(n) is not null);
                Assert.Equal(has, et.GetDeclaredQueryFilters().Any());
            }
        }
    }

    [Fact]
    public void ReadSql_NeverSelectsStar_NorTokenOrSignatureColumns()
    {
        using var ctx = new AttendtrackDb(new DbContextOptionsBuilder<AttendtrackDb>().UseMySQL(W1.FakeCs).Options);
        var sql = ctx.Set<RequestForms>().ToQueryString();
        Assert.DoesNotContain("*", sql);
        Assert.DoesNotContain("signature", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ip_address", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("deleted_at", sql);     // soft delete is in the query
        using var toyo = new ToyoDb(new DbContextOptionsBuilder<ToyoDb>().UseMySQL(W1.FakeCs).Options);
        var t = toyo.Set<PersonnelRequests>().ToQueryString();
        Assert.Contains("is_test", t);
        Assert.DoesNotContain("requester_token", t);
    }

    [Fact]
    public void ReadOnly_NoLockingSql_InTheModules()
    {
        var root = Path.Combine(ArchitectureTests.RepoRoot(), "src", "APICenter.Modules");
        foreach (var dir in new[] { "Attendtrack", "HrLabor", "ToyoRecruitment" })
            foreach (var f in Directory.EnumerateFiles(Path.Combine(root, dir), "*.cs"))
            {
                var text = File.ReadAllText(f);
                Assert.DoesNotContain("FOR UPDATE", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("ExecuteSql", text);
                Assert.DoesNotContain("SaveChanges", text);
            }
    }

    private static List<RouteEndpoint> Endpoints(ModuleDefinition d)
    {
        var app = WebApplication.CreateBuilder().Build();
        d.Map(app.MapGroup("/" + d.Code));
        return [.. ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()];
    }

    private static List<string> Routes(ModuleDefinition d) => [.. Endpoints(d).Select(e => e.RoutePattern.RawText!)];
}

public class Wave1ProjectionTests
{
    [Fact]
    public void WithoutSensitive_NoSField_AppearsInAnyDto_AndWithIt_TheyDo()
    {
        foreach (var (_, ns, asm, _) in W1.Modules)
            foreach (var t in W1.Entities(ns, asm))
            {
                var sNames = t.GetProperties().Where(p => p.IsDefined(typeof(SAttribute))).Select(p => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(p.Name)).ToList();
                var proj = typeof(Projector<>).MakeGenericType(t).GetMethod("Project")!;
                var entity = Activator.CreateInstance(t)!;
                var plain = (Dictionary<string, object?>)proj.Invoke(null, [entity, false])!;
                var full = (Dictionary<string, object?>)proj.Invoke(null, [entity, true])!;
                Assert.All(sNames, n => { Assert.DoesNotContain(n, plain.Keys); Assert.Contains(n, full.Keys); });
                Assert.Contains("version", plain.Keys);
            }
    }

    [Fact]
    public void BasicProfile_PersonalAndSensitive_AreSplitByScope()
    {
        var e = new BasicProfile { LastName = "Cruz", BirthDate = "1990-02-03", Age = "35", PlaceOfBirth = "X", CivilStatus = "single" };
        var plain = Projector<BasicProfile>.Project(e, false);
        Assert.Equal("Cruz", plain["lastName"]);
        foreach (var k in new[] { "birthDate", "age", "placeOfBirth", "civilStatus", "motherName" }) Assert.DoesNotContain(k, plain.Keys);
        var full = Projector<BasicProfile>.Project(e, true);
        Assert.Equal(new DateOnly(1990, 2, 3), full["birthDate"]);
        Assert.False(full.ContainsKey("tinNo") || full.ContainsKey("sssNo") || full.ContainsKey("midNo") || full.ContainsKey("philhealthNo")); // G: never, even with :sensitive
    }

    [Theory]
    [InlineData("2024-03-05", 2024, 3, 5)]
    [InlineData("3/5/2024", 2024, 3, 5)]
    [InlineData("05-Mar-2024", 2024, 3, 5)]
    [InlineData("45356", 2024, 3, 5)] // Excel serial
    public void LooseDate_Parses(string raw, int y, int m, int d) => Assert.Equal(new DateOnly(y, m, d), Projector<BasicProfile>.ParseLooseDate(raw));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0000-00-00")]
    [InlineData("not a date")]
    public void LooseDate_UnparseableIsNull_AndBlankStringsBecomeNull(string raw)
    {
        var dto = Projector<BasicProfile>.Project(new BasicProfile { DateHired = raw }, true);
        Assert.Null(dto["dateHired"]);
    }

    [Fact]
    public void Json_ValidIsAValue_InvalidIsRawString_EnumsPassThrough()
    {
        var ok = Projector<RequestForms>.Project(new RequestForms { RequestType = "[\"a\"]" }, false);
        Assert.IsType<System.Text.Json.JsonElement>(ok["requestType"]);
        var bad = Projector<RequestForms>.Project(new RequestForms { RequestType = "{not json" }, false);
        Assert.Equal("{not json", bad["requestType"]);
        var status = Projector<AttendanceRecords>.Project(new AttendanceRecords { Status = "leave_with_pay" }, false);
        Assert.Equal("leave_with_pay", status["status"]);
        var level = Projector<Approvals>.Project(new Approvals { CaseType = "No Penalty" }, true); // value with a space
        Assert.Equal("No Penalty", level["caseType"]);
    }

    [Fact]
    public void Bool_And_StateByte_KeepTheirMeaning()
    {
        var a = Projector<Approvals>.Project(new Approvals { LevelIndicator = 2 }, true);
        Assert.Equal((byte)2, a["levelIndicator"]);  // a state, not a flag
        var s = Projector<Schedules>.Project(new Schedules { RestDay = true }, false);
        Assert.Equal(true, s["restDay"]);
    }

    [Fact]
    public void Timestamps_AreUtc_ZeroDateIsNull_DateOnlyIsUntouched()
    {
        var dto = Projector<EmployeeProfiles>.Project(new EmployeeProfiles { CreatedAt = new DateTime(2026, 1, 5, 3, 0, 0, DateTimeKind.Unspecified), DateHired = new DateOnly(2026, 1, 5), UpdatedAt = DateTime.MinValue }, false);
        Assert.Equal(DateTimeKind.Utc, ((DateTime)dto["createdAt"]!).Kind);
        Assert.Equal(new DateOnly(2026, 1, 5), dto["dateHired"]);
        Assert.Null(dto["updatedAt"]);
    }
}

public class Wave1DateOnlyRegressionTests
{
    public sealed class Row
    {
        public int Id { get; set; }
        [Column(TypeName = "date")] public DateTime Hired { get; set; }
        [Column(TypeName = "datetime")] public DateTime Stamp { get; set; }
        public DateOnly Born { get; set; }
        public DateOnly? Born2 { get; set; }
    }

    private sealed class Ctx(DbContextOptions<Ctx> o) : DbContext(o)
    {
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Row>();
            LegacyDb.Conventions(mb, TimeZoneInfo.FindSystemTimeZoneById("Asia/Manila"));
        }
    }

    private static Microsoft.EntityFrameworkCore.Metadata.IProperty P(string n)
    {
        using var c = new Ctx(new DbContextOptionsBuilder<Ctx>().UseMySQL(W1.FakeCs).Options);
        return c.Model.FindEntityType(typeof(Row))!.FindProperty(n)!;
    }

    [Fact] // fails before the Kit fix: a `date` column mapped as DateTime was shifted by the zone offset (a day off)
    public void DateColumn_GetsNoZoneConverter() => Assert.Null(P(nameof(Row.Hired)).GetValueConverter());

    [Fact]
    public void DateOnly_GetsNoZoneConverter()
    {
        Assert.Null(P(nameof(Row.Born)).GetValueConverter());
        Assert.Null(P(nameof(Row.Born2)).GetValueConverter());
    }

    [Fact]
    public void DateTimeColumn_StillConvertsLocalToUtc()
    {
        var conv = P(nameof(Row.Stamp)).GetValueConverter()!;
        var utc = (DateTime)conv.ConvertFromProvider(new DateTime(2026, 1, 5, 8, 0, 0))!;
        Assert.Equal(new DateTime(2026, 1, 5, 0, 0, 0), utc); // Manila 08:00 = UTC 00:00
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
    }
}

public class Wave1PendingPredicateTests
{
    private static AttendtrackApprovalSource.FormRow Form(string status, string? checkedBy = null, string? decision = null, bool skipped = false, string? approvedBy = null) =>
        new(1, "overtime", status, "REF", null, 1, null, null, null, 0, checkedBy, decision, skipped, approvedBy);

    [Fact]
    public void Attendtrack_StageA_CheckerWhoHasNotDecided()
    {
        Assert.True(AttendtrackApprovalSource.IsMyTurn(Form("pending_checked", "00123"), [], "123"));       // leading zeros ignored
        Assert.False(AttendtrackApprovalSource.IsMyTurn(Form("pending_checked", "999"), [], "123"));
        Assert.False(AttendtrackApprovalSource.IsMyTurn(Form("pending_checked", "123", skipped: true), [], "123"));
        Assert.False(AttendtrackApprovalSource.IsMyTurn(Form("pending_checked", "123", decision: "rejected"), [], "123"));
    }

    [Fact]
    public void Attendtrack_StageB_OnlyTheFirstUndecidedExtraChecker()
    {
        var f = Form("pending_checked", "1", "approved");
        AttendtrackApprovalSource.CheckerRow[] rows = [new(1, 1, "A-1", "approved"), new(1, 2, "B-2", null), new(1, 3, "C-3", null)];
        Assert.True(AttendtrackApprovalSource.IsMyTurn(f, rows, "b-2"));   // case-insensitive, like the legacy collation
        Assert.False(AttendtrackApprovalSource.IsMyTurn(f, rows, "C-3"));  // not their turn yet (sequential)
        Assert.False(AttendtrackApprovalSource.IsMyTurn(f, rows, "A-1"));  // already decided
    }

    [Fact]
    public void Attendtrack_StageC_ApproverOnlyWhenPendingApproved_AndOtherStatusesNever()
    {
        Assert.True(AttendtrackApprovalSource.IsMyTurn(Form("pending_approved", approvedBy: "77"), [], "77"));
        Assert.False(AttendtrackApprovalSource.IsMyTurn(Form("pending_checked", approvedBy: "77"), [], "77")); // approver does not see it before their turn
        Assert.False(AttendtrackApprovalSource.IsMyTurn(Form("approved", approvedBy: "77"), [], "77"));
        Assert.False(AttendtrackApprovalSource.IsMyTurn(Form("pending_approved", approvedBy: ""), [], ""));  // empty id never matches
    }

    [Fact]
    public void Attendtrack_BatchRoles_AreTheFourApproverRoles() =>
        Assert.Equal(["hr_admin", "hr_admin_head", "hr_admin_staff", "top_management"], AttendtrackApprovalSource.BatchRoles);

    [Fact]
    public void HrLabor_PendingForTheNamedApproverOnly_NotDone()
    {
        var rows = new[]
        {
            new Approvals { Id = 1, Username = 100, Status = "pending", Level = "checked_by" },
            new Approvals { Id = 2, Username = 100, Status = "pending", Level = "done" },       // awaiting final PDF
            new Approvals { Id = 3, Username = 100, Status = "complete", Level = "done" },
            new Approvals { Id = 4, Username = 200, Status = "pending", Level = "prepared_by" }, // someone else's turn
            new Approvals { Id = 5, Username = 100, Status = "returned", Level = "prepared_by" },
        }.AsQueryable();
        Assert.Equal([1], rows.Where(HrLaborApprovalSource.MyTurn(100)).Select(a => a.Id).ToArray());
        using var ctx = new HrLaborDb(new DbContextOptionsBuilder<HrLaborDb>().UseMySQL(W1.FakeCs).Options);
        var sql = ctx.Set<Approvals>().Where(HrLaborApprovalSource.MyTurn(100)).ToQueryString();
        Assert.Contains("`username`", sql);
        Assert.DoesNotContain("file_path", sql);
        Assert.DoesNotContain("pdf_path", sql);
    }

    [Fact]
    public async Task HrLabor_ItemTitle_IsTypeAndNumberOnly_AndIdMustBeCanonical()
    {
        Assert.True(LegacyIds.TryInt("123", out _));
        Assert.False(LegacyIds.TryInt("0123", out _));
        Assert.False(LegacyIds.TryInt(" 123", out _));
        Assert.False(LegacyIds.TryInt("12a", out _));
        using var ctx = new HrLaborDb(new DbContextOptionsBuilder<HrLaborDb>().UseMySQL(W1.FakeCs).Options);
        var src = new HrLaborApprovalSource(ctx, new HttpContextAccessor());
        Assert.Empty((await src.ListPendingAsync(new ApprovalQuery(null, 0, 10, null), default)).Items);   // not linked: no DB call, no items
        Assert.Empty((await src.ListPendingAsync(new ApprovalQuery(null, 0, 10, "0123"), default)).Items); // non-canonical id: nothing, no DB call
    }

    [Fact]
    public void Toyo_Token_NeedsStepEqualToCurrentStep_AndPendingApprovalParent()
    {
        ToyoApprovalSource.Token[] toks = [new(10, 2, "0045"), new(11, 1, "45"), new(12, 3, "99")];
        ToyoApprovalSource.Parent[] parents = [new(10, "pending_approval", 2), new(11, "pending_approval", 2), new(12, "pending_approval", 3)];
        Assert.Equal([10L], ToyoApprovalSource.TokensMyTurn(toks, parents, "45"));          // 11 is not at its step; 12 belongs to someone else
        Assert.Empty(ToyoApprovalSource.TokensMyTurn(toks, [new(10, "pending_hr_check", 2)], "45")); // HR gate: nobody's inbox
        Assert.Empty(ToyoApprovalSource.TokensMyTurn([new(10, 2, "")], parents, ""));       // empty approver id never matches
    }

    [Fact]
    public void Toyo_Disposition_OnlyTheLowestPendingRole_AndMatchedThroughStaffIds()
    {
        ToyoApprovalSource.Approver[] pending = [new(1, 500, 7, 1), new(2, 500, 8, 2), new(3, 501, 8, 1)];
        var staff8 = new HashSet<long> { 8 };
        Assert.Equal([3L], ToyoApprovalSource.DispositionMyTurn(pending, staff8).Select(a => a.Id).ToArray()); // 8 is second in 500, first in 501
        Assert.Empty(ToyoApprovalSource.DispositionMyTurn(pending, new HashSet<long> { 99 }));
        Assert.Equal([1L], ToyoApprovalSource.DispositionMyTurn(pending, new HashSet<long> { 7 }).Select(a => a.Id).ToArray());
    }

    [Fact]
    public void Toyo_JobOffer_StepApprover_ReviewerFirst()
    {
        var me = new HashSet<long> { 5 };
        Assert.True(ToyoApprovalSource.OfferMyTurn(new(1, "pending_management", 5, null, null, null, null), me));
        Assert.False(ToyoApprovalSource.OfferMyTurn(new(1, "pending_management", 6, null, null, null, null), me));
        Assert.False(ToyoApprovalSource.OfferMyTurn(new(1, "pending_fm", 5, null, null, null, null), me));            // wrong step column
        Assert.True(ToyoApprovalSource.OfferMyTurn(new(1, "pending_ceo", null, null, 5, null, null), me));
        Assert.False(ToyoApprovalSource.OfferMyTurn(new(1, "pending_ceo", null, null, 5, 9, null), me));              // reviewer has not reviewed yet
        Assert.True(ToyoApprovalSource.OfferMyTurn(new(1, "pending_ceo", null, null, 9, 5, null), me));               // reviewer's own view
        Assert.True(ToyoApprovalSource.OfferMyTurn(new(1, "pending_ceo", null, null, 5, 9, DateTime.UtcNow), me));    // reviewed: approver goes
        Assert.False(ToyoApprovalSource.OfferMyTurn(new(1, "approved", 5, 5, 5, null, null), me));
    }

    [Fact]
    public async Task Toyo_NotLinkedOrBadId_ReturnsNothingWithoutADbCall()
    {
        using var ctx = new ToyoDb(new DbContextOptionsBuilder<ToyoDb>().UseMySQL(W1.FakeCs).Options);
        var src = new ToyoApprovalSource(ctx);
        Assert.Empty((await src.ListPendingAsync(new ApprovalQuery(null, 0, 10, null), default)).Items);
        Assert.Null(await src.GetAsync("pr:1", null, null, default));
        var e = await Assert.ThrowsAsync<ApiProblem>(() => src.DecideAsync("pr:1", new(true, "v", null, null), new CallerContext(null, "c", new HashSet<string>(), "toyo_recruitment", "1", []), default));
        Assert.Equal(405, e.Status);
    }

    [Fact]
    public void LinkIds_NumericSystemsRejectLeadingZeros_AttendtrackKeepsText()
    {
        Assert.True(SystemsEndpoints.LinkIdInvalid(HrLaborModule.Definition, "0123"));
        Assert.True(SystemsEndpoints.LinkIdInvalid(ToyoRecruitmentModule.Definition, "12 "));
        Assert.False(SystemsEndpoints.LinkIdInvalid(ToyoRecruitmentModule.Definition, "123"));
        Assert.False(SystemsEndpoints.LinkIdInvalid(AttendtrackModule.Definition, "AB-0123"));
    }
}

public class Wave1ReadSpecTests
{
    public sealed class Item { public long Id { get; set; } public string Name { get; set; } = ""; public long UserId { get; set; } public DateOnly? Day { get; set; } public int Rank { get; set; } }

    private static readonly Item[] Data =
    [
        new() { Id = 1, Name = "ann", UserId = 7, Day = new DateOnly(2026, 1, 1), Rank = 2 },
        new() { Id = 2, Name = "anna", UserId = 7, Day = new DateOnly(2026, 2, 1), Rank = 1 },
        new() { Id = 3, Name = "bob", UserId = 8, Day = new DateOnly(2026, 3, 1), Rank = 1 },
    ];

    private static ReadSpec<Item> Spec() => new("items", filters: "userId=UserId name~Name from>=Day@userId to<=Day@userId", sorts: "Rank Day@userId Id", order: "-Id");

    private static long[] Run(params (string K, string V)[] q) => Spec().Build(Data.AsQueryable(), W1.Q(q)).Select(i => i.Id).ToArray();

    [Fact]
    public void Defaults_UseDeclaredOrder_KeyLast() => Assert.Equal([3L, 2L, 1L], Run());

    [Fact]
    public void AllowedFilters_Apply()
    {
        Assert.Equal([2L, 1L], Run(("userId", "7")));
        Assert.Equal([2L, 1L], Run(("name", "an")));
        Assert.Equal([2L], Run(("userId", "7"), ("from", "2026-01-15"), ("to", "2026-03-01")));
    }

    [Theory]
    [InlineData("password")]
    [InlineData("removed")]
    [InlineData("UserId.Id")]
    public void UnknownFilter_Is422_NotIgnored(string name)
    {
        var e = Assert.Throws<ApiProblem>(() => Run((name, "1")));
        Assert.Equal(422, e.Status);
    }

    [Fact]
    public void FilterThatNeedsAnother_Is422_Alone()
    {
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => Run(("from", "2026-01-01"))).Status);
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => Run(("sort", "day"))).Status);
        Assert.Equal([1L, 2L], Run(("userId", "7"), ("sort", "day")));
    }

    [Theory]
    [InlineData("userId", "abc")]
    [InlineData("userId", "")]
    public void BadValue_Is422(string k, string v) => Assert.Equal(422, Assert.Throws<ApiProblem>(() => Run((k, v))).Status);

    [Fact]
    public void BadDate_Is422() => Assert.Equal(422, Assert.Throws<ApiProblem>(() => Run(("userId", "7"), ("from", "5/5/2026"))).Status);

    [Fact]
    public void Sort_OnlyAllowList_AndStableKey()
    {
        Assert.Equal([2L, 3L, 1L], Run(("sort", "rank")).ToArray());
        Assert.Equal([1L, 2L, 3L], Run(("sort", "-rank")));
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => Run(("sort", "name"))).Status);
    }

    [Fact]
    public void Require_AtLeastOneOfTheListedFilters()
    {
        var spec = new ReadSpec<Item>("items", filters: "userId=UserId", require: "userId");
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => spec.Build(Data.AsQueryable(), W1.Q())).Status);
        Assert.Equal(2, spec.Build(Data.AsQueryable(), W1.Q(("userId", "7"))).Count());
    }

    [Fact]
    public void ById_UsesTheKeyType_IntKeyRefusesBigIds()
    {
        Assert.Equal([2L], Spec().ById(Data.AsQueryable(), 2).Select(i => i.Id).ToArray());
        Assert.Empty(Spec().ById(Data.AsQueryable(), long.MaxValue));
        var intKey = new ReadSpec<IntKey>("k");
        Assert.Empty(intKey.ById(new[] { new IntKey { Id = 1 } }.AsQueryable(), 4_294_967_297)); // would wrap to 1 with a cast
    }

    public sealed class IntKey { public int Id { get; set; } }

    [Fact]
    public void Paging_RejectsBadPageAndOversizedPageSize()
    {
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => PageQuery.Parse("0", "10", 100)).Status);
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => PageQuery.Parse("1", "101", 100)).Status);
        Assert.Equal(new PageQuery(3, 20), PageQuery.Parse("3", "20", 100));
    }

    [Fact]
    public void RealSpecs_AllReferenceExistingProperties_AndHaveNoFilterOnVarcharDates()
    {
        // building the module routes constructs every spec: a bad property name throws here instead of at startup
        foreach (var d in new[] { AttendtrackModule.Definition, HrLaborModule.Definition, ToyoRecruitmentModule.Definition })
            d.Map(WebApplication.CreateBuilder().Build().MapGroup("/x"));
        var src = File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot(), "src", "APICenter.Modules", "HrLabor", "HrLaborModule.cs"));
        foreach (var banned in new[] { "BirthDate", "DateHired", "RegularizationDate", "EndOfContract", "SeparationDate", "Age" })
            Assert.DoesNotContain($"={banned} ", src + " "); // never filtered
    }
}

public class Wave1FlowSourceTests
{
    private sealed class Fake : FlowApprovalSource
    {
        public override string SystemCode => "fake";
        public override IReadOnlyList<string> ApprovalTypes { get; } = ["a", "b"];
        public int Calls;
        protected override IEnumerable<(string Prefix, string[] Types, Func<string, CancellationToken, Task<List<ApprovalItem>>> Load)> Flows =>
        [
            ("a", ["a"], (me, _) => { Calls++; return Task.FromResult(new List<ApprovalItem> { Item("a1", "a", me, 1), Item("a2", "a", me, 3) }); }),
            ("b", ["b"], (me, _) => { Calls++; return Task.FromResult(new List<ApprovalItem> { Item("b1", "b", me, 2) }); }),
        ];
        private static ApprovalItem Item(string id, string type, string me, int day) =>
            new("fake", id, type, "t", me, null, new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc), "pending", null, "v", "");
    }

    [Fact]
    public async Task NotLinked_NoFlowRuns_AndNothingIsReturned()
    {
        var f = new Fake();
        Assert.Empty((await f.ListPendingAsync(new ApprovalQuery(null, 0, 10, null), default)).Items);
        Assert.Equal(0, f.Calls);
        Assert.Null(await f.GetAsync("a1", null, null, default));
    }

    [Fact]
    public async Task NewestFirst_Paged_TypeFilterSkipsFlows()
    {
        var f = new Fake();
        var all = await f.ListPendingAsync(new ApprovalQuery(null, 0, 2, "7"), default);
        Assert.Equal(["a2", "b1"], all.Items.Select(i => i.Id).ToArray());
        Assert.Equal(3, all.Total);
        Assert.Equal(["a1"], (await f.ListPendingAsync(new ApprovalQuery(null, 2, 2, "7"), default)).Items.Select(i => i.Id).ToArray());
        f.Calls = 0;
        var onlyB = await f.ListPendingAsync(new ApprovalQuery(["b"], 0, 10, "7"), default);
        Assert.Equal(["b1"], onlyB.Items.Select(i => i.Id).ToArray());
        Assert.Equal(1, f.Calls);
    }

    [Fact]
    public async Task Decide_IsRefused_405()
    {
        var e = await Assert.ThrowsAsync<ApiProblem>(() => new Fake().DecideAsync("a1", new(true, "v", null, null), new CallerContext(null, "c", new HashSet<string>(), "fake", "7", ["*"]), default));
        Assert.Equal(405, e.Status);
    }
}
