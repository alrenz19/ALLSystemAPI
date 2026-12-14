using APICenter.Modules.Kit;

namespace APICenter.Api.Infrastructure;

/// <summary>Small host-level decisions kept as pure functions so they can be tested.</summary>
public static class HostPolicy
{
    /// <summary>Swagger/OpenAPI JSON only in Development (it is anonymous and lists every route).</summary>
    public static bool OpenApiEnabled(IHostEnvironment env) => env.IsDevelopment();

    /// <summary>True when no management port is configured (Development/Testing) or the connection arrived on that port.</summary>
    public static bool OnManagementPort(int localPort, string? mgmtPort) =>
        string.IsNullOrWhiteSpace(mgmtPort) || (int.TryParse(mgmtPort, out var p) && p == localPort);
}

public static class StartupChecks
{
    /// <summary>Outside Development/Testing an empty KnownProxies list makes every caller look like the gateway (per-IP limits turn into one shared bucket).</summary>
    public static void RequireKnownProxies(IHostEnvironment env, string? knownProxies)
    {
        if (env.IsDevelopment() || env.IsEnvironment("Testing")) return;
        if (string.IsNullOrWhiteSpace(knownProxies) || !knownProxies.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any())
            throw new InvalidOperationException("ForwardedHeaders:KnownProxies is empty: set the gateway IPs (ForwardedHeaders__KnownProxies).");
    }

    /// <summary>
    /// Row-version HMAC key (APICENTER_VERSION_KEY, base64 of at least 32 bytes). Required outside Development/Testing: fail fast.
    /// In Development/Testing a missing key falls back to a random per-process key (Kit RowVersion).
    /// </summary>
    public static void RequireVersionKey(IHostEnvironment env, string? base64)
    {
        if (RowVersion.ParseKey(base64) is { } key) { RowVersion.UseKey(key); return; }
        if (env.IsDevelopment() || env.IsEnvironment("Testing")) return;
        throw new InvalidOperationException($"{RowVersion.KeyVariable} is not set: the row-version HMAC needs a server key.");
    }

    /// <summary>True when one of the addresses Kestrel really bound (https://*:7444, http://[::]:7444, ...) uses the management port.</summary>
    public static bool MgmtPortBound(string? mgmtPort, IEnumerable<string> boundAddresses) =>
        int.TryParse(mgmtPort, out var p) && boundAddresses.Any(a => int.TryParse(a[(a.LastIndexOf(':') + 1)..].TrimEnd('/'), out var bound) && bound == p);
}

public static class ApprovalPolicy
{
    /// <summary>Approve/reject routes are mapped only when Modules:{key}:ApprovalWrites is true. Default false.</summary>
    public static bool WritesEnabled(IConfiguration config, string moduleKey) => config.GetValue<bool>($"Modules:{moduleKey}:ApprovalWrites");
}

/// <summary>Pads an operation to a minimum duration so a known and an unknown account take the same time.</summary>
public static class TimingFloor
{
    public static async Task PadAsync(System.Diagnostics.Stopwatch started, TimeSpan floor, CancellationToken ct)
    {
        var left = floor - started.Elapsed;
        if (left > TimeSpan.Zero) await Task.Delay(left, ct);
    }
}

/// <summary>Machine (client-credentials) read on systems that hold plaintext personal data needs an explicit per-module opt-in.</summary>
public static class MachineReadPolicy
{
    // legacy systems with plaintext PII (ARCHITECTURE section 4), by system code
    internal static readonly string[] PiiSystems = ["hr-labor", "toyo_recruitment", "laravel_expat", "attendtrack"];

    public static bool IsPiiSystem(string code) => PiiSystems.Contains(code, StringComparer.Ordinal);

    /// <summary>`moduleKey` is the compiled module's Key (PascalCase) used in Modules__{key}__AllowMachineRead.</summary>
    public static bool Allowed(IConfiguration config, string systemCode, string moduleKey) =>
        !IsPiiSystem(systemCode) || config.GetValue<bool>($"Modules:{moduleKey}:AllowMachineRead");

    /// <summary>Scope names ("{code}:read") that a client-credentials client may not hold yet.</summary>
    public static IEnumerable<string> Blocked(IConfiguration config, IEnumerable<string> scopes, IEnumerable<ModuleDefinition> modules) =>
        scopes.Where(s =>
        {
            var code = s.Split(':', 2)[0];
            return !Allowed(config, code, modules.FirstOrDefault(m => m.Code == code)?.Key ?? code);
        });
}
