using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Tests.Integration;

/// <summary>wave1-fix2 regressions that need the Identity DB (SQL Server). Legacy MySQL stays an unreachable placeholder.</summary>
[Trait("Category", "Integration")]
public class Wave1Fix2IntegrationTests(IdentityFixture f) : IClassFixture<IdentityFixture>
{
    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    private Task<HttpResponseMessage> Refresh(string refreshToken) => f.Factory.CreateClient().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["grant_type"] = "refresh_token", ["client_id"] = IdentityFixture.AppClient, ["refresh_token"] = refreshToken }));

    private async Task<string[]> OutboxRecipients(string template)
    {
        await using var scope = f.Factory.Services.CreateAsyncScope();
        var enc = scope.ServiceProvider.GetRequiredService<IEncryptionService>();
        var rows = await scope.ServiceProvider.GetRequiredService<IdentityDb>().EmailOutbox.AsNoTracking().Where(e => e.Template == template).ToListAsync();
        return [.. rows.Select(r => enc.Decrypt(r.ToEnc, PiiContext.Of("EmailOutbox", "ToEnc", r.Id)))];
    }

    // 1 + 2: D4 per user, with the two-admin grant
    [NeedsIdentityDbFact] // fails before the fix: any user could get sample:read (and :approve without a link) from a client that holds it
    public async Task ReadScope_NeedsATwoAdminEntitlement_AndARevokeCountsOnTheNextRequestAndRefresh()
    {
        await f.EnsureSampleSystem();
        var u = await f.NewUser("F2-READ");
        var admin = await f.AdminHttp();

        var noGrant = await f.Token(IdentityFixture.AppClient, "F2-READ", IdentityFixture.Password, "sample:read");
        Assert.Equal(HttpStatusCode.BadRequest, noGrant.StatusCode);
        Assert.Equal("invalid_scope", Str(await noGrant.Body(), "error"));
        Assert.Contains(await f.Audit(a => a.UserId == u.Id && a.Action == "login"), a => a.Result == "denied_scope" && a.Fields == "sample:read");
        Assert.Equal("invalid_scope", Str(await (await f.Token(IdentityFixture.AppClient, "F2-READ", IdentityFixture.Password, "sample:approve")).Body(), "error")); // no link

        Assert.Equal((HttpStatusCode)422, (await admin.PostAsJsonAsync("/api/v1/admin/scope-grants", new { userId = u.Id, scope = "sample:approve" })).StatusCode);
        var req = await admin.PostAsJsonAsync("/api/v1/admin/scope-grants", new { userId = u.Id, scope = "sample:read" });
        Assert.Equal(HttpStatusCode.Accepted, req.StatusCode);
        var body = await req.Body();
        var approvalId = body.GetProperty("approvalId").GetGuid();
        var grantId = body.GetProperty("grant").GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Token(IdentityFixture.AppClient, "F2-READ", IdentityFixture.Password, "sample:read")).StatusCode); // pending: not live
        Assert.Contains("admin-002@corp.example", await OutboxRecipients("admin-approval-pending"));                                                       // the other admin is told
        Assert.DoesNotContain("admin-001@corp.example", await OutboxRecipients("admin-approval-pending"));
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync($"/api/v1/admin/pending-actions/{approvalId}/approve", null)).StatusCode);          // no self-approval
        Assert.Equal(HttpStatusCode.OK, (await (await f.Admin2Http()).PostAsync($"/api/v1/admin/pending-actions/{approvalId}/approve", null)).StatusCode);

        var pair = await f.Login(IdentityFixture.AppClient, "F2-READ", "sample:read");
        await f.Link(admin, u.Id, "L-F2-READ");
        var http = f.Factory.Bearer(Str(pair, "access_token"));
        Assert.NotEqual(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/sample/items")).StatusCode); // scope check passed (the sample DB is down: 503)

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/admin/scope-grants/{grantId}")).StatusCode); // revoke: one admin
        var after = await http.GetAsync("/api/v1/sample/items");
        Assert.Equal(HttpStatusCode.Forbidden, after.StatusCode); // same access token, next request
        Assert.Equal("missing_scope", Str(await after.Body(), "code"));
        var refresh = await Refresh(Str(pair, "refresh_token"));
        Assert.Equal(HttpStatusCode.BadRequest, refresh.StatusCode);
        Assert.Equal("invalid_scope", Str(await refresh.Body(), "error"));
    }

    [NeedsIdentityDbFact]
    public async Task ScopeGrant_ToSelf_IsRefused()
    {
        var admin = await f.AdminHttp();
        await using var scope = f.Factory.Services.CreateAsyncScope();
        var me = (await scope.ServiceProvider.GetRequiredService<IdentityDb>().Users.SingleAsync(x => x.NormalizedUserName == IdentityFixture.AdminCompanyId)).Id;
        Assert.Equal((HttpStatusCode)422, (await admin.PostAsJsonAsync("/api/v1/admin/scope-grants", new { userId = me, scope = "hr-labor:read" })).StatusCode);
    }

    [NeedsIdentityDbFact] // fails before the fix: one admin could put hr-labor:read/:sensitive on a client at once
    public async Task ClientReadOrSensitive_OnAPiiSystem_WaitsForASecondAdmin_RemovalDoesNot()
    {
        var admin = await f.AdminHttp();
        var created = await admin.PostAsJsonAsync("/api/v1/admin/clients", new
        {
            clientId = "f2-hr-app", displayName = "HR app", confidential = false,
            grantTypes = new[] { "password", "refresh_token" }, scopes = new[] { "hr-labor:read", "hr-labor:approve" },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var c = await created.Body();
        Assert.Equal(["hr-labor:approve"], c.GetProperty("scopes").EnumerateArray().Select(x => x.GetString()).ToArray());
        var approvalId = c.GetProperty("pendingApprovalId").GetGuid();
        async Task<string?[]> Scopes() => [.. (await (await admin.GetAsync("/api/v1/admin/clients/f2-hr-app")).Body()).GetProperty("scopes").EnumerateArray().Select(x => x.GetString())];
        Assert.DoesNotContain("hr-labor:read", await Scopes());

        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync($"/api/v1/admin/pending-actions/{approvalId}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await (await f.Admin2Http()).PostAsync($"/api/v1/admin/pending-actions/{approvalId}/approve", null)).StatusCode);
        Assert.Contains("hr-labor:read", await Scopes());

        var add = await admin.PatchAsJsonAsync("/api/v1/admin/clients/f2-hr-app", new { scopes = new[] { "hr-labor:read", "hr-labor:approve", "hr-labor:sensitive" } });
        Assert.Equal(HttpStatusCode.Accepted, add.StatusCode);
        Assert.DoesNotContain("hr-labor:sensitive", await Scopes());
        Assert.Contains(await f.Audit(a => a.RecordId == "f2-hr-app" && a.Result == "success"), a => a.Fields!.Contains("pending"));

        var remove = await admin.PatchAsJsonAsync("/api/v1/admin/clients/f2-hr-app", new { scopes = new[] { "hr-labor:approve" } });
        Assert.Equal(HttpStatusCode.OK, remove.StatusCode); // narrowing is one admin
        Assert.DoesNotContain("hr-labor:read", await Scopes());
    }

    // 10. one SET per request, not per query
    private sealed class CountOpens : DbConnectionInterceptor
    {
        public int Opened;
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Opened++;
        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default) { Opened++; return Task.CompletedTask; }
    }

    private sealed class Ctx(DbContextOptions<Ctx> o) : DbContext(o);

    private sealed class ThreeFlows(DbContext db) : FlowApprovalSource
    {
        public override string SystemCode => "x";
        public override IReadOnlyList<string> ApprovalTypes { get; } = ["a", "b", "c"];
        protected override DbContext Db => db;
        private async Task<List<ApprovalItem>> Q(string me, CancellationToken ct) { await db.Database.SqlQueryRaw<int>("SELECT 1 AS [Value]").ToListAsync(ct); return []; }
        protected override IEnumerable<(string Prefix, string[] Types, Func<string, CancellationToken, Task<List<ApprovalItem>>> Load)> Flows =>
            [("a:", ["a"], Q), ("b:", ["b"], Q), ("c:", ["c"], Q)];
    }

    [NeedsIdentityDbFact] // fails before the fix: EF opened (and the interceptor ran SET time_zone) once per query: 3 here
    public async Task MultiQueryInbox_OpensTheConnectionOnce_AndClosesIt()
    {
        var count = new CountOpens();
        await using var db = new Ctx(new DbContextOptionsBuilder<Ctx>().UseSqlServer(Env.Identity).AddInterceptors(count).Options);
        await new ThreeFlows(db).ListPendingAsync(new ApprovalQuery(null, 0, 10, "7"), default);
        Assert.Equal(1, count.Opened);
        Assert.Equal(System.Data.ConnectionState.Closed, db.Database.GetDbConnection().State); // never returned to the pool holding a connection
    }
}
