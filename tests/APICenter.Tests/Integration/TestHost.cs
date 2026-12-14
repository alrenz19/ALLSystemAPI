using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using APICenter.Api;
using APICenter.Tests.Modules.Sample;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Tests.Integration;

/// <summary>Integration tests need real servers. They are skipped when these variables are absent.</summary>
public static class Env
{
    public const string IdentityVar = "APICENTER_TEST_IDENTITY_DB", MySqlVar = "APICENTER_TEST_MYSQL";
    public static string? Identity => Environment.GetEnvironmentVariable(IdentityVar);
    public static string? MySql => Environment.GetEnvironmentVariable(MySqlVar);
    public static bool HasIdentityDb => !string.IsNullOrWhiteSpace(Identity);
    public static bool HasMySql => !string.IsNullOrWhiteSpace(MySql);
    public static bool HasBoth => HasIdentityDb && !string.IsNullOrWhiteSpace(MySql);
}

public sealed class NeedsIdentityDbFact : FactAttribute
{
    public NeedsIdentityDbFact([System.Runtime.CompilerServices.CallerFilePath] string? sourceFilePath = null, [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    { Skip = "Set APICENTER_TEST_IDENTITY_DB (throwaway SQL Server) to run."; SkipUnless = nameof(Env.HasIdentityDb); SkipType = typeof(Env); }
}

public sealed class NeedsIdentityAndMySqlFact : FactAttribute
{
    public NeedsIdentityAndMySqlFact([System.Runtime.CompilerServices.CallerFilePath] string? sourceFilePath = null, [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    { Skip = "Set APICENTER_TEST_IDENTITY_DB and APICENTER_TEST_MYSQL (throwaway servers) to run."; SkipUnless = nameof(Env.HasBoth); SkipType = typeof(Env); }
}

/// <summary>The real Program with test configuration. Keys are random per run and never leave the process.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public string? IdentityCs { get; init; }
    public string? SampleCs { get; init; }
    public bool WithSample { get; init; } = true;

    static ApiFactory()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Testing");
        Environment.SetEnvironmentVariable("APICENTER_PII_KEY", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Environment.SetEnvironmentVariable("APICENTER_EMAIL_HASH_KEY", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Environment.SetEnvironmentVariable("APICENTER_VERSION_KEY", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        // UseSetting, not ConfigureAppConfiguration: Program reads RateLimit:* and Workers:Enabled before Build(),
        // and only host settings are visible that early under minimal hosting
        foreach (var (k, v) in new Dictionary<string, string>
        {
            ["ConnectionStrings:Identity"] = IdentityCs ?? "Server=unit-test-placeholder;Database=x;Integrated Security=true;Connect Timeout=1",
            ["ConnectionStrings:Sample"] = string.IsNullOrEmpty(SampleCs) ? "Server=127.0.0.1;Port=1;Database=none;User ID=none;Password=none" : SampleCs,
            ["ConnectionStrings:Attendtrack"] = "Server=127.0.0.1;Port=1;Database=none;User ID=none;Password=none",
            ["ConnectionStrings:HrLabor"] = "Server=127.0.0.1;Port=1;Database=none;User ID=none;Password=none",
            ["ConnectionStrings:ToyoRecruitment"] = "Server=127.0.0.1;Port=1;Database=none;User ID=none;Password=none",
            ["Workers:Enabled"] = "false",
            ["Logging:Directory"] = Path.Combine(Path.GetTempPath(), "apicenter-tests-logs"),
            ["RateLimit:AuthPerIpPerMinute"] = "1000",
            ["Auth:LockoutMaxAttempts"] = "5",
            ["Auth:AccountLockoutMaxAttempts"] = "5",
            ["Auth:LockoutPerIpMaxAttempts"] = "5",
            ["Auth:ResetMinMilliseconds"] = "0",
            ["Modules:Sample:ApprovalWrites"] = "true",
        }) builder.UseSetting(k, v);
        builder.ConfigureServices((ctx, s) => { if (WithSample) ModuleHost.Register(s, ctx.Configuration, SampleModule.Definition); });
    }

    public HttpClient Bearer(string accessToken)
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return c;
    }
}

public static class Json
{
    public static async Task<JsonElement> Body(this HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    public static StringContent Body(object o) => new(JsonSerializer.Serialize(o), System.Text.Encoding.UTF8, "application/json");

    public static Task<HttpResponseMessage> PostJson(this HttpClient c, string url, object body) => c.PostAsJsonAsync(url, body);
}
