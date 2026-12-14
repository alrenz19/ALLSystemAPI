using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace APICenter.Tests.Integration;

// Need SQL Server (APICENTER_TEST_IDENTITY_DB) and a MySQL server (APICENTER_TEST_MYSQL, user limited to apic_test_%).
// Skipped cleanly when either is absent. These prove the module template end to end.
[Trait("Category", "Integration")]
public class SampleModuleIntegrationTests(IdentityWithMySqlFixture f) : IClassFixture<IdentityWithMySqlFixture>
{
    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    private async Task<(HttpClient approver, Guid approverId)> Approver(string company)
    {
        await f.EnsureSampleSystem();
        var u = await f.NewUser(company, "Approver");
        var admin = await f.AdminHttp();
        await f.Link(admin, u.Id, "L-" + company);
        await f.GrantRight(admin, u.Id, "leave");
        return (await f.UserHttp(company), u.Id);
    }

    [NeedsIdentityAndMySqlFact]
    public async Task ItemCrud_Validation_StaleVersion409_AndSoftDelete()
    {
        var (http, _) = await Approver("SMP-CRUD");
        var created = await http.PostAsJsonAsync("/api/v1/sample/items", new { name = "Bolt", quantity = 5 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.NotNull(created.Headers.Location);
        var item = await created.Body();
        var id = item.GetProperty("id").GetInt32();

        var bad = await http.PostAsJsonAsync("/api/v1/sample/items", new { name = "", quantity = -1 });
        Assert.Equal((HttpStatusCode)422, bad.StatusCode);
        Assert.True((await bad.Body()).GetProperty("errors").TryGetProperty("name", out _));

        var list = await (await http.GetAsync("/api/v1/sample/items?pageSize=5&sort=-name")).Body();
        Assert.True(list.GetProperty("total").GetInt64() >= 1);
        Assert.Equal((HttpStatusCode)422, (await http.GetAsync("/api/v1/sample/items?sort=password")).StatusCode);
        Assert.Equal((HttpStatusCode)422, (await http.GetAsync("/api/v1/sample/items?pageSize=100000")).StatusCode);

        var v1 = Str(item, "version");
        var upd = await http.PatchAsJsonAsync($"/api/v1/sample/items/{id}", new { name = "Bolt M8", version = v1 });
        Assert.Equal(HttpStatusCode.OK, upd.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PatchAsJsonAsync($"/api/v1/sample/items/{id}", new { name = "Late", version = v1 })).StatusCode);

        var v2 = Str(await upd.Body(), "version");
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/api/v1/sample/items/{id}?version={v2}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/v1/sample/items/{id}")).StatusCode);   // soft deleted
    }

    [NeedsIdentityAndMySqlFact]
    public async Task TwentyParallelConsumes_OnQuantityTen_ExactlyTenSucceed_FinalIsZero()
    {
        var (http, _) = await Approver("SMP-LOCK");
        var id = (await (await http.PostAsJsonAsync("/api/v1/sample/items", new { name = "Limited", quantity = 10 })).Body()).GetProperty("id").GetInt32();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => http.PostAsJsonAsync($"/api/v1/sample/items/{id}/consume", new { quantity = 1 })));
        Assert.Equal(10, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(10, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal("insufficient_quantity", Str(await results.First(r => r.StatusCode == HttpStatusCode.Conflict).Body(), "code"));
        Assert.Equal(0, (await (await http.GetAsync($"/api/v1/sample/items/{id}")).Body()).GetProperty("remainingQuantity").GetInt32());
    }

    [NeedsIdentityAndMySqlFact]
    public async Task DoubleApprove_OneWins_OtherGets409_SelfApproval403_RejectNeedsReason()
    {
        var (approver, _) = await Approver("SMP-APPR");
        await f.MySql.Insert("INSERT INTO sample_requests (id, type, title, requester_id, amount, submitted_at, updated_at) VALUES (9001, 'leave', 'Two clicks', 'L-OTHER', 5.00, NOW(), NOW()), (9002, 'leave', 'Mine', 'L-SMP-APPR', 5.00, NOW(), NOW()), (9003, 'expense', 'No right', 'L-OTHER', 5.00, NOW(), NOW())");

        var pending = await (await approver.GetAsync("/api/v1/sample/approvals")).Body();
        var ids = pending.GetProperty("items").EnumerateArray().Select(i => Str(i, "id")).ToList();
        Assert.Contains("9001", ids); Assert.DoesNotContain("9003", ids);          // only types the caller may approve
        var aggregate = await (await approver.GetAsync("/api/v1/approvals/pending")).Body();
        Assert.Contains(aggregate.GetProperty("items").EnumerateArray(), i => Str(i, "id") == "9001");
        Assert.Empty(aggregate.GetProperty("unavailable").EnumerateArray());

        var version = Str(await (await approver.GetAsync("/api/v1/sample/approvals/9001")).Body(), "version");
        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => approver.PostAsJsonAsync("/api/v1/sample/approvals/9001/approve", new { version })));
        Assert.Equal(1, both.Count(r => r.StatusCode == HttpStatusCode.OK));
        var loser = both.Single(r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Contains(Str(await loser.Body(), "code"), new[] { "already_decided", "stale_version" });

        var mine = Str(await (await approver.GetAsync("/api/v1/sample/approvals/9002")).Body(), "version");
        Assert.Equal(HttpStatusCode.Forbidden, (await approver.PostAsJsonAsync("/api/v1/sample/approvals/9002/approve", new { version = mine })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await approver.GetAsync("/api/v1/sample/approvals/9003")).StatusCode); // a type without a right: 404, no existence leak
        Assert.Equal((HttpStatusCode)422, (await approver.PostAsJsonAsync("/api/v1/sample/approvals/9002/reject", new { version = mine })).StatusCode);
        Assert.Contains(await f.Audit(a => a.Action == "approve" && a.RecordId == "9001"), a => a.Result == "success");
        Assert.Contains(await f.Audit(a => a.RecordId == "9002" && a.Result == "denied"), _ => true);
    }
}
