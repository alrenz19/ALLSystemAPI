using System.Net.Http.Json;
using System.Text.Json;
using APICenter.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MySql.Data.MySqlClient;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace APICenter.Tests.Integration;

/// <summary>
/// Throwaway identity database APICenter_Identity_Test_{guid} on the server named by APICENTER_TEST_IDENTITY_DB,
/// migrated with the real migration, dropped at the end. Seeds one admin and one admin client.
/// </summary>
public class IdentityFixture : IAsyncLifetime
{
    public const string Password = "Correct-Horse-Battery-1";
    public const string AdminCompanyId = "ADMIN-001", Admin2CompanyId = "ADMIN-002";
    public const string AdminClient = "admin-client", AppClient = "app-client";
    public const string AppSecret = "app-secret-for-tests-only";

    private string _db = "", _server = "";
    public ApiFactory Factory { get; private set; } = null!;
    public string IdentityCs { get; private set; } = "";
    /// <summary>Subclasses may prepare a MySQL schema and return its connection string.</summary>
    protected virtual ValueTask<string?> PrepareSample() => ValueTask.FromResult<string?>(null);
    protected virtual ValueTask DisposeSample() => ValueTask.CompletedTask;
    private Task? _sample;

    public async ValueTask InitializeAsync()
    {
        if (!Env.HasIdentityDb) return;
        _server = Env.Identity!;
        _db = "APICenter_Identity_Test_" + Guid.NewGuid().ToString("N");
        IdentityCs = new SqlConnectionStringBuilder(_server) { InitialCatalog = _db }.ConnectionString;
        await using (var c = new SqlConnection(_server)) { await c.OpenAsync(); await using var cmd = c.CreateCommand(); cmd.CommandText = $"CREATE DATABASE [{_db}]"; await cmd.ExecuteNonQueryAsync(); }
        await using (var db = new IdentityDb(new DbContextOptionsBuilder<IdentityDb>().UseSqlServer(IdentityCs).Options)) await db.Database.MigrateAsync();

        Factory = new ApiFactory { IdentityCs = IdentityCs, SampleCs = await PrepareSample() };
        await using var scope = Factory.Services.CreateAsyncScope();
        await SeedUser(scope.ServiceProvider, AdminCompanyId, RoleNames.SystemAdmin);
        await SeedUser(scope.ServiceProvider, Admin2CompanyId, RoleNames.SystemAdmin); // second admin: approves grants and new admins
        var apps = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var scopes = scope.ServiceProvider.GetRequiredService<IOpenIddictScopeManager>();
        await scopes.CreateAsync(new OpenIddictScopeDescriptor { Name = "apicenter:admin" });
        var d = new OpenIddictApplicationDescriptor { ClientId = AdminClient, ClientType = ClientTypes.Confidential, ClientSecret = AppSecret };
        d.Permissions.UnionWith([Permissions.Endpoints.Token, Permissions.GrantTypes.Password, Permissions.GrantTypes.RefreshToken, Permissions.Prefixes.Scope + "apicenter:admin"]);
        await apps.CreateAsync(d);
    }

    public async ValueTask DisposeAsync()
    {
        if (Factory is not null) await Factory.DisposeAsync();
        await DisposeSample();
        if (string.IsNullOrEmpty(_db)) return;
        SqlConnection.ClearAllPools();
        await using var c = new SqlConnection(_server);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_db}]";
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<User> SeedUser(IServiceProvider sp, string companyId, string role, string? email = null)
    {
        var um = sp.GetRequiredService<UserManager<User>>();
        var enc = sp.GetRequiredService<IEncryptionService>();
        email ??= $"{companyId.ToLowerInvariant()}@corp.example";
        var id = Guid.NewGuid();
        var u = new User
        {
            Id = id, UserName = companyId, EmailHash = sp.GetRequiredService<BlindIndex>().Hash(email),
            EmailEnc = enc.Encrypt(email, PiiContext.Of("Users", "EmailEnc", id)), FullNameEnc = enc.Encrypt("Test " + companyId, PiiContext.Of("Users", "FullNameEnc", id)),
        };
        var res = await um.CreateAsync(u, Password);
        if (!res.Succeeded) throw new InvalidOperationException("seed failed: " + string.Join(',', res.Errors.Select(e => e.Code)));
        await um.AddToRoleAsync(u, role);
        return u;
    }

    public async Task<User> NewUser(string companyId, string role = RoleNames.User)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await SeedUser(scope.ServiceProvider, companyId, role);
    }

    public Task<HttpResponseMessage> Token(string client, string company, string password, string scope) =>
        Factory.CreateClient().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password", ["client_id"] = client,
            ["username"] = company, ["password"] = password, ["scope"] = scope,
        }.Concat(client == AdminClient ? [new KeyValuePair<string, string>("client_secret", AppSecret)] : [])));

    public async Task<JsonElement> Login(string client, string company, string scope)
    {
        var r = await Token(client, company, Password, scope);
        Assert.Equal(System.Net.HttpStatusCode.OK, r.StatusCode);
        return await r.Body();
    }

    public async Task<HttpClient> AdminHttp() => Factory.Bearer((await Login(AdminClient, AdminCompanyId, "apicenter:admin")).GetProperty("access_token").GetString()!);

    public async Task<HttpClient> Admin2Http() => Factory.Bearer((await Login(AdminClient, Admin2CompanyId, "apicenter:admin")).GetProperty("access_token").GetString()!);

    /// <summary>Requests an approver right as admin 1 (202, inactive) and approves it as admin 2. Returns the right id.</summary>
    public async Task<int> GrantRight(HttpClient admin, Guid userId, string approvalType)
    {
        var r = await admin.PostAsJsonAsync("/api/v1/admin/approver-rights", new { userId, system = "sample", approvalType });
        Assert.Equal(System.Net.HttpStatusCode.Accepted, r.StatusCode);
        var body = await r.Body();
        var approve = await (await Admin2Http()).PostAsync($"/api/v1/admin/pending-actions/{body.GetProperty("approvalId").GetGuid()}/approve", null);
        Assert.Equal(System.Net.HttpStatusCode.OK, approve.StatusCode);
        return body.GetProperty("right").GetProperty("id").GetInt32();
    }

    /// <summary>Registers system "sample" and a public first-party client holding its scopes, once per fixture.</summary>
    public Task EnsureSampleSystem() => _sample ??= SetupSample();

    private async Task SetupSample()
    {
        var admin = await AdminHttp();
        Assert.Equal(System.Net.HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/v1/admin/systems", new { code = "sample", name = "Sample" })).StatusCode);
        var r = await admin.PostAsJsonAsync("/api/v1/admin/clients", new
        {
            clientId = AppClient, displayName = "App", confidential = false,
            grantTypes = new[] { "password", "refresh_token" }, scopes = new[] { "sample:read", "sample:write", "sample:approve" },
        });
        Assert.Equal(System.Net.HttpStatusCode.Created, r.StatusCode);
    }

    public async Task Link(HttpClient admin, Guid userId, string legacyId) =>
        Assert.True((await admin.PutAsJsonAsync($"/api/v1/admin/users/{userId}/systems/sample", new { legacyUserId = legacyId })).IsSuccessStatusCode);

    /// <summary>Entitles the user to the :read/:sensitive scopes in <paramref name="scope"/> (D4), then logs in.</summary>
    public async Task<HttpClient> UserHttp(string company, string scope = "sample:read sample:write sample:approve")
    {
        await Entitle(company, [.. scope.Split(' ').Where(APICenter.Api.Auth.ScopeEntitlements.NeedsGrant)]);
        return Factory.Bearer((await Login(AppClient, company, scope)).GetProperty("access_token").GetString()!);
    }

    /// <summary>Test shortcut for D4 entitlements: writes active UserScopeGrants directly (the two-admin API path has its own tests).</summary>
    public async Task Entitle(string companyId, params string[] scopes)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        var norm = companyId.ToUpperInvariant();
        var uid = (await db.Users.SingleAsync(u => u.NormalizedUserName == norm)).Id;
        foreach (var s in scopes)
            if (!await db.UserScopeGrants.AnyAsync(g => g.UserId == uid && g.Scope == s))
                db.UserScopeGrants.Add(new UserScopeGrant { UserId = uid, Scope = s, IsActive = true, RequestedBy = uid });
        await db.SaveChangesAsync();
    }

    public async Task<AuditEntry[]> Audit(Func<AuditEntry, bool> where)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return [.. (await scope.ServiceProvider.GetRequiredService<IdentityDb>().AuditLog.AsNoTracking().ToListAsync()).Where(where)];
    }
}

/// <summary>Throwaway MySQL schema apic_test_sample_{guid} loaded from sample.sql (server user limited to apic_test_%).</summary>
public sealed class SampleDbFixture : IAsyncLifetime
{
    private string _db = "", _server = "";
    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        if (!Env.HasBoth) return;
        _server = Env.MySql!;
        _db = "apic_test_sample_" + Guid.NewGuid().ToString("N");
        if (!_db.StartsWith("apic_test_", StringComparison.Ordinal)) throw new InvalidOperationException();
        await using (var c = new MySqlConnection(_server))
        {
            await c.OpenAsync();
            await Exec(c, $"CREATE DATABASE `{_db}`");
        }
        ConnectionString = new MySqlConnectionStringBuilder(_server) { Database = _db }.ConnectionString;
        await using var c2 = new MySqlConnection(ConnectionString);
        await c2.OpenAsync();
        foreach (var stmt in (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Modules", "Sample", "sample.sql"))).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!string.IsNullOrWhiteSpace(string.Join('\n', stmt.Split('\n').Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal)))))
                await Exec(c2, stmt);
    }

    public async ValueTask DisposeAsync()
    {
        if (string.IsNullOrEmpty(_db)) return;
        await using var c = new MySqlConnection(_server);
        await c.OpenAsync();
        await Exec(c, $"DROP DATABASE IF EXISTS `{_db}`");
    }

    public async Task Insert(string sql)
    {
        await using var c = new MySqlConnection(ConnectionString);
        await c.OpenAsync();
        await Exec(c, sql);
    }

    private static async Task Exec(MySqlConnection c, string sql) { await using var cmd = c.CreateCommand(); cmd.CommandText = sql; await cmd.ExecuteNonQueryAsync(); }
}

/// <summary>Identity DB plus a throwaway MySQL schema for the Sample module.</summary>
public sealed class IdentityWithMySqlFixture : IdentityFixture
{
    private readonly SampleDbFixture _mysql = new();
    public SampleDbFixture MySql => _mysql;
    protected override async ValueTask<string?> PrepareSample() { await _mysql.InitializeAsync(); return _mysql.ConnectionString; }
    protected override ValueTask DisposeSample() => _mysql.DisposeAsync();
}
