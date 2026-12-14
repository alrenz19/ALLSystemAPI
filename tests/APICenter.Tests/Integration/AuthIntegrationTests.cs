using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using APICenter.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Tests.Integration;

// Need a SQL Server (APICENTER_TEST_IDENTITY_DB). Skipped cleanly when it is absent.
[Trait("Category", "Integration")]
public class AuthIntegrationTests(IdentityFixture f) : IClassFixture<IdentityFixture>
{
    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    [NeedsIdentityDbFact]
    public async Task Login_ReturnsShortLivedAccessAndRefreshToken_AndAuditsWithoutSecrets()
    {
        var u = await f.NewUser("LOGIN-001");
        var body = await f.Login(IdentityFixture.AdminClient, "LOGIN-001", "");
        Assert.False(string.IsNullOrEmpty(Str(body, "access_token")));
        Assert.False(string.IsNullOrEmpty(Str(body, "refresh_token")));
        Assert.True(body.GetProperty("expires_in").GetInt32() <= 15 * 60);
        var rows = await f.Audit(a => a.UserId == u.Id && a.Action == "login");
        Assert.Contains(rows, a => a.Result == "success");
        Assert.DoesNotContain(rows, a => (a.Fields ?? "").Contains(IdentityFixture.Password));
    }

    [NeedsIdentityDbFact]
    public async Task WrongPassword_AndUnknownCompanyId_ReturnTheSameBody()
    {
        await f.NewUser("SAME-001");
        var wrong = await f.Token(IdentityFixture.AdminClient, "SAME-001", "wrong-password-123", "");
        var unknown = await f.Token(IdentityFixture.AdminClient, "NOBODY-999", "wrong-password-123", "");
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(await wrong.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
    }

    [NeedsIdentityDbFact]
    public async Task FiveFailures_Lock_CorrectPasswordStillFails_WithTheGenericError_Not423()
    {
        var u = await f.NewUser("LOCK-001");
        string? generic = null;
        for (var i = 0; i < 5; i++)
        {
            var r = await f.Token(IdentityFixture.AdminClient, "LOCK-001", "wrong-password-123", "");
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            generic ??= await r.Content.ReadAsStringAsync();
        }
        var correct = await f.Token(IdentityFixture.AdminClient, "LOCK-001", IdentityFixture.Password, "");
        Assert.Equal(HttpStatusCode.BadRequest, correct.StatusCode);       // not 423: no company_id enumeration
        Assert.Equal(generic, await correct.Content.ReadAsStringAsync());
        Assert.Contains(await f.Audit(a => a.UserId == u.Id), a => a.Result == "lockout");
    }

    [NeedsIdentityDbFact]
    public async Task AttemptedCompanyId_IsNotStored_WhenItLooksLikeAPassword()
    {
        await f.Token(IdentityFixture.AdminClient, "my pasted p@ssword!!", "x-wrong-password", "");
        Assert.DoesNotContain(await f.Audit(a => a.Action == "login"), a => a.AttemptedCompanyId is not null && a.AttemptedCompanyId.Contains("pasted"));
    }

    [NeedsIdentityDbFact]
    public async Task Refresh_RotatesTheToken_AndReuseRevokesTheFamily()
    {
        await f.NewUser("REFRESH-001");
        var first = await f.Login(IdentityFixture.AdminClient, "REFRESH-001", "");
        async Task<HttpResponseMessage> Refresh(string rt) => await f.Factory.CreateClient().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["grant_type"] = "refresh_token", ["client_id"] = IdentityFixture.AdminClient, ["client_secret"] = IdentityFixture.AppSecret, ["refresh_token"] = rt }));

        var second = await Refresh(Str(first, "refresh_token"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var newPair = await second.Body();
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(Str(first, "refresh_token"))).StatusCode);     // reuse of the rotated token
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(Str(newPair, "refresh_token"))).StatusCode);    // and the family is gone
    }

    private Task<HttpResponseMessage> Revoke(string token, string hint) => f.Factory.CreateClient().PostAsync("/connect/revoke", new FormUrlEncodedContent(
        new Dictionary<string, string> { ["client_id"] = IdentityFixture.AppClient, ["token"] = token, ["token_type_hint"] = hint }));

    [NeedsIdentityDbFact] // ADM-07
    public async Task RevokedAccessToken_IsRefusedOnTheNextCall()
    {
        await f.EnsureSampleSystem();
        await f.NewUser("REVOKE-001");
        await f.Entitle("REVOKE-001", "sample:read");
        var at = Str(await f.Login(IdentityFixture.AppClient, "REVOKE-001", "sample:read"), "access_token");
        var http = f.Factory.Bearer(at);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/v1/approvals/pending")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Revoke(at, "access_token")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/v1/approvals/pending")).StatusCode);
    }

    [NeedsIdentityDbFact] // ADM-07, RFC 7009 2.1: revoking a refresh token also ends the access tokens of the same grant
    public async Task RevokedRefreshToken_AlsoEndsItsAccessTokens()
    {
        await f.EnsureSampleSystem();
        await f.NewUser("REVOKE-002");
        await f.Entitle("REVOKE-002", "sample:read");
        var pair = await f.Login(IdentityFixture.AppClient, "REVOKE-002", "sample:read");
        var http = f.Factory.Bearer(Str(pair, "access_token"));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/v1/approvals/pending")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Revoke(Str(pair, "refresh_token"), "refresh_token")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/v1/approvals/pending")).StatusCode);
        var refresh = await f.Factory.CreateClient().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["grant_type"] = "refresh_token", ["client_id"] = IdentityFixture.AppClient, ["refresh_token"] = Str(pair, "refresh_token") }));
        Assert.Equal(HttpStatusCode.BadRequest, refresh.StatusCode);
    }

    [NeedsIdentityDbFact] // CLI-06 / USR-02: no client_id enumeration
    public async Task UnknownClientId_AndWrongClientSecret_ReturnTheSameResponse()
    {
        async Task<HttpResponseMessage> Grant(string clientId, string secret) => await f.Factory.CreateClient().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["grant_type"] = "password", ["client_id"] = clientId, ["client_secret"] = secret, ["username"] = IdentityFixture.AdminCompanyId, ["password"] = IdentityFixture.Password }));
        var wrongSecret = await Grant(IdentityFixture.AdminClient, "not-the-secret");
        var unknown = await Grant("no-such-client", "not-the-secret");
        Assert.Equal(wrongSecret.StatusCode, unknown.StatusCode);
        Assert.Equal("invalid_client", Str(await wrongSecret.Body(), "error"));
        Assert.Equal(await wrongSecret.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
    }

    [NeedsIdentityDbFact]
    public async Task NonAdmin_OnAdminRoutes_Gets403()
    {
        await f.EnsureSampleSystem();
        await f.NewUser("PLAIN-001");
        var http = await f.UserHttp("PLAIN-001", "sample:read sample:write"); // no link: sample:approve would be invalid_scope
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsJsonAsync("/api/v1/admin/systems", new { code = "x", name = "x" })).StatusCode);
    }

    [NeedsIdentityDbFact]
    public async Task AdminScopeIsRefused_ToANonAdminUser()
    {
        await f.NewUser("PLAIN-002");
        var r = await f.Token(IdentityFixture.AdminClient, "PLAIN-002", IdentityFixture.Password, "apicenter:admin");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("invalid_scope", Str(await r.Body(), "error"));
    }

    [NeedsIdentityDbFact]
    public async Task CreateUser_Duplicate409_Malformed422_AndEmailIsNotStoredInClear()
    {
        var admin = await f.AdminHttp();
        var ok = await admin.PostAsJsonAsync("/api/v1/admin/users", new { companyId = "NEW-001", email = "new1@corp.example", fullName = "New One", role = "User" });
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/v1/admin/users", new { companyId = "new-001", email = "other@corp.example", fullName = "X", role = "User" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/v1/admin/users", new { companyId = "NEW-002", email = "NEW1@corp.example", fullName = "X", role = "User" })).StatusCode);
        var bad = await admin.PostAsJsonAsync("/api/v1/admin/users", new { companyId = "bad id!", email = "nope", fullName = "", role = "Root" });
        Assert.Equal((HttpStatusCode)422, bad.StatusCode);
        Assert.Equal(4, (await bad.Body()).GetProperty("errors").EnumerateObject().Count());

        await using var scope = f.Factory.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<IdentityDb>().Users.AsNoTracking().SingleAsync(x => x.NormalizedUserName == "NEW-001");
        Assert.DoesNotContain("new1@corp.example", row.EmailEnc);
        Assert.DoesNotContain("New One", row.FullNameEnc);
        Assert.Null(row.Email);
        Assert.NotEmpty(await scope.ServiceProvider.GetRequiredService<IdentityDb>().EmailOutbox.ToListAsync()); // set-password mail queued
    }

    [NeedsIdentityDbFact]
    public async Task ClientSecret_IsShownOnce_AndNeverReadBack()
    {
        var admin = await f.AdminHttp();
        var create = await admin.PostAsJsonAsync("/api/v1/admin/clients", new { clientId = "machine-1", displayName = "M", grantTypes = new[] { "client_credentials" }, scopes = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.False(string.IsNullOrEmpty(Str(await create.Body(), "clientSecret")));
        var get = await admin.GetAsync("/api/v1/admin/clients/machine-1");
        Assert.False((await get.Body()).TryGetProperty("clientSecret", out var s) && s.ValueKind == JsonValueKind.String);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/v1/admin/clients", new { clientId = "machine-1", displayName = "M", grantTypes = new[] { "client_credentials" }, scopes = Array.Empty<string>() })).StatusCode);
    }

    [NeedsIdentityDbFact]
    public async Task ClientCredentials_WriteScope_IsRefusedAtCreation()
    {
        await f.EnsureSampleSystem();
        var admin = await f.AdminHttp();
        var r = await admin.PostAsJsonAsync("/api/v1/admin/clients", new { clientId = "machine-2", displayName = "M", grantTypes = new[] { "client_credentials" }, scopes = new[] { "sample:write" } });
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
    }

    [NeedsIdentityDbFact]
    public async Task DisablingAUser_StopsTheirTokensImmediately()
    {
        var u = await f.NewUser("DISABLE-001");
        var admin = await f.AdminHttp();
        var user = await f.UserHttp("DISABLE-001", "sample:read sample:write");
        Assert.Equal(HttpStatusCode.OK, (await user.GetAsync("/api/v1/approvals/pending")).StatusCode);
        var version = Str(await (await admin.GetAsync($"/api/v1/admin/users/{u.Id}")).Body(), "version");
        var patch = await admin.PatchAsJsonAsync($"/api/v1/admin/users/{u.Id}", new { isActive = false, version });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.GetAsync("/api/v1/approvals/pending")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Token(IdentityFixture.AppClient, "DISABLE-001", IdentityFixture.Password, "")).StatusCode);
        // a stale version is refused
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PatchAsJsonAsync($"/api/v1/admin/users/{u.Id}", new { fullName = "Late", version })).StatusCode);
    }

    [NeedsIdentityDbFact]
    public async Task PasswordReset_IsNeutral_SingleUse_AndRevokesOldSessions()
    {
        await f.EnsureSampleSystem();
        await f.NewUser("RESET-001");
        await f.Entitle("RESET-001", "sample:read");
        var old = await f.Login(IdentityFixture.AppClient, "RESET-001", "sample:read");
        var http = f.Factory.CreateClient();

        var known = await http.PostAsJsonAsync("/api/v1/auth/password-reset/request", new { companyId = "RESET-001" });
        var unknown = await http.PostAsJsonAsync("/api/v1/auth/password-reset/request", new { companyId = "NOBODY-001" });
        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(await known.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());

        string token;
        await using (var scope = f.Factory.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var uid = (await sp.GetRequiredService<IdentityDb>().Users.SingleAsync(x => x.NormalizedUserName == "RESET-001")).Id;
            var hashes = await sp.GetRequiredService<IdentityDb>().PasswordResetTokens.Where(t => t.UserId == uid).CountAsync();
            Assert.Equal(1, hashes);
            var row = await sp.GetRequiredService<IdentityDb>().EmailOutbox.OrderByDescending(e => e.Id).FirstAsync();
            token = JsonDocument.Parse(sp.GetRequiredService<IEncryptionService>().Decrypt(row.PayloadEnc, PiiContext.Of("EmailOutbox", "PayloadEnc", row.Id))).RootElement.GetProperty("token").GetString()!;
        }

        const string newPassword = "A-brand-new-passphrase-9";
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync("/api/v1/auth/password-reset/confirm", new { token, newPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/v1/auth/password-reset/confirm", new { token, newPassword })).StatusCode);   // single use
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Token(IdentityFixture.AppClient, "RESET-001", IdentityFixture.Password, "")).StatusCode);              // old password
        Assert.Equal(HttpStatusCode.OK, (await f.Token(IdentityFixture.AppClient, "RESET-001", newPassword, "")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Factory.Bearer(Str(old, "access_token")).GetAsync("/api/v1/approvals/pending")).StatusCode);       // old session
    }

    [NeedsIdentityDbFact]
    public async Task SystemScopeLinkAndDeactivation_AreEnforcedPerRequest_AndADownModuleIs503()
    {
        await f.EnsureSampleSystem();
        var u = await f.NewUser("SYS-001");
        var admin = await f.AdminHttp();

        var readOnly = await f.UserHttp("SYS-001", "sample:read");
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PostAsJsonAsync("/api/v1/sample/items", new { name = "x", quantity = 1 })).StatusCode);   // missing write scope
        var notLinked = await readOnly.GetAsync("/api/v1/sample/items");
        Assert.Equal(HttpStatusCode.Forbidden, notLinked.StatusCode);
        Assert.Equal("not_linked", Str(await notLinked.Body(), "code"));

        await f.Link(admin, u.Id, "L-SYS-001");
        // the Sample database is unreachable in this fixture: 503 with a correlation id and no connection details
        var down = await readOnly.GetAsync("/api/v1/sample/items");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        var body = await down.Body();
        Assert.Equal("module_unavailable", Str(body, "code"));
        Assert.DoesNotContain("127.0.0.1", await down.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(Str(body, "correlationId")));
        Assert.True(down.Headers.Contains("Retry-After"));

        for (var i = 0; i < 12; i++) await readOnly.GetAsync("/api/v1/sample/items");
        var health = await (await admin.GetAsync("/api/v1/admin/health")).Body();
        Assert.Equal("down", Str(health.GetProperty("modules").EnumerateArray().First(m => Str(m, "code") == "sample"), "status")); // Wave 1 modules are listed too, still up

        // deactivate the system: 404 on the very next call
        var sys = await (await admin.GetAsync("/api/v1/admin/systems/sample")).Body();
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync("/api/v1/admin/systems/sample", new { isActive = false, version = Str(sys, "version") })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await readOnly.GetAsync("/api/v1/sample/items")).StatusCode);
    }

    [NeedsIdentityDbFact]
    public async Task LinkAndRightDelete_Deactivate_AndReturn204()
    {
        await f.EnsureSampleSystem();
        var u = await f.NewUser("LINK-001");
        var admin = await f.AdminHttp();
        await f.Link(admin, u.Id, "L-LINK-001");
        var other = await f.NewUser("LINK-002");
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/v1/admin/users/{other.Id}/systems/sample", new { legacyUserId = "L-LINK-001" })).StatusCode);

        var rightId = await f.GrantRight(admin, u.Id, "*");
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/v1/admin/approver-rights", new { userId = u.Id, system = "sample", approvalType = "*" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/admin/approver-rights/{rightId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/admin/users/{u.Id}/systems/sample")).StatusCode);

        await using var scope = f.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        Assert.False((await db.UserSystemLinks.SingleAsync(l => l.UserId == u.Id)).IsActive);   // row kept, deactivated
        Assert.False((await db.ApproverRights.SingleAsync(r => r.UserId == u.Id)).IsActive);
    }

    [NeedsIdentityDbFact]
    public async Task NewSystemAdmin_NeedsASecondAdmin_AndEmailChangeRotatesStampAndNotifiesOldAddress()
    {
        var admin1 = await f.AdminHttp();
        var created = await admin1.PostAsJsonAsync("/api/v1/admin/users", new { companyId = "NEWADM-001", email = "newadm001@corp.example", fullName = "New Admin", role = "SystemAdmin" });
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var body = await created.Body();
        var approval = body.GetProperty("approvalId").GetGuid();
        var uid = body.GetProperty("user").GetProperty("id").GetGuid();
        Assert.False(body.GetProperty("user").GetProperty("isActive").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await admin1.PostAsync($"/api/v1/admin/pending-actions/{approval}/approve", null)).StatusCode);   // not the requester
        Assert.Equal((HttpStatusCode)422, (await admin1.PatchAsJsonAsync($"/api/v1/admin/users/{uid}", new { isActive = true, version = Str(body.GetProperty("user"), "version") })).StatusCode);
        var admin2 = await f.Admin2Http();
        Assert.Equal(HttpStatusCode.OK, (await admin2.PostAsync($"/api/v1/admin/pending-actions/{approval}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin2.PostAsync($"/api/v1/admin/pending-actions/{approval}/approve", null)).StatusCode);

        // email change on an ordinary user: stamp rotates, open reset tokens are void, the OLD address gets a notice
        var u = await f.NewUser("EMAILCHG-001");
        string stampBefore;
        await using (var scope = f.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
            stampBefore = (await db.Users.AsNoTracking().SingleAsync(x => x.Id == u.Id)).SecurityStamp!;
            db.PasswordResetTokens.Add(new PasswordResetToken { UserId = u.Id, TokenHash = System.Security.Cryptography.SHA256.HashData(Guid.NewGuid().ToByteArray()), ExpiresAt = DateTime.UtcNow.AddMinutes(20) });
            await db.SaveChangesAsync();
        }
        var cur = await (await admin1.GetAsync($"/api/v1/admin/users/{u.Id}")).Body();
        Assert.Equal(HttpStatusCode.OK, (await admin1.PatchAsJsonAsync($"/api/v1/admin/users/{u.Id}", new { email = "changed@corp.example", version = Str(cur, "version") })).StatusCode);
        await using var s2 = f.Factory.Services.CreateAsyncScope();
        var db2 = s2.ServiceProvider.GetRequiredService<IdentityDb>();
        Assert.NotEqual(stampBefore, (await db2.Users.AsNoTracking().SingleAsync(x => x.Id == u.Id)).SecurityStamp);
        Assert.DoesNotContain(await db2.PasswordResetTokens.Where(t => t.UserId == u.Id).ToListAsync(), t => t.UsedAt == null && t.ExpiresAt > DateTime.UtcNow);
        Assert.Contains(await db2.EmailOutbox.ToListAsync(), e => e.Template == "email-changed");
    }
}
