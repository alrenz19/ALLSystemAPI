using APICenter.Modules.Kit;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Modules.ToyoRecruitment;

/// <summary>
/// toyo_recruitment (MySQL, Laravel). Wave 1: read-only, 26 resources + approvals inbox. `timestamp` columns are read as UTC
/// (session time_zone '+00:00'); the `datetime` column schedule_date is app time, Asia/Manila per the app's config.php (Modules:ToyoRecruitment:TimeZone).
/// Rows with removed = 1 or is_test = 1 never leave a read (global filters). No token, signature or path column is mapped.
/// </summary>
public static class ToyoRecruitmentModule
{
    public const string Code = "toyo_recruitment", Key = "ToyoRecruitment";

    public static readonly ModuleDefinition Definition = new(Code, Key, AddServices, Map, typeof(ToyoApprovalSource), AuditReads: true, LegacyIdRule: LegacyIds.CanonicalInt); // users.company_id is int

    private static void AddServices(IServiceCollection s, IConfiguration c)
    {
        ToyoDb.Zone = LegacyDb.TimeZoneOr(c, Key, "Asia/Manila");
        LegacyDb.Add<ToyoDb>(s, c, Key);
    }

    private static void Map(RouteGroupBuilder g)
    {
        // reference tables
        g.MapRead<AcademicLevel, ToyoDb>(Code, new("academic_level", sorts: "Id", order: "Id"));
        g.MapRead<JobInformationSource, ToyoDb>(Code, new("job_information_source", sorts: "Id", order: "Id"));
        g.MapRead<Positions, ToyoDb>(Code, new("positions", sorts: "Id", order: "Id"));
        g.MapRead<RecruitmentStages, ToyoDb>(Code, new("recruitment_stages", sorts: "Id", order: "Id"));
        g.MapRead<Roles, ToyoDb>(Code, new("roles", sorts: "Id", order: "Id"));
        g.MapRead<PersonnelHolidays, ToyoDb>(Code, new("personnel_holidays", filters: "holidayFrom>=HolidayDate holidayTo<=HolidayDate", sorts: "HolidayDate Id", order: "-HolidayDate"));
        g.MapRead<Assessments, ToyoDb>(Code, new("assessments", filters: "createdByUserId=CreatedByUserId", sorts: "CreatedAt Id", order: "-CreatedAt"));
        g.MapRead<HrStaff, ToyoDb>(Code, new("hr_staff", filters: "userId=UserId", sorts: "Id", order: "Id"));
        // applicant side (personal data in P and S columns)
        g.MapRead<Applicants, ToyoDb>(Code, new("applicants", filters: "userId=UserId jobInfoId=JobInfoId jobSourcesOthers=JobSourcesOthers", sorts: "Id", order: "-Id"));
        g.MapRead<ApplicantPipeline, ToyoDb>(Code, new("applicant_pipeline",
            filters: "applicantId=ApplicantId currentStageId=CurrentStageId updatedByUserId=UpdatedByUserId scheduleFrom>=ScheduleDate scheduleTo<=ScheduleDate",
            sorts: "ScheduleDate Id", order: "-ScheduleDate"));
        g.MapRead<ApplicantPipelineScore, ToyoDb>(Code, new("applicant_pipeline_score",
            filters: "applicantPipelineId=ApplicantPipelineId type=Type@applicantPipelineId", sorts: "Id", order: "ApplicantPipelineId Type CreatedAt"));
        g.MapRead<ApplicantAssessments, ToyoDb>(Code, new("applicant_assessments", filters: "applicantId=ApplicantId assessmentId=AssessmentId assignedBy=AssignedBy", sorts: "Id", order: "-Id"));
        g.MapRead<AssessmentResults, ToyoDb>(Code, new("assessment_results", filters: "applicantId=ApplicantId assessmentId=AssessmentId reviewedByUserId=ReviewedByUserId", sorts: "Id", order: "-Id"));
        g.MapRead<ApplicantStageSkips, ToyoDb>(Code, new("applicant_stage_skips", filters: "applicantId=ApplicantId", sorts: "Id", order: "-Id"));
        g.MapRead<Participants, ToyoDb>(Code, new("participants", sorts: "Id", order: "-Id")); // pipeline-id filter off: no index
        g.MapRead<Endorsements, ToyoDb>(Code, new("endorsements",
            filters: "applicantPipelineId=ApplicantPipelineId applicantId=ApplicantId hrEndorsedBy=HrEndorsedBy status=Status skipId=SkipId", sorts: "Id", order: "-Id"));
        g.MapRead<EndorsementResponses, ToyoDb>(Code, new("endorsement_responses",
            filters: "endorsementId=EndorsementId interviewerId=InterviewerId participantId=ParticipantId skipId=SkipId", sorts: "Id", order: "-Id"));
        // requests
        g.MapRead<PersonnelRequests, ToyoDb>(Code, new("personnel_requests",
            filters: "status=Status createdFrom>=CreatedAt@status createdTo<=CreatedAt@status requesterEmployeeId=RequesterEmployeeId factoryType=FactoryType requisitionControlNo=RequisitionControlNo seriesNumber=SeriesNumber",
            sorts: "Id CreatedAt@status", order: "-Id"));
        g.MapRead<PersonnelRequestAttachments, ToyoDb>(Code, new("personnel_request_attachments", filters: "personnelRequestId=PersonnelRequestId", sorts: "Id", order: "Id"));
        g.MapRead<EmployeeTransfers, ToyoDb>(Code, new("employee_transfers",
            filters: "status=Status createdFrom>=CreatedAt@status createdTo<=CreatedAt@status requesterEmployeeId=RequesterEmployeeId transferControlNo=TransferControlNo seriesNumber=SeriesNumber",
            sorts: "Id CreatedAt@status", order: "-Id"));
        g.MapRead<EmployeeTransferEmployees, ToyoDb>(Code, new("employee_transfer_employees", filters: "employeeTransferId=EmployeeTransferId", sorts: "Id", order: "LineNo"));
        g.MapRead<EmployeeTransferMonitoringRows, ToyoDb>(Code, new("employee_transfer_monitoring_rows",
            filters: "source=Source employeeTransferId=EmployeeTransferId recordControlNo=RecordControlNo employeeId=EmployeeId factory=Factory transferType=TransferType effectiveFrom>=EffectiveDate effectiveTo<=EffectiveDate monthTransferred=MonthTransferred",
            sorts: "EffectiveDate Id", order: "-EffectiveDate -Id"));
        // dispositions and offers
        g.MapRead<Disposition, ToyoDb>(Code, new("disposition", filters: "adminId=AdminId", sorts: "Id", order: "-Id")); // pipeline-id filter off: no index
        g.MapRead<DispositionApprovers, ToyoDb>(Code, new("disposition_approvers",
            filters: "dispositionId=DispositionId userId=UserId skipId=SkipId", sorts: "Id RoleOrder@dispositionId", order: "DispositionId RoleOrder"));
        g.MapRead<FinalDispositions, ToyoDb>(Code, new("final_dispositions", filters: "applicantId=ApplicantId status=Status skipId=SkipId", sorts: "Id", order: "-Id"));
        g.MapRead<JobOffers, ToyoDb>(Code, new("job_offers", filters: "applicantId=ApplicantId reviewById=ReviewById skipId=SkipId", sorts: "Id", order: "-Id"));
    }
}

internal sealed class ToyoDb(DbContextOptions<ToyoDb> options) : DbContext(options)
{
    internal static TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;
    protected override void OnModelCreating(ModelBuilder mb) =>
        LegacyDb.MapEntities(mb, typeof(ToyoDb).Assembly, "APICenter.Modules.ToyoRecruitment", Zone);
}
