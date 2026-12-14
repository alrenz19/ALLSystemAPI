using APICenter.Modules.Kit;

namespace APICenter.Api;

/// <summary>Hand-written, one line per module, no reflection. Wave 1: attendtrack, hr-labor, toyo_recruitment (read-only). The Sample module lives in the test project.</summary>
public static class ModuleCatalog
{
    public static readonly ModuleDefinition[] All = [
        Modules.Attendtrack.AttendtrackModule.Definition,
        Modules.HrLabor.HrLaborModule.Definition,
        Modules.ToyoRecruitment.ToyoRecruitmentModule.Definition,
        // Waves 2..n: Modules.EorderApproval.EorderApprovalModule.Definition,
    ];
}

public static class ModuleHost
{
    /// <summary>Registers a module's services, definition and approval source. Tests use it for the Sample module.</summary>
    private static readonly string[] Reserved = ["admin", "auth", "approvals", "connect", "health"];

    public static void Register(IServiceCollection services, IConfiguration config, ModuleDefinition def)
    {
        if (Reserved.Contains(def.Code)) throw new InvalidOperationException($"'{def.Code}' is a reserved route name.");
        def.AddServices(services, config);
        services.AddSingleton(def);
        if (def.ApprovalSource is not null) services.AddScoped(typeof(IApprovalSource), def.ApprovalSource);
    }
}
