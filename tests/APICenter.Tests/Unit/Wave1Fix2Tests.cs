using System.Data;
using System.Security.Claims;
using APICenter.Api.Auth;
using APICenter.Identity;
using APICenter.Modules.Attendtrack;
using APICenter.Modules.Kit;
using APICenter.Modules.ToyoRecruitment;
using APICenter.Tests.Modules.Sample;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using MySql.Data.MySqlClient;

namespace APICenter.Tests.Unit;

/// <summary>Regression tests for wave1-step10 (red team) and wave1-step11 (performance) findings: wave1-fix2.</summary>
public class Wave1Fix2Tests
{
    // 1. D4 per user (the token endpoint and the per-request filter are covered end to end in Wave1Fix2IntegrationTests)
    [Fact]
    public void Entitlements_ReadAndSensitiveNeedAGrant_ApproveNeedsALink()
    {
        HashSet<string> none = [], granted = ["hr-labor:read"], linked = ["hr-labor"];
        Assert.Equal(["hr-labor:read", "hr-labor:sensitive"], ScopeEntitlements.Denied(["hr-labor:read", "hr-labor:sensitive"], RoleNames.User, none, linked));
        Assert.Equal(["hr-labor:sensitive"], ScopeEntitlements.Denied(["hr-labor:read", "hr-labor:sensitive"], RoleNames.User, granted, linked));
        Assert.Equal(["hr-labor:approve"], ScopeEntitlements.Denied(["hr-labor:approve"], RoleNames.Approver, granted, none));
        Assert.Empty(ScopeEntitlements.Denied(["hr-labor:approve", "offline_access"], RoleNames.User, none, linked));
        Assert.Equal([ApiAuth.AdminScope], ScopeEntitlements.Denied([ApiAuth.AdminScope], RoleNames.Approver, granted, linked));
        Assert.Empty(ScopeEntitlements.Denied([ApiAuth.AdminScope], RoleNames.SystemAdmin, none, none));
    }

    // 4. rate-limit partition
    private static ClaimsPrincipal Token(string kind, string sub, string client) =>
        new(new ClaimsIdentity([new(HttpContextKit.TokenKindClaim, kind), new("sub", sub), new("client_id", client)], "t"));

    [Fact] // fails before the fix: every user of one client shared the partition "c:{client_id}"
    public void RateLimit_UserTokens_ArePartitionedPerUserAndClient_ClientTokensPerClient()
    {
        var a = ApiAuth.ClientKey(Token(HttpContextKit.UserKind, Guid.NewGuid().ToString(), "hr-app"), "10.0.0.1");
        var b = ApiAuth.ClientKey(Token(HttpContextKit.UserKind, Guid.NewGuid().ToString(), "hr-app"), "10.0.0.1");
        Assert.NotEqual(a, b);
        Assert.EndsWith(":hr-app", a);
        Assert.Equal("c:batch-job", ApiAuth.ClientKey(Token(HttpContextKit.ClientKind, "batch-job", "batch-job"), "10.0.0.1"));
        Assert.Equal("c:10.0.0.1", ApiAuth.ClientKey(new ClaimsPrincipal(new ClaimsIdentity()), "10.0.0.1"));
    }

    // 3. attendtrack duplicate users rows
    private static DataTable UsersRows(params (long Id, string Emp, string Role)[] rows)
    {
        var t = new DataTable();
        t.Columns.Add("id", typeof(long)); t.Columns.Add("employee_id", typeof(string)); t.Columns.Add("role", typeof(string));
        foreach (var r in rows) t.Rows.Add(r.Id, r.Emp, r.Role);
        return t;
    }

    [Fact] // fails before the fix: "123" and "0123" were two rows and the first one's role was used
    public async Task Attendtrack_TwoUsersRowsForOneCaller_Is409MappingError()
    {
        var fake = new FakeLegacy { Answer = sql => sql.Contains("FROM `users`", StringComparison.Ordinal) ? UsersRows((1, "0123", "hr_admin"), (2, "123", "employee")) : new() };
        using var ctx = new AttendtrackDb(fake.Options<AttendtrackDb>());
        var e = await Assert.ThrowsAsync<ApiProblem>(() => new AttendtrackApprovalSource(ctx).ListPendingAsync(new ApprovalQuery(["schedule_batch"], 0, 10, "123"), default));
        Assert.Equal(409, e.Status);
        Assert.Equal(ProblemCodes.MappingError, e.Code);

        var one = new FakeLegacy { Answer = sql => sql.Contains("FROM `users`", StringComparison.Ordinal) ? UsersRows((1, "0123", "employee")) : new() };
        using var ctx2 = new AttendtrackDb(one.Options<AttendtrackDb>());
        Assert.Empty((await new AttendtrackApprovalSource(ctx2).ListPendingAsync(new ApprovalQuery(["schedule_batch"], 0, 10, "123"), default)).Items);
    }

    // 6. attendtrack candidate cap
    private sealed class ListLogger<T> : ILogger<T>
    {
        public readonly List<LogLevel> Levels = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    private static DataTable Forms(int n)
    {
        var t = new DataTable();
        foreach (var (name, type) in new (string, Type)[] { ("id", typeof(long)), ("form_type", typeof(string)), ("status", typeof(string)), ("reference", typeof(string)), ("request_number", typeof(string)),
            ("filed_by", typeof(long)), ("submitted_at", typeof(DateTime)), ("created_at", typeof(DateTime)), ("updated_at", typeof(DateTime)), ("revision_count", typeof(long)),
            ("checked_by_employee_id", typeof(string)), ("checked_by_decision", typeof(string)), ("checked_by_skipped", typeof(bool)), ("approved_by_employee_id", typeof(string)) })
            t.Columns.Add(name, type);
        for (var i = 0; i < n; i++) t.Rows.Add((long)i + 1, "overtime", "pending_approved", "R", DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, 0L, DBNull.Value, DBNull.Value, false, "999");
        return t;
    }

    [Fact] // fails before the fix: the candidate read had no LIMIT, and hitting a bound was silent
    public async Task Attendtrack_CandidateForms_AreCappedInSql_AndTheCapIsLogged()
    {
        var fake = new FakeLegacy { Answer = sql => sql.Contains("FROM `request_forms`", StringComparison.Ordinal) ? Forms(AttendtrackApprovalSource.CandidateCap) : new() };
        using var ctx = new AttendtrackDb(fake.Options<AttendtrackDb>());
        var log = new ListLogger<AttendtrackApprovalSource>();
        await new AttendtrackApprovalSource(ctx, log).ListPendingAsync(new ApprovalQuery(["overtime"], 0, 10, "123"), default);
        var forms = fake.Commands.Single(c => c.Sql.Contains("FROM `request_forms`", StringComparison.Ordinal));
        Assert.Contains("LIMIT", forms.Sql);
        Assert.Contains(AttendtrackApprovalSource.CandidateCap, forms.Params.OfType<int>());
        Assert.Contains(LogLevel.Warning, log.Levels);

        var below = new FakeLegacy { Answer = sql => sql.Contains("FROM `request_forms`", StringComparison.Ordinal) ? Forms(3) : new() };
        using var ctx2 = new AttendtrackDb(below.Options<AttendtrackDb>());
        var quiet = new ListLogger<AttendtrackApprovalSource>();
        await new AttendtrackApprovalSource(ctx2, quiet).ListPendingAsync(new ApprovalQuery(["overtime"], 0, 10, "123"), default);
        Assert.DoesNotContain(LogLevel.Warning, quiet.Levels);
    }

    // 9. id prefix routing
    [Fact] // fails before the fix: GET /approvals/{id} ran every toyo flow (tokens x2, dispositions, offers) to find one item
    public async Task Toyo_GetById_RunsOnlyTheFlowOfTheIdPrefix()
    {
        var fake = new FakeLegacy { Answer = sql => sql.Contains("FROM `users`", StringComparison.Ordinal) ? FakeLegacy.One(7) : sql.Contains("FROM `hr_staff`", StringComparison.Ordinal) ? FakeLegacy.One(9) : new() };
        using var ctx = new ToyoDb(fake.Options<ToyoDb>());
        Assert.Null(await new ToyoApprovalSource(ctx).GetAsync("jo:5", "45", null, default));
        Assert.Single(fake.Commands, c => c.Sql.Contains("FROM `job_offers`", StringComparison.Ordinal));
        foreach (var t in new[] { "personnel_approval_tokens", "employee_transfer_approval_tokens", "disposition_approvers" })
            Assert.DoesNotContain(fake.Commands, c => c.Sql.Contains($"FROM `{t}`", StringComparison.Ordinal));
        fake.Commands.Clear();
        Assert.Null(await new ToyoApprovalSource(ctx).GetAsync("zz:5", "45", null, default)); // unknown prefix: no query at all
        Assert.Empty(fake.Commands);
    }

    // 5. GET /approvals/{id}: 404 for a type the caller has no right to
    private sealed class TwoTypes : FlowApprovalSource
    {
        public override string SystemCode => "fake";
        public override IReadOnlyList<string> ApprovalTypes { get; } = ["a", "b"];
        public int Calls;
        protected override IEnumerable<(string Prefix, string[] Types, Func<string, CancellationToken, Task<List<ApprovalItem>>> Load)> Flows =>
        [
            ("a:", ["a"], (me, _) => { Calls++; return Task.FromResult(new List<ApprovalItem> { new("fake", "a:1", "a", "t", "x", null, DateTime.UnixEpoch, "pending", null, "v", "") }); }),
            ("b:", ["b"], (me, _) => { Calls++; return Task.FromResult(new List<ApprovalItem> { new("fake", "b:1", "b", "t", "x", null, DateTime.UnixEpoch, "pending", null, "v", "") }); }),
        ];
    }

    [Fact] // fails before the fix: an item of another type was 403 (it exists) instead of 404
    public async Task ApprovalById_OtherType_Is404_OwnType_Is200()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var src = new TwoTypes();
        builder.Services.AddSingleton<IApprovalSource>(src);
        await using var app = builder.Build();
        app.Use(async (ctx, next) => { try { await next(); } catch (ApiProblem p) { ctx.Response.StatusCode = p.Status; } });
        var g = app.MapGroup("/fake").AddEndpointFilter(async (c, n) =>
        {
            c.HttpContext.SetCaller(new CallerContext(Guid.NewGuid(), "app", new HashSet<string> { "fake:approve" }, "fake", "7", ["a"]));
            return await n(c);
        });
        ApprovalEndpoints.Map(g, "fake");
        await app.StartAsync();
        var http = app.GetTestClient();
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync("/fake/approvals/b:1")).StatusCode);
        Assert.Equal(0, src.Calls); // the "b" flow is not the caller's type: not even read
        Assert.Equal(System.Net.HttpStatusCode.OK, (await http.GetAsync("/fake/approvals/a:1")).StatusCode);
        Assert.Equal(1, src.Calls);
    }

    // 7. paging
    [Fact] // fails before the fix: MaxSkip was 1,000,000
    public void Paging_OffsetAbove10000_Is422()
    {
        Assert.Equal(10_000, PageQuery.Parse("101", "100", 100).Skip);
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => PageQuery.Parse("102", "100", 100)).Status);
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => PageQuery.Parse("402", "25", 100)).Status);
    }

    [Fact] // fails before the fix: every full page ran COUNT(*), there was no way to skip it
    public async Task Paging_CountFalse_SkipsTheCount_DefaultKeepsIt()
    {
        Assert.False(PageQuery.Parse(new QueryCollection(new Dictionary<string, StringValues> { ["count"] = "false" }), 100).Count);
        Assert.True(PageQuery.Parse(new QueryCollection(), 100).Count);
        Assert.Equal(422, Assert.Throws<ApiProblem>(() => PageQuery.Parse(new QueryCollection(new Dictionary<string, StringValues> { ["count"] = "maybe" }), 100)).Status);
        new ReadSpec<SampleItem>("items").Build(new List<SampleItem>().AsQueryable(), new QueryCollection(new Dictionary<string, StringValues> { ["count"] = "false" })); // not an unknown filter

        var fake = new FakeLegacy { Answer = sql => sql.Contains("COUNT", StringComparison.OrdinalIgnoreCase) ? FakeLegacy.One(42) : new() };
        using var db = new SampleDb(fake.Options<SampleDb>());
        var skipped = await PagedResult<SampleItem>.FromAsync(db.Items.OrderBy(i => i.Id), new PageQuery(2, 10, Count: false), default);
        Assert.Null(skipped.Total);
        Assert.DoesNotContain(fake.Commands, c => c.Sql.Contains("COUNT", StringComparison.OrdinalIgnoreCase));
        var counted = await PagedResult<SampleItem>.FromAsync(db.Items.OrderBy(i => i.Id), new PageQuery(2, 10), default);
        Assert.Equal(42, counted.Total);
    }

    // 8 and 12. version over visible fields, one read per property
    private sealed class Row
    {
        public long Id { get; set; }
        public string? Name { get; set; }
        [S] public decimal? Wage { get; set; }
        private int _n;
        public int Reads;
        public int N { get { Reads++; return _n; } set => _n = value; }
    }

    [Fact] // fails before the fix: the version hashed S columns too, so a caller without :sensitive saw S edits as version changes
    public void Version_WithoutSensitive_DoesNotChangeWhenOnlyAnSColumnChanges()
    {
        var before = new Row { Id = 1, Name = "A", Wage = 100m };
        var after = new Row { Id = 1, Name = "A", Wage = 250m };
        Assert.Equal(Projector<Row>.Project(before, false)["version"], Projector<Row>.Project(after, false)["version"]);
        Assert.NotEqual(Projector<Row>.Project(before, true)["version"], Projector<Row>.Project(after, true)["version"]);
        Assert.NotEqual(Projector<Row>.Project(before, false)["version"], Projector<Row>.Project(new Row { Id = 1, Name = "B", Wage = 100m }, false)["version"]);
        Assert.False(Projector<Row>.Project(before, false).ContainsKey("wage"));
    }

    [Fact] // fails before the fix: every property was read twice per row (once for the DTO, once for the version)
    public void Projection_ReadsEachPropertyOnce()
    {
        var r = new Row { Id = 1, N = 5 };
        Projector<Row>.Project(r, true);
        Assert.Equal(1, r.Reads);
    }

    // 11. pool settings in the templates
    [Fact] // fails before the fix: the templates had no pool minimum and no lifetime (cold connects after idle, server-side timeouts)
    public void ModuleConnectionStringTemplates_SetAPoolMinimum_AndALifetimeBelowWaitTimeout()
    {
        var lines = File.ReadAllLines(Path.Combine(ArchitectureTests.RepoRoot(), ".env.example"))
            .Where(l => l.StartsWith("ConnectionStrings__", StringComparison.Ordinal) && !l.StartsWith("ConnectionStrings__Identity", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, lines.Count);
        foreach (var l in lines)
        {
            var b = new MySqlConnectionStringBuilder(l[(l.IndexOf('=') + 1)..]);
            Assert.InRange(b.MinimumPoolSize, 2u, 5u);
            Assert.InRange(b.ConnectionLifeTime, 1u, 28_799u);
            Assert.Equal("<FROM_SECRET_STORE>", b.Password); // placeholder, never a value
        }
    }
}
