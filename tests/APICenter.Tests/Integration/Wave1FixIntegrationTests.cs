using System.Net;
using System.Net.Http.Json;
using APICenter.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Tests.Integration;

/// <summary>Wave 1 fix regressions that need the Identity DB only (the legacy MySQL servers stay unreachable placeholders).</summary>
[Trait("Category", "Integration")]
public class Wave1FixIntegrationTests(IdentityFixture f) : IClassFixture<IdentityFixture>
{
    private const string Sys = "hr-labor", Type = "disciplinary_case";

    private async Task<int> Grant(HttpClient admin, Guid userId)
    {
        var r = await admin.PostAsJsonAsync("/api/v1/admin/approver-rights", new { userId, system = Sys, approvalType = Type });
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        var body = await r.Body();
        Assert.Equal(HttpStatusCode.OK, (await (await f.Admin2Http()).PostAsync($"/api/v1/admin/pending-actions/{body.GetProperty("approvalId").GetGuid()}/approve", null)).StatusCode);
        return body.GetProperty("right").GetProperty("id").GetInt32();
    }

    private async Task<(bool Active, AdminApproval[] Pending)> Right(int id)
    {
        await using var scope = f.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        var r = await db.ApproverRights.AsNoTracking().SingleAsync(x => x.Id == id);
        return (r.IsActive, await db.AdminApprovals.AsNoTracking().Where(a => a.RightId == id && a.Status == AdminApprovalRules.Pending).ToArrayAsync());
    }

    [NeedsIdentityDbFact] // fails before the fix: one admin could re-point a link and the approver right stayed live
    public async Task ChangingLegacyId_SuspendsApproverRights_UntilASecondAdminApproves()
    {
        var admin = await f.AdminHttp();
        var u = await f.NewUser("W1F-MOVE", RoleNames.Approver);
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsJsonAsync($"/api/v1/admin/users/{u.Id}/systems/{Sys}", new { legacyUserId = "4100" })).StatusCode);
        var right = await Grant(admin, u.Id);
        Assert.True((await Right(right)).Active);

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/v1/admin/users/{u.Id}/systems/{Sys}", new { legacyUserId = "4100" })).StatusCode);
        Assert.True((await Right(right)).Active); // same id again: nothing to re-approve

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/v1/admin/users/{u.Id}/systems/{Sys}", new { legacyUserId = "4200" })).StatusCode);
        var (active, pending) = await Right(right);
        Assert.False(active);
        var p = Assert.Single(pending);
        Assert.Equal(AdminApprovalRules.GrantRight, p.Kind);
        Assert.Contains(await f.Audit(a => a.RecordId == $"{u.Id}/{Sys}" && a.Result == "success"), a => a.Fields!.Contains("approverRights"));

        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync($"/api/v1/admin/pending-actions/{p.Id}/approve", null)).StatusCode); // same admin
        Assert.Equal(HttpStatusCode.OK, (await (await f.Admin2Http()).PostAsync($"/api/v1/admin/pending-actions/{p.Id}/approve", null)).StatusCode);
        Assert.True((await Right(right)).Active);
    }

    [NeedsIdentityDbFact] // fails before the fix: attendtrack stored "0123" and "123" as two links (one inbox)
    public async Task Links_MustBeCanonical_ForEverySystem()
    {
        var admin = await f.AdminHttp();
        var u = await f.NewUser("W1F-CANON");
        foreach (var (sys, bad) in new[] { ("attendtrack", "0123"), ("attendtrack", "ab-1"), ("hr-labor", "0123"), ("toyo_recruitment", "12a") })
            Assert.Equal((HttpStatusCode)422, (await admin.PutAsJsonAsync($"/api/v1/admin/users/{u.Id}/systems/{sys}", new { legacyUserId = bad })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsJsonAsync($"/api/v1/admin/users/{u.Id}/systems/attendtrack", new { legacyUserId = "AB-1" })).StatusCode);
    }

    [NeedsIdentityDbFact] // D4: the inbox needs {system}:approve + link + right, never {system}:read
    public async Task Inbox_WorksWithApproveScope_WithoutReadScope()
    {
        var admin = await f.AdminHttp();
        var c = await admin.PostAsJsonAsync("/api/v1/admin/clients", new
        {
            clientId = "w1-inbox-only", displayName = "Inbox only", confidential = false,
            grantTypes = new[] { "password", "refresh_token" }, scopes = new[] { $"{Sys}:approve" },
        });
        Assert.Equal(HttpStatusCode.Created, c.StatusCode);
        var u = await f.NewUser("W1F-INBOX");
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsJsonAsync($"/api/v1/admin/users/{u.Id}/systems/{Sys}", new { legacyUserId = "4300" })).StatusCode);
        await Grant(admin, u.Id);
        var http = f.Factory.Bearer((await f.Login("w1-inbox-only", "W1F-INBOX", $"{Sys}:approve")).GetProperty("access_token").GetString()!);

        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync($"/api/v1/{Sys}/basic_profile")).StatusCode); // no :read
        var inbox = await http.GetAsync($"/api/v1/{Sys}/approvals");
        Assert.NotEqual(HttpStatusCode.Forbidden, inbox.StatusCode);   // the scope check passed; the placeholder legacy DB is down
        Assert.NotEqual(HttpStatusCode.Unauthorized, inbox.StatusCode);
        var agg = await http.GetAsync("/api/v1/approvals/pending");
        Assert.Equal(HttpStatusCode.OK, agg.StatusCode);
        Assert.Contains((await agg.Body()).GetProperty("unavailable").EnumerateArray(), e => e.GetString() == Sys); // the source was queried
    }
}

/// <summary>Item 9: the seed migration's Down removes only the rows its Up inserted (own throwaway database).</summary>
[Trait("Category", "Integration")]
public class Wave1SeedRollbackTests
{
    private const string Before = "20261127044641_AdminApprovals", Seed = "20261214000000_SeedWave1Systems";

    [NeedsIdentityDbFact] // fails before the fix: Down deleted by code/name, so an admin-created system and scope went too
    public async Task SeedDown_KeepsRowsAnAdminCreatedBeforeUp()
    {
        var name = "APICenter_Identity_Test_" + Guid.NewGuid().ToString("N");
        await Exec(Env.Identity!, $"CREATE DATABASE [{name}]");
        try
        {
            var cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(Env.Identity!) { InitialCatalog = name }.ConnectionString;
            await using var db = new IdentityDb(new DbContextOptionsBuilder<IdentityDb>().UseSqlServer(cs).Options);
            var m = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db);
            await m.MigrateAsync(Before);
            await db.Database.ExecuteSqlRawAsync("INSERT INTO [Systems] ([Code], [Name], [IsActive], [CreatedAt]) VALUES (N'attendtrack', N'Admin made', 1, SYSUTCDATETIME()); " +
                "INSERT INTO [OpenIddictScopes] ([Id], [ConcurrencyToken], [Name], [DisplayName]) VALUES (N'admin-made', N'x', N'attendtrack:read', N'attendtrack:read');");
            await m.MigrateAsync(Seed);
            Assert.Equal(3, await db.Systems.CountAsync());
            await m.MigrateAsync(Before);
            Assert.Equal(["attendtrack"], await db.Systems.AsNoTracking().Select(s => s.Code).ToListAsync());
            Assert.Equal(["attendtrack:read"], await db.Database.SqlQueryRaw<string>("SELECT [Name] AS [Value] FROM [OpenIddictScopes]").ToListAsync());
        }
        finally
        {
            Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
            await Exec(Env.Identity!, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]");
        }
    }

    private static async Task Exec(string cs, string sql)
    {
        await using var c = new Microsoft.Data.SqlClient.SqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
