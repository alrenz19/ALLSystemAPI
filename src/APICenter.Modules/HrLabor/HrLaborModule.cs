using APICenter.Modules.Kit;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Modules.HrLabor;

/// <summary>
/// hr-labor (MySQL, Laravel). Wave 1: read-only, 19 resources + approvals inbox. All time columns are `timestamp`,
/// read as UTC (session time_zone '+00:00'). Modules:HrLabor:TimeZone (default UTC) only applies to `datetime` columns.
/// The seven disciplinary resources need {system}:sensitive as a whole (403 and an audit row without it).
/// varchar date columns of basic_profile are never filtered or sorted.
/// </summary>
public static class HrLaborModule
{
    public const string Code = "hr-labor", Key = "HrLabor";

    public static readonly ModuleDefinition Definition = new(Code, Key, AddServices, Map, typeof(HrLaborApprovalSource), AuditReads: true, LegacyIdRule: LegacyIds.CanonicalInt); // int employee id

    private static void AddServices(IServiceCollection s, IConfiguration c)
    {
        HrLaborDb.Zone = LegacyDb.TimeZoneOr(c, Key, "UTC");
        s.AddHttpContextAccessor(); // the inbox title depends on the caller's :sensitive scope
        LegacyDb.Add<HrLaborDb>(s, c, Key);
    }

    private static void Map(RouteGroupBuilder g)
    {
        g.MapRead<BasicProfile, HrLaborDb>(Code, new("basic_profile",
            filters: "employeeId=EmployeeId departmentId=DepartmentId divisionId=DivisionId sectionId=SectionId groupId=GroupId areaId=AreaId costCenterId=CostCenterId reportsTo=ReportsTo lastName~LastName departmentFactory=DepartmentFactory division=Division section=Section position=Position",
            sorts: "Id EmployeeId LastName", order: "LastName FirstName"));
        g.MapRead<ContactDetails, HrLaborDb>(Code, new("contact_details", filters: "employeeId=EmployeeId lastName~LastName", sorts: "Id EmployeeId", order: "Id"));
        g.MapRead<Department, HrLaborDb>(Code, new("department", sorts: "Id", order: "Id"));
        g.MapRead<Division, HrLaborDb>(Code, new("division", filters: "departmentId=DepartmentId headEmployeeId=HeadEmployeeId", sorts: "Id", order: "Id"));
        g.MapRead<Section, HrLaborDb>(Code, new("section", filters: "divisionId=DivisionId headEmployeeId=HeadEmployeeId", sorts: "Id", order: "Id"));
        g.MapRead<Group, HrLaborDb>(Code, new("group", filters: "sectionId=SectionId headEmployeeId=HeadEmployeeId", sorts: "Id", order: "Id"));
        g.MapRead<Area, HrLaborDb>(Code, new("area", filters: "groupId=GroupId headEmployeeId=HeadEmployeeId", sorts: "Id", order: "Id"));
        g.MapRead<CostCenter, HrLaborDb>(Code, new("cost_center", filters: "areaId=AreaId headEmployeeId=HeadEmployeeId", sorts: "Id", order: "Id"));
        g.MapRead<CocViolations, HrLaborDb>(Code, new("coc_violations", sorts: "Id", order: "Id"));
        g.MapRead<Violations, HrLaborDb>(Code, new("violations", sorts: "Id", order: "Id"));
        g.MapRead<NotedByMatrix, HrLaborDb>(Code, new("noted_by_matrix",
            filters: "departmentFactory=DepartmentFactory division=Division section=Section group=Group jobLevel=JobLevel", sorts: "Id", order: "Id"));
        var signatoryIds = string.Join(' ', typeof(SignatoryList).GetProperties().Where(p => p.Name != "Id" && p.Name.EndsWith("Id", StringComparison.Ordinal))
            .Select(p => $"{char.ToLowerInvariant(p.Name[0])}{p.Name[1..]}={p.Name}"));
        g.MapRead<SignatoryList, HrLaborDb>(Code, new("signatory_list", filters: "department=Department " + signatoryIds, sorts: "Id", order: "Id"));

        // disciplinary data: the whole resource is sensitive. Table `approvals` is exposed as /case_approvals: /approvals is the reserved inbox route.
        g.MapRead<Approvals, HrLaborDb>(Code, new("case_approvals", filters: "caseNumber=CaseNumber username=Username assignee=Assignee level=Level", sorts: "Id", order: "-Id")
        {
            SensitiveOnly = true,
            Description = "Rows of the hr-labor table `approvals` (one row per disciplinary case and its approval stage). Exposed as /case_approvals because /approvals is the reserved inbox route. Needs hr-labor:sensitive.",
        });
        g.MapRead<DisciplinaryReport, HrLaborDb>(Code, new("disciplinary_report", filters: "employeeId=EmployeeId", sorts: "Id", order: "-Id") { SensitiveOnly = true });
        g.MapRead<DisciplinaryReportApprovals, HrLaborDb>(Code, new("disciplinary_report_approvals",
            filters: "disciplinaryReportId=DisciplinaryReportId approverId=ApproverId", sorts: "Id LevelOrder@disciplinaryReportId", order: "DisciplinaryReportId LevelOrder") { SensitiveOnly = true });
        g.MapRead<DisciplinaryCases, HrLaborDb>(Code, new("disciplinary_cases",
            filters: "caseNumber=CaseNumber employeeId=EmployeeId violationId=ViolationId uploadedBy=UploadedBy uploadedFrom>=UploadedAt uploadedTo<=UploadedAt",
            sorts: "Id UploadedAt", order: "-UploadedAt -Id") { SensitiveOnly = true });
        g.MapRead<ViolationCases, HrLaborDb>(Code, new("violation_cases", sorts: "Id", order: "-Id") { SensitiveOnly = true }); // PK is the only index: no filter
        g.MapRead<WarningUploads, HrLaborDb>(Code, new("warning_uploads", filters: "caseNumber=CaseNumber username=Username uploader=Uploader", sorts: "Id", order: "-Id") { SensitiveOnly = true });
        g.MapRead<CaseActivities, HrLaborDb>(Code, new("case_activities",
            filters: "caseNumber=CaseNumber createdFrom>=CreatedAt createdTo<=CreatedAt", sorts: "CreatedAt Id", order: "-CreatedAt") { SensitiveOnly = true });
    }
}

internal sealed class HrLaborDb(DbContextOptions<HrLaborDb> options) : DbContext(options)
{
    internal static TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;
    protected override void OnModelCreating(ModelBuilder mb) =>
        LegacyDb.MapEntities(mb, typeof(HrLaborDb).Assembly, "APICenter.Modules.HrLabor", Zone);
}
