using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using APICenter.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Tests.Integration;

/// <summary>wave1-fix3 regressions (wave1-step7b) that need the Identity DB (SQL Server).</summary>
[Trait("Category", "Integration")]
public class Wave1Fix3IntegrationTests(IdentityFixture f) : IClassFixture<IdentityFixture>
{
    private async Task<T> Db<T>(Func<IdentityDb, IServiceProvider, Task<T>> q)
    {
        await using var scope = f.Factory.Services.CreateAsyncScope();
        return await q(scope.ServiceProvider.GetRequiredService<IdentityDb>(), scope.ServiceProvider);
    }

    private async Task<JsonElement> GetUser(HttpClient admin, Guid id) => await (await admin.GetAsync($"/api/v1/admin/users/{id}")).Body();

    private Task<HttpResponseMessage> Patch(HttpClient admin, Guid id, JsonElement user, object changes)
    {
        var body = JsonSerializer.SerializeToElement(changes).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
        body["version"] = user.GetProperty("version").GetString();
        return admin.PatchAsJsonAsync($"/api/v1/admin/users/{id}", body);
    }

    private async Task<Guid> AdminId(string companyId) => await Db((db, _) => db.Users.Where(u => u.NormalizedUserName == companyId).Select(u => u.Id).SingleAsync());

    private async Task<Guid> InsertApproval(AdminApproval a) => await Db(async (db, _) => { db.AdminApprovals.Add(a); await db.SaveChangesAsync(); return a.Id; });

    private Task<string> Status(Guid approvalId) => Db((db, _) => db.AdminApprovals.Where(a => a.Id == approvalId).Select(a => a.Status).SingleAsync());

    // 1. HIGH: email change of a privileged user
    [NeedsIdentityDbFact] // fails before the fix: one admin changed the email at once (200), the public reset then went to the new address
    public async Task EmailChange_OfAPrivilegedUser_WaitsForASecondAdmin_OrdinaryUserStaysOneAdmin()
    {
        var u = await f.NewUser("F3-MAIL");
        await f.Entitle("F3-MAIL", "hr-labor:read"); // active UserScopeGrant = privileged
        var admin = await f.AdminHttp();
        Assert.Equal(HttpStatusCode.Accepted, (await f.Factory.CreateClient().PostAsJsonAsync("/api/v1/auth/password-reset/request", new { companyId = "F3-MAIL" })).StatusCode);
        var stamp = await Db((db, _) => db.Users.Where(x => x.Id == u.Id).Select(x => x.SecurityStamp).SingleAsync());

        var r = await Patch(admin, u.Id, await GetUser(admin, u.Id), new { email = "new-owner@corp.example" });
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        var approvalId = (await r.Body()).GetProperty("approvalIds")[0].GetGuid();
        Assert.Equal("f3-mail@corp.example", (await GetUser(admin, u.Id)).GetProperty("email").GetString()); // unchanged until approved
        var row = await Db((db, _) => db.AdminApprovals.AsNoTracking().SingleAsync(a => a.Id == approvalId));
        Assert.Equal(AdminApprovalRules.ChangeEmail, row.Kind);
        Assert.DoesNotContain("new-owner", row.PayloadEnc!, StringComparison.OrdinalIgnoreCase); // encrypted at rest
        Assert.True(await Db((db, _) => db.PasswordResetTokens.AnyAsync(t => t.UserId == u.Id && t.UsedAt == null && t.ExpiresAt > DateTime.UtcNow)));
        Assert.False(await Db((db, _) => db.EmailOutbox.AnyAsync(e => e.Template == "email-changed")));

        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync($"/api/v1/admin/pending-actions/{approvalId}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await (await f.Admin2Http()).PostAsync($"/api/v1/admin/pending-actions/{approvalId}/approve", null)).StatusCode);

        Assert.Equal("new-owner@corp.example", (await GetUser(admin, u.Id)).GetProperty("email").GetString());
        Assert.NotEqual(stamp, await Db((db, _) => db.Users.Where(x => x.Id == u.Id).Select(x => x.SecurityStamp).SingleAsync()));
        Assert.False(await Db((db, _) => db.PasswordResetTokens.AnyAsync(t => t.UserId == u.Id && t.UsedAt == null && t.ExpiresAt > DateTime.UtcNow))); // voided
        var notices = await Db(async (db, sp) =>
        {
            var enc = sp.GetRequiredService<IEncryptionService>();
            return (await db.EmailOutbox.AsNoTracking().Where(e => e.Template == "email-changed").ToListAsync())
                .Select(e => enc.Decrypt(e.ToEnc, PiiContext.Of("EmailOutbox", "ToEnc", e.Id))).ToList();
        });
        Assert.Contains("f3-mail@corp.example", notices); // the old address is told

        var plain = await f.NewUser("F3-PLAIN");
        var p = await Patch(admin, plain.Id, await GetUser(admin, plain.Id), new { email = "f3-plain-new@corp.example" });
        Assert.Equal(HttpStatusCode.OK, p.StatusCode); // ordinary user: one admin, unchanged behaviour
        Assert.Equal("f3-plain-new@corp.example", (await p.Body()).GetProperty("email").GetString());
    }

    // 2. MED + 6. LOW: disabling a SystemAdmin is two-admin, and the target cannot approve it
    [NeedsIdentityDbFact] // fails before the fix: one admin disabled another admin at once (200)
    public async Task DisablingAnAdmin_NeedsASecondAdmin_TargetIsNotAnApprover_DemotionIsRefused()
    {
        var target = await f.NewUser("F3-ADM4", RoleNames.SystemAdmin);
        var admin = await f.AdminHttp();
        var r = await Patch(admin, target.Id, await GetUser(admin, target.Id), new { isActive = false });
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        var approvalId = (await r.Body()).GetProperty("approvalIds")[0].GetGuid();
        Assert.True((await GetUser(admin, target.Id)).GetProperty("isActive").GetBoolean());

        var targetHttp = f.Factory.Bearer((await f.Login(IdentityFixture.AdminClient, "F3-ADM4", "apicenter:admin")).GetProperty("access_token").GetString()!);
        Assert.Equal(HttpStatusCode.Forbidden, (await targetHttp.PostAsync($"/api/v1/admin/pending-actions/{approvalId}/approve", null)).StatusCode);
        var denied = await f.Audit(a => a.RecordId == approvalId.ToString() && a.Result == "denied");
        var reason = await Db((_, sp) => Task.FromResult(sp.GetRequiredService<IEncryptionService>().Decrypt(denied.Single().ReasonEnc!, AuditWriter.ReasonContext(denied.Single()))));
        Assert.Equal("beneficiary", reason);

        Assert.Equal(HttpStatusCode.OK, (await (await f.Admin2Http()).PostAsync($"/api/v1/admin/pending-actions/{approvalId}/approve", null)).StatusCode);
        Assert.False((await GetUser(admin, target.Id)).GetProperty("isActive").GetBoolean());

        var other = await f.NewUser("F3-ADM3", RoleNames.SystemAdmin);
        Assert.Equal((HttpStatusCode)422, (await Patch(admin, other.Id, await GetUser(admin, other.Id), new { role = RoleNames.User })).StatusCode); // no one-admin demotion
    }

    // 4. LOW: TTL and inactive requester
    [NeedsIdentityDbFact] // fails before the fix: a 73 h old request, or one by a since-disabled admin, was still approvable
    public async Task Approval_ExpiresAfterTheTtl_AndNeedsAnActiveRequester()
    {
        var subject = await f.NewUser("F3-TTL");
        var admin1 = await AdminId(IdentityFixture.AdminCompanyId);
        var admin2 = await f.Admin2Http();
        var old = await InsertApproval(new AdminApproval { Kind = AdminApprovalRules.GrantRight, TargetUserId = subject.Id, RequestedBy = admin1, RequestedAt = DateTime.UtcNow.AddHours(-73) });
        Assert.Equal(HttpStatusCode.Conflict, (await admin2.PostAsync($"/api/v1/admin/pending-actions/{old}/approve", null)).StatusCode);
        Assert.Equal(AdminApprovalRules.Pending, await Status(old));
        var list = await (await admin2.GetAsync("/api/v1/admin/pending-actions")).Body();
        Assert.DoesNotContain(list.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == old);

        var gone = await f.NewUser("F3-GONE", RoleNames.SystemAdmin);
        await Db((db, _) => db.Users.Where(x => x.Id == gone.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false)));
        var byGone = await InsertApproval(new AdminApproval { Kind = AdminApprovalRules.GrantRight, TargetUserId = subject.Id, RequestedBy = gone.Id });
        Assert.Equal(HttpStatusCode.Conflict, (await admin2.PostAsync($"/api/v1/admin/pending-actions/{byGone}/approve", null)).StatusCode);

        var fresh = await InsertApproval(new AdminApproval { Kind = AdminApprovalRules.GrantRight, TargetUserId = subject.Id, RequestedBy = admin1 });
        Assert.Equal(HttpStatusCode.OK, (await admin2.PostAsync($"/api/v1/admin/pending-actions/{fresh}/approve", null)).StatusCode);
    }

    // 5. LOW: client_scope approvals
    [NeedsIdentityDbFact] // fails before the fix: the pending scope request survived the client's disable or narrowing and could still be approved
    public async Task ClientScopeRequest_IsCancelledByDisableOrNarrowing()
    {
        var admin = await f.AdminHttp();
        async Task<Guid> Create(string id, string[] scopes)
        {
            var c = await admin.PostAsJsonAsync("/api/v1/admin/clients", new { clientId = id, displayName = "HR", confidential = false, grantTypes = new[] { "password", "refresh_token" }, scopes });
            Assert.Equal(HttpStatusCode.Created, c.StatusCode);
            return (await c.Body()).GetProperty("pendingApprovalId").GetGuid();
        }
        var a1 = await Create("f3-hr-a", ["hr-labor:read"]);
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync("/api/v1/admin/clients/f3-hr-a", new { isActive = false })).StatusCode);
        Assert.Equal(AdminApprovalRules.Rejected, await Status(a1));
        Assert.Equal(HttpStatusCode.Conflict, (await (await f.Admin2Http()).PostAsync($"/api/v1/admin/pending-actions/{a1}/approve", null)).StatusCode);

        var a2 = await Create("f3-hr-b", ["hr-labor:read", "hr-labor:approve"]);
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync("/api/v1/admin/clients/f3-hr-b", new { scopes = Array.Empty<string>() })).StatusCode);
        Assert.Equal(AdminApprovalRules.Rejected, await Status(a2));
    }

    [NeedsIdentityDbFact] // fails before the fix: approval added hr-labor:read to a client_credentials client without the machine-read check
    public async Task ClientScopeApproval_ReChecksMachineRead()
    {
        var admin = await f.AdminHttp();
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/v1/admin/clients", new
            { clientId = "f3-batch", displayName = "Batch", confidential = true, grantTypes = new[] { "client_credentials" }, scopes = Array.Empty<string>() })).StatusCode);
        var id = await InsertApproval(new AdminApproval { Kind = AdminApprovalRules.ClientScope, ClientId = "f3-batch", Scopes = "hr-labor:read", RequestedBy = await AdminId(IdentityFixture.AdminCompanyId) });
        Assert.Equal((HttpStatusCode)422, (await (await f.Admin2Http()).PostAsync($"/api/v1/admin/pending-actions/{id}/approve", null)).StatusCode);
        var scopes = (await (await admin.GetAsync("/api/v1/admin/clients/f3-batch")).Body()).GetProperty("scopes").EnumerateArray().Select(x => x.GetString());
        Assert.DoesNotContain("hr-labor:read", scopes);
        Assert.Equal(AdminApprovalRules.Pending, await Status(id)); // rolled back with the decision
    }

    // carry-over: {system}:write per user
    [NeedsIdentityDbFact] // fails before the fix: any user of a client holding sample:write got it and kept it
    public async Task WriteScope_NeedsAUserScopeGrant_AndARevokeCountsOnTheNextRequest()
    {
        await f.EnsureSampleSystem();
        var u = await f.NewUser("F3-WRITE");
        var no = await f.Token(IdentityFixture.AppClient, "F3-WRITE", IdentityFixture.Password, "sample:write");
        Assert.Equal(HttpStatusCode.BadRequest, no.StatusCode);
        Assert.Equal("invalid_scope", (await no.Body()).GetProperty("error").GetString());

        await f.Entitle("F3-WRITE", "sample:write");
        var http = f.Factory.Bearer((await f.Login(IdentityFixture.AppClient, "F3-WRITE", "sample:write")).GetProperty("access_token").GetString()!);
        await f.Link(await f.AdminHttp(), u.Id, "L-F3-WRITE");
        Assert.NotEqual(HttpStatusCode.Forbidden, (await http.PostAsJsonAsync("/api/v1/sample/items", new { name = "x", quantity = 1 })).StatusCode); // scope passed (sample DB down)
        await Db((db, _) => db.UserScopeGrants.Where(g => g.UserId == u.Id).ExecuteUpdateAsync(s => s.SetProperty(g => g.IsActive, false)));
        var after = await http.PostAsJsonAsync("/api/v1/sample/items", new { name = "x", quantity = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, after.StatusCode);
        Assert.Equal("missing_scope", (await after.Body()).GetProperty("code").GetString());
    }
}
