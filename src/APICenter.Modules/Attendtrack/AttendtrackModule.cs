using System.Globalization;
using APICenter.Modules.Kit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Modules.Attendtrack;

/// <summary>attendtrack (MySQL, Laravel). Wave 1: read-only, 9 resources + approvals inbox. All time columns are `timestamp`,
/// read as UTC (session time_zone '+00:00'). Modules:Attendtrack:TimeZone (default UTC) only applies to `datetime` columns.</summary>
public static class AttendtrackModule
{
    public const string Code = "attendtrack", Key = "Attendtrack";

    public static readonly ModuleDefinition Definition = new(Code, Key, AddServices, Map, typeof(AttendtrackApprovalSource), AuditReads: true);

    private static void AddServices(IServiceCollection s, IConfiguration c)
    {
        AttendtrackDb.Zone = LegacyDb.TimeZoneOr(c, Key, "UTC");
        LegacyDb.Add<AttendtrackDb>(s, c, Key);
    }

    private static void Map(RouteGroupBuilder g)
    {
        const string Org = "departmentFactory=DepartmentFactory division=Division section=Section groupName=GroupName area=Area";
        g.MapRead<EmployeeProfiles, AttendtrackDb>(Code, new("employee_profiles",
            filters: $"employeeId=EmployeeId bioId=BioId astNo=AstNo status=Status contractStatus=ContractStatus costCenter=CostCenter lastName~LastName {Org}",
            sorts: "Id LastName EmployeeId", order: "LastName"));
        // list needs a person: attendance_date alone has no index (employeeId is resolved to userId through the unique users.employee_id)
        g.MapRead<AttendanceRecords, AttendtrackDb>(Code, new("attendance_records",
            filters: "userId=UserId dateFrom>=AttendanceDate@userId dateTo<=AttendanceDate@userId",
            sorts: "AttendanceDate@userId Id", order: "-AttendanceDate -Id", require: "userId") { Prepare = ResolveEmployee });
        g.MapRead<Schedules, AttendtrackDb>(Code, new("schedules",
            filters: "userId=UserId dateFrom>=WorkDate@userId dateTo<=WorkDate@userId",
            sorts: "WorkDate@userId Id", order: "-WorkDate -Id", require: "userId") { Prepare = ResolveEmployee });
        g.MapRead<RequestForms, AttendtrackDb>(Code, new("request_forms",
            filters: $"formType=FormType dateFrom>=DateFiled@formType dateTo<=DateFiled@formType status=Status reference=Reference requestNumber=RequestNumber filedBy=FiledBy {Org}",
            sorts: "Id DateFiled@formType", order: "-Id"));
        g.MapRead<RequestFormCheckers, AttendtrackDb>(Code, new("request_form_checkers",
            filters: "requestFormId=RequestFormId employeeId=EmployeeId email=Email", sorts: "Position Id", order: "Position"));
        g.MapRead<RequestFormItems, AttendtrackDb>(Code, new("request_form_items",
            filters: "requestFormId=RequestFormId", sorts: "Id", order: "RowIndex"));
        g.MapRead<RequestFormHistories, AttendtrackDb>(Code, new("request_form_histories", // the table grows without bound: a form id is required
            filters: "requestFormId=RequestFormId", sorts: "CreatedAt@requestFormId Id", order: "-CreatedAt", require: "requestFormId"));
        g.MapRead<ScheduleChangeBatches, AttendtrackDb>(Code, new("schedule_change_batches",
            filters: "batchReference=BatchReference filedBy=FiledBy reviewedBy=ReviewedBy", sorts: "Id", order: "-Id"));
        g.MapRead<ScheduleChangeItems, AttendtrackDb>(Code, new("schedule_change_items",
            filters: "batchId=BatchId userId=UserId changeType=ChangeType", sorts: "Id WorkDate@userId", order: "Id"));
    }

    private static async Task<IQueryCollection> ResolveEmployee(IQueryCollection q, DbContext db, CancellationToken ct)
    {
        if (!q.TryGetValue("employeeId", out var raw)) return q;
        var emp = raw.ToString().Trim();
        if (q.ContainsKey("userId") || emp.Length is 0 or > 100) throw ApiProblem.Invalid("employeeId", "give userId or employeeId (one value, at most 100 characters)");
        var uid = await db.Set<Users>().AsNoTracking().Where(u => u.EmployeeId == emp).Select(u => (long?)u.Id).FirstOrDefaultAsync(ct);
        var d = q.Where(k => k.Key != "employeeId").ToDictionary(k => k.Key, k => k.Value);
        d["userId"] = (uid ?? -1).ToString(CultureInfo.InvariantCulture); // unknown employee: no rows, never "all rows"
        return new QueryCollection(d);
    }
}

internal sealed class AttendtrackDb(DbContextOptions<AttendtrackDb> options) : DbContext(options)
{
    internal static TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;
    protected override void OnModelCreating(ModelBuilder mb) =>
        LegacyDb.MapEntities(mb, typeof(AttendtrackDb).Assembly, "APICenter.Modules.Attendtrack", Zone);
}
