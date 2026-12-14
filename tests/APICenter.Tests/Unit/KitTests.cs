using APICenter.Api.Infrastructure;
using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace APICenter.Tests.Unit;

public class CompanyIdRuleTests
{
    private const string P = AuthOptions.DefaultCompanyIdPattern;

    [Theory]
    [InlineData("ABC-12345", true)]
    [InlineData("abc", true)]
    [InlineData("ab", false)]
    [InlineData("has space", false)]
    [InlineData("a@b.example", false)]
    [InlineData("ABC-123\n", false)]   // $ would accept a trailing newline
    [InlineData("", false)]
    public void IsValid(string value, bool expected) => Assert.Equal(expected, CompanyIdRule.IsValid(value, P));

    [Fact]
    public void TooLongForTheColumn_IsInvalidEvenIfPatternAllowsIt() =>
        Assert.False(CompanyIdRule.IsValid(new string('a', 33), "^[a-z]+$"));

    [Theory]
    [InlineData("ABC-12345", "ABC-12345")]
    [InlineData("  ABC-12345  ", "ABC-12345")]
    public void AttemptedCompanyId_StoredWhenItMatchesThePattern(string raw, string stored) =>
        Assert.Equal(stored, CompanyIdRule.ForAudit(raw, P));

    [Theory]
    [InlineData("my p@ssw0rd pasted by mistake!")]   // looks like a password: must not reach the audit log
    [InlineData("Tr0ub4dor&3 correct horse")]
    [InlineData("")]
    [InlineData(null)]
    public void AttemptedCompanyId_NullWhenItDoesNotMatch(string? raw) => Assert.Null(CompanyIdRule.ForAudit(raw, P));

    [Fact]
    public void ConfiguredPatternIsUsed() => Assert.True(CompanyIdRule.IsValid("EMP12345", "^EMP[0-9]{5}$") && !CompanyIdRule.IsValid("ABC-12345", "^EMP[0-9]{5}$"));
}

public class PagingTests
{
    [Fact]
    public void Defaults() => Assert.Equal(new PageQuery(1, 25), PageQuery.Parse(null, null, 100));

    [Fact]
    public void MaxIsAllowed_AboveMaxIs422()
    {
        Assert.Equal(100, PageQuery.Parse("1", "100", 100).PageSize);
        var e = Assert.Throws<ApiProblem>(() => PageQuery.Parse("1", "101", 100));
        Assert.Equal(422, e.Status);
        Assert.Contains("pageSize", e.Errors!.Keys);
    }

    [Theory]
    [InlineData("0", "10")]
    [InlineData("-1", "10")]
    [InlineData("x", "10")]
    [InlineData("1", "0")]
    [InlineData("1", "abc")]
    public void BadNumbers_Give422WithFieldErrors(string page, string size) =>
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => PageQuery.Parse(page, size, 100)).Status);

    [Fact]
    public void Skip() => Assert.Equal(50, new PageQuery(3, 25).Skip);

    private static readonly string[] Allowed = ["name", "created"];

    [Fact]
    public void SortParsing_AscDescAndAllowlist()
    {
        var t = Sorting.Parse("name,-created", Allowed);
        Assert.Equal([new SortTerm("name", false), new SortTerm("created", true)], t);
        Assert.Empty(Sorting.Parse(null, Allowed));
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => Sorting.Parse("password", Allowed)).Status);
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => Sorting.Parse("name;drop table", Allowed)).Status);
    }

    private sealed record Row(int Id, string Name);

    [Fact]
    public void SortApply_UsesAllowlistAndStableDefaultKey()
    {
        var rows = new[] { new Row(1, "b"), new Row(2, "a"), new Row(3, "b") }.AsQueryable();
        var map = new Dictionary<string, System.Linq.Expressions.Expression<Func<Row, object>>> { ["name"] = r => r.Name };
        Assert.Equal([2, 1, 3], Sorting.Apply(rows, "name", map, r => r.Id).Select(r => r.Id));
        Assert.Equal([1, 3, 2], Sorting.Apply(rows, "-name", map, r => r.Id).Select(r => r.Id));
        Assert.Equal([1, 2, 3], Sorting.Apply(rows, null, map, r => r.Id).Select(r => r.Id));
    }
}

public class RowVersionTests
{
    [Fact]
    public void SameValues_SameVersion_AnyChange_DifferentVersion()
    {
        var a = RowVersion.Compute(1, "name", 5, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null);
        Assert.Equal(a, RowVersion.Compute(1, "name", 5, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null));
        Assert.NotEqual(a, RowVersion.Compute(1, "name", 4, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null));
        Assert.NotEqual(a, RowVersion.Compute(1, "name", 5, new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc), null));
    }

    [Fact]
    public void NullEmptyAndBoundaries_AreDistinct()
    {
        Assert.NotEqual(RowVersion.Compute((object?)null), RowVersion.Compute(""));
        Assert.NotEqual(RowVersion.Compute("ab", "c"), RowVersion.Compute("a", "bc"));
        Assert.NotEqual(RowVersion.Compute(true), RowVersion.Compute(false));
    }

    [Fact]
    public void IsUrlSafeBase64()
    {
        var v = RowVersion.Compute("x");
        Assert.DoesNotContain('+', v); Assert.DoesNotContain('/', v); Assert.DoesNotContain('=', v);
    }

    [Fact]
    public void LegacyUpdate_WithinTheSameSecond_StillChangesTheVersion()
    {
        // updated_at has 1 s resolution: a second write in the same second must still be detected via the other columns
        var t = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.NotEqual(RowVersion.Compute(1, 10, t), RowVersion.Compute(1, 9, t));
    }

    [Fact]
    public void Check_MismatchIs409StaleVersion_MatchPasses()
    {
        var current = RowVersion.Compute(1, "x");
        RowVersion.Check(current, current);
        foreach (var bad in new string?[] { null, "", "AAAA", RowVersion.Compute(1, "y") })
        {
            var e = Assert.Throws<ApiProblem>(() => RowVersion.Check(current, bad));
            Assert.Equal((409, ProblemCodes.StaleVersion), (e.Status, e.Code));
        }
    }
}

public class ProblemMappingTests
{
    [Theory]
    [InlineData(1205, 409, ProblemCodes.StaleVersion)]
    [InlineData(1213, 409, ProblemCodes.StaleVersion)]
    [InlineData(1062, 409, ProblemCodes.Duplicate)]
    [InlineData(1042, 503, ProblemCodes.ModuleUnavailable)]
    [InlineData(2003, 503, ProblemCodes.ModuleUnavailable)]
    [InlineData(2013, 503, ProblemCodes.ModuleUnavailable)]
    [InlineData(1064, 500, ProblemCodes.InternalError)]
    [InlineData(1146, 500, ProblemCodes.InternalError)]
    public void MySqlErrorNumbers(int number, int status, string code)
    {
        var p = ApiProblem.FromMySql(number);
        Assert.Equal((status, code), (p.Status, p.Code));
    }

    [Fact]
    public void Unavailable_CarriesRetryAfter() => Assert.Equal(30, ApiProblem.FromMySql(2003).RetryAfterSeconds);

    [Fact]
    public void ApiProblem_PassesThrough_WithFieldErrors()
    {
        var i = ProblemMapping.Map(ApiProblem.Invalid("email", "invalid"));
        Assert.Equal(422, i.Status);
        Assert.Equal(["invalid"], i.Errors!["email"]);
    }

    [Fact]
    public void ConcurrencyException_Is409() =>
        Assert.Equal((409, ProblemCodes.StaleVersion), (ProblemMapping.Map(new DbUpdateConcurrencyException()).Status, ProblemMapping.Map(new DbUpdateConcurrencyException()).Code));

    [Fact]
    public void Timeout_Is503()
    {
        var i = ProblemMapping.Map(new TimeoutException("Connect Timeout expired for server=10.0.0.5"));
        Assert.Equal((503, ProblemCodes.ModuleUnavailable, 30), (i.Status, i.Code, i.RetryAfter));
    }

    [Fact]
    public void UnknownException_Is500_AndTheMessageIsNotCarried()
    {
        var i = ProblemMapping.Map(new InvalidOperationException("Duplicate entry 'ana@corp.example' for key 'email'"));
        Assert.Equal((500, ProblemCodes.InternalError), (i.Status, i.Code));
        Assert.DoesNotContain("ana@", System.Text.Json.JsonSerializer.Serialize(i));
    }

    [Fact]
    public void BadRequest_KeepsItsStatus() =>
        Assert.Equal(413, ProblemMapping.Map(new BadHttpRequestException("too big", 413)).Status);

    [Theory]
    [InlineData(401, ProblemCodes.Unauthorized)]
    [InlineData(403, ProblemCodes.Forbidden)]
    [InlineData(404, ProblemCodes.NotFound)]
    [InlineData(429, ProblemCodes.RateLimited)]
    public void BareStatusCodes(int status, string code) => Assert.Equal(code, ProblemMapping.CodeFor(status));
}

public class ModuleResilienceTests
{
    [Fact]
    public async Task BreakerOpens_AfterRepeatedOutages_ThenReturns503WithoutCallingTheDb()
    {
        var r = new ModuleResilience("sample", minimumThroughput: 5);
        var calls = 0;
        for (var i = 0; i < 5; i++)
        {
            var e = await Assert.ThrowsAsync<ApiProblem>(() => r.RunAsync<int>(_ => { calls++; throw new TimeoutException(); }, default));
            Assert.Equal(503, e.Status);
        }
        var open = await Assert.ThrowsAsync<ApiProblem>(() => r.RunAsync<int>(_ => { calls++; return ValueTask.FromResult(1); }, default));
        Assert.Equal((503, ProblemCodes.ModuleUnavailable), (open.Status, open.Code));
        Assert.Equal(5, calls);
        Assert.Equal("Open", r.BreakerState);
    }

    [Fact]
    public async Task BusinessErrors_DoNotTripTheBreaker()
    {
        var r = new ModuleResilience("sample", minimumThroughput: 5);
        for (var i = 0; i < 20; i++)
            await Assert.ThrowsAsync<ApiProblem>(() => r.RunAsync<int>(_ => throw ApiProblem.NotFound(), default));
        Assert.Equal("Closed", r.BreakerState);
        Assert.Equal(7, await r.RunAsync(_ => ValueTask.FromResult(7), default));
    }

    [Fact]
    public void Transient_OnlyForOutages()
    {
        Assert.True(MySqlFailures.IsTransient(new TimeoutException()));
        Assert.True(MySqlFailures.IsTransient(new InvalidOperationException("x", new IOException())));
        Assert.False(MySqlFailures.IsTransient(ApiProblem.NotFound()));
        Assert.False(MySqlFailures.IsTransient(new InvalidOperationException()));
    }

    [Fact]
    public void Registry_ReturnsOneBreakerPerModule()
    {
        var reg = new ModuleResilienceRegistry();
        Assert.Same(reg.For("a"), reg.For("a"));
        Assert.NotSame(reg.For("a"), reg.For("b"));
    }
}

public class ApprovalRulesTests
{
    private static ApprovalItem Item(string status = ApprovalStatus.Pending, string requester = "R-1", string type = "leave") =>
        new("sample", "7", type, "t", requester, null, DateTime.UtcNow, status, null, RowVersion.Compute(7, status), "");

    private static CallerContext Caller(string? legacy = "A-1", params string[] types) =>
        new(Guid.NewGuid(), "client", new HashSet<string>(), "sample", legacy, types);

    private static ApprovalDecision Decision(ApprovalItem i) => new(true, i.Version, null, null);

    [Fact]
    public void Allowed_WhenRightMatchesAndPendingAndFresh()
    {
        var i = Item();
        ApprovalRules.Check(i, Caller("A-1", "leave"), Decision(i));
        ApprovalRules.Check(i, Caller("A-1", "*"), Decision(i));
    }

    [Fact]
    public void NoRightForTheType_Is403()
    {
        var i = Item();
        Assert.Equal(403, Assert.Throws<ApiProblem>(() => ApprovalRules.Check(i, Caller("A-1", "expense"), Decision(i))).Status);
        Assert.Equal(403, Assert.Throws<ApiProblem>(() => ApprovalRules.Check(i, Caller("A-1"), Decision(i))).Status);
    }

    [Fact]
    public void NoLegacyLink_Is403()
    {
        var i = Item();
        Assert.Equal(403, Assert.Throws<ApiProblem>(() => ApprovalRules.Check(i, Caller(null, "*"), Decision(i))).Status);
    }

    [Fact]
    public void SelfApproval_Is403()
    {
        var i = Item(requester: "A-1");
        Assert.Equal(403, Assert.Throws<ApiProblem>(() => ApprovalRules.Check(i, Caller("A-1", "*"), Decision(i))).Status);
    }

    [Fact]
    public void AlreadyDecided_Is409WithCurrentStatus()
    {
        var i = Item(ApprovalStatus.Approved);
        var e = Assert.Throws<ApiProblem>(() => ApprovalRules.Check(i, Caller("A-1", "*"), Decision(i)));
        Assert.Equal((409, ProblemCodes.AlreadyDecided, "status=approved"), (e.Status, e.Code, e.Detail));
    }

    [Fact]
    public void StaleVersion_Is409()
    {
        var i = Item();
        var e = Assert.Throws<ApiProblem>(() => ApprovalRules.Check(i, Caller("A-1", "*"), new ApprovalDecision(true, "old", null, null)));
        Assert.Equal((409, ProblemCodes.StaleVersion), (e.Status, e.Code));
    }

    [Fact]
    public void UnauthorizedCallerDoesNotLearnTheStatus()
    {
        var decided = Item(ApprovalStatus.Approved);
        Assert.Equal(403, Assert.Throws<ApiProblem>(() => ApprovalRules.Check(decided, Caller("A-1", "expense"), Decision(decided))).Status);
    }

    [Fact]
    public void WithSelf_BuildsThePerSystemUrl() => Assert.Equal("/api/v1/sample/approvals/7", ApprovalRules.WithSelf(Item()).Self);
}

public class LegacyTimeTests
{
    private static readonly TimeZoneInfo Manila = TimeZoneInfo.FindSystemTimeZoneById("Asia/Manila");

    [Fact]
    public void LegacyLocalTime_IsConvertedToUtcAndBack()
    {
        var local = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Unspecified);
        var utc = LegacyTime.ToUtc(local, Manila);
        Assert.Equal(new DateTime(2026, 3, 1, 0, 0, 0), utc);
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
        Assert.Equal(local, LegacyTime.ToLocal(utc, Manila));
    }

    [Fact]
    public void ZeroDate_IsLeftAlone() => Assert.Equal(DateTime.MinValue, LegacyTime.ToUtc(DateTime.MinValue, Manila));
}
