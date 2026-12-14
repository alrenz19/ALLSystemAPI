// Generated once from db-schema/toyo_recruitment.sql + deploy/sql/mysql-grants.wave1.template.sql + DATABASE_SCHEMA.md (S marks). Edit by hand from here.
// ONLY granted columns (classes N, P, S) exist here: G and X columns are deliberately absent (column-level grants).
using System.ComponentModel.DataAnnotations.Schema;
using APICenter.Modules.Kit;

namespace APICenter.Modules.ToyoRecruitment;

[Table("academic_level")]
internal sealed class AcademicLevel
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public int HighestOrder { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public bool? Removed { get; set; }
}

[Table("job_information_source")]
internal sealed class JobInformationSource
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public bool? Removed { get; set; }
}

[Table("positions")]
internal sealed class Positions
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
    public string? Location { get; set; }
    public string? Type { get; set; }
    public string? Department { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

[Table("recruitment_stages")]
internal sealed class RecruitmentStages
{
    public long Id { get; set; }
    public string StageName { get; set; } = "";
    public int StageOrder { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public bool? Removed { get; set; }
}

[Table("roles")]
internal sealed class Roles
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public bool? Removed { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

[Table("personnel_holidays")]
internal sealed class PersonnelHolidays
{
    public long Id { get; set; }
    public DateOnly HolidayDate { get; set; }
    public string? Description { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("assessments")]
internal sealed class Assessments
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public int TimeAllocated { get; set; }
    public string TimeUnit { get; set; } = "";
    public long CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool? Removed { get; set; }
}

[Table("hr_staff")]
internal sealed class HrStaff
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string? FullName { get; set; }
    public string? Department { get; set; }
    public string? Position { get; set; }
    public string? ContactEmail { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public bool? Removed { get; set; }
    public string? JobOfferRole { get; set; }
    public bool MaySignForPresident { get; set; }
}

[Table("applicants")]
internal sealed class Applicants
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string? FullName { get; set; }
    public string? Email { get; set; }
    [S] public string? Phone { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateOnly? UploadedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    [S] public DateOnly? BirthDate { get; set; }
    [S] public string? PlaceOfBirth { get; set; }
    [S] public string? CivilStatus { get; set; }
    public long? JobInfoId { get; set; }
    public string? JobSourcesOthers { get; set; }
    public string? PositionDesired { get; set; }
    [S] public string? PresentAddress { get; set; }
    [S] public int? PreZipCode { get; set; }
    [S] public string? ProvincialAddress { get; set; }
    [S] public int? ProZipCode { get; set; }
    [S] public string? Religion { get; set; }
    [S] public int? Age { get; set; }
    public string? Sex { get; set; }
    [S] public string? MaritalStatus { get; set; }
    [S] public string? Nationality { get; set; }
    [S] public string? DesiredSalary { get; set; }
    public string? StartAsap { get; set; }
    public bool? InActive { get; set; }
    public bool? Removed { get; set; }
}

[Table("applicant_pipeline")]
internal sealed class ApplicantPipeline
{
    public long Id { get; set; }
    public long ApplicantId { get; set; }
    public long CurrentStageId { get; set; }
    public long UpdatedByUserId { get; set; }
    [S] public string? Note { get; set; }
    [S] public string? Comments { get; set; }
    public string Platforms { get; set; } = "";
    [Column(TypeName = "datetime")] public DateTime ScheduleDate { get; set; } // the only mapped `datetime`: app wall-clock time (Modules:ToyoRecruitment:TimeZone)
    public DateTime UpdatedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool? Removed { get; set; }
}

[Table("applicant_pipeline_score")]
internal sealed class ApplicantPipelineScore
{
    public long Id { get; set; }
    public long ApplicantPipelineId { get; set; }
    public int? InterviewerId { get; set; }
    [Column(TypeName = "decimal(6,2)"), S] public decimal? RawScore { get; set; }
    [Column(TypeName = "decimal(6,2)"), S] public decimal? OverallScore { get; set; }
    [JsonCol, S] public string? ScoreDetails { get; set; }
    [S] public string? Comments { get; set; }
    [S] public string? Decision { get; set; }
    public string Type { get; set; } = "";
    public bool Removed { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("applicant_assessments")]
internal sealed class ApplicantAssessments
{
    public int Id { get; set; }
    public long ApplicantId { get; set; }
    public long AssessmentId { get; set; }
    public long AssignedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? Status { get; set; }
    public bool? Removed { get; set; }
    public DateTime? StartedAt { get; set; }
}

[Table("assessment_results")]
internal sealed class AssessmentResults
{
    public long Id { get; set; }
    public long ApplicantId { get; set; }
    public long AssessmentId { get; set; }
    [Column(TypeName = "decimal(6,2)"), S] public decimal? Score { get; set; }
    public string? Status { get; set; }
    public long? ReviewedByUserId { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public bool? Removed { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

[Table("applicant_stage_skips")]
internal sealed class ApplicantStageSkips
{
    public long Id { get; set; }
    public long? ApplicantId { get; set; }
    public long? ApplicantPipelineId { get; set; }
    public long? FromStageId { get; set; }
    public long? ToStageId { get; set; }
    public string? Direction { get; set; }
    [S] public string? Reason { get; set; }
    public DateOnly? EffectiveDate { get; set; }
    public long? SkippedByUserId { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public byte? Removed { get; set; }
}

[Table("participants")]
internal sealed class Participants
{
    public long Id { get; set; }
    public long ApplicantPipelineId { get; set; }
    public string Name { get; set; } = "";
    public int? UserId { get; set; }
    public string? ListOrder { get; set; }
    public string? PanelRole { get; set; }
    public byte Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public bool Removed { get; set; }
}

[Table("endorsements")]
internal sealed class Endorsements
{
    public long Id { get; set; }
    public long ApplicantPipelineId { get; set; }
    public long ApplicantId { get; set; }
    public long HrEndorsedBy { get; set; }
    public DateOnly ProposedDate { get; set; }
    public TimeSpan ProposedTime { get; set; }
    public string Mode { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime HrEndorsedAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool Removed { get; set; }
    public long? SkipId { get; set; }
}

[Table("endorsement_responses")]
internal sealed class EndorsementResponses
{
    public long Id { get; set; }
    public long EndorsementId { get; set; }
    public long? InterviewerId { get; set; }
    public long? ParticipantId { get; set; }
    public string ParticipantName { get; set; } = "";
    public string ParticipantEmail { get; set; } = "";
    public string? ListOrder { get; set; }
    public string? PanelRole { get; set; }
    public string Response { get; set; } = "";
    public DateOnly? ProposedDate { get; set; }
    public TimeSpan? ProposedTime { get; set; }
    [S] public string? Comments { get; set; }
    public string? Result { get; set; }
    [S] public string? ResultComments { get; set; }
    public DateTime? ResultAt { get; set; }
    public DateTime? RespondedAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool Removed { get; set; }
    public long? SkipId { get; set; }
}

[Table("personnel_requests")]
internal sealed class PersonnelRequests
{
    public long Id { get; set; }
    public string? RequesterEmployeeId { get; set; }
    public string? RequesterName { get; set; }
    public string? RequesterEmail { get; set; }
    public string? RequesterPosition { get; set; }
    public string? RequesterDivision { get; set; }
    public string? RequesterSection { get; set; }
    public string? RequisitionControlNo { get; set; }
    public long? SeriesNumber { get; set; }
    [Column("version")] public int Revision { get; set; }
    public DateTime? ControlNoIssuedAt { get; set; }
    public string Status { get; set; } = "";
    public DateTime? SubmittedAt { get; set; }
    public string? FactoryType { get; set; }
    public bool DeviceFactory { get; set; }
    public bool MedicalFactory { get; set; }
    public DateOnly? DateRequested { get; set; }
    public string? Division { get; set; }
    public string? JobTitle { get; set; }
    public string? Section { get; set; }
    public string? GroupArea { get; set; }
    public long? NoOfPersonnel { get; set; }
    public string? NatureOfRequest { get; set; }
    public DateOnly? AnticipatedStartDate { get; set; }
    public string? OtherAttributes { get; set; }
    public string? Reasons { get; set; }
    public string? JobQualifications { get; set; }
    public string? EducationalRequirement { get; set; }
    public string? WorkExperience { get; set; }
    public string? KnowledgeSkillsCompetencies { get; set; }
    public string? JobDescription { get; set; }
    public string? RequestedBySupervisor { get; set; }
    public string? RequestedBySupervisorId { get; set; }
    public string? RequestedBySupervisorEmail { get; set; }
    public string? RequestedByDivisionManager { get; set; }
    public string? RequestedByDivisionManagerId { get; set; }
    public string? RequestedByDivisionManagerEmail { get; set; }
    public string? RequestedByFactoryManager { get; set; }
    public string? RequestedByFactoryManagerId { get; set; }
    public string? RequestedByFactoryManagerEmail { get; set; }
    public string? NotedByHrSupervisor { get; set; }
    public string? NotedByAssistantDivisionManager { get; set; }
    public string? NotedByAdminManager { get; set; }
    public string? ApprovedByVp { get; set; }
    public string? ApprovedByPresident { get; set; }
    public byte? CurrentApprovalStep { get; set; }
    public DateTime? ApprovalCompletedAt { get; set; }
    public DateTime? HrAcknowledgedAt { get; set; }
    public string? HrAcknowledgedByName { get; set; }
    public int? HrActualHires { get; set; }
    public DateOnly? HrDateHired { get; set; }
    public string? HrRemarks { get; set; }
    public string? HrProcessedByName { get; set; }
    public DateTime? HrProcessedAt { get; set; }
    public DateTime? HrCompletedAt { get; set; }
    public string? HrCompletedByName { get; set; }
    public string? FunnelJobLevel { get; set; }
    public string? FunnelRoleType { get; set; }
    [JsonCol] public string? FunnelHireDetails { get; set; }
    public string? FunnelAnalysis { get; set; }
    public string? FunnelUpdatedByName { get; set; }
    public DateTime? FunnelUpdatedAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool IsTest { get; set; }
}

[Table("personnel_request_attachments")]
internal sealed class PersonnelRequestAttachments
{
    public long Id { get; set; }
    public long PersonnelRequestId { get; set; }
    public string OriginalName { get; set; } = "";
    public string? MimeType { get; set; }
    public long SizeBytes { get; set; }
    public string? UploadedByName { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("employee_transfers")]
internal sealed class EmployeeTransfers
{
    public long Id { get; set; }
    public string? RequesterEmployeeId { get; set; }
    public string? RequesterName { get; set; }
    public string? RequesterEmail { get; set; }
    public string? RequesterPosition { get; set; }
    public string? RequesterDivision { get; set; }
    public string? RequesterSection { get; set; }
    public string? TransferControlNo { get; set; }
    public long? SeriesNumber { get; set; }
    [Column("version")] public int Revision { get; set; }
    public DateTime? ControlNoIssuedAt { get; set; }
    public string Status { get; set; } = "";
    public DateTime? SubmittedAt { get; set; }
    public DateOnly? DateRequested { get; set; }
    public string? TransferType { get; set; }
    [JsonCol] public string? Reasons { get; set; }
    public string? ReasonOther { get; set; }
    public string? TransferDetails { get; set; }
    public bool? AffectsOrgChart { get; set; }
    public DateOnly? EffectiveDate { get; set; }
    public string? FromDepartmentFactory { get; set; }
    public string? ToDepartmentFactory { get; set; }
    public string? EndorsedBySectionHead { get; set; }
    public string? EndorsedBySectionHeadId { get; set; }
    public string? EndorsedBySectionHeadEmail { get; set; }
    public string? EndorsedByDivisionManager { get; set; }
    public string? EndorsedByDivisionManagerId { get; set; }
    public string? EndorsedByDivisionManagerEmail { get; set; }
    public string? AcceptedBySectionHead { get; set; }
    public string? AcceptedBySectionHeadId { get; set; }
    public string? AcceptedBySectionHeadEmail { get; set; }
    public string? AcceptedByDivisionManager { get; set; }
    public string? AcceptedByDivisionManagerId { get; set; }
    public string? AcceptedByDivisionManagerEmail { get; set; }
    public string? ApprovedByManager { get; set; }
    public string? ApprovedByManagerId { get; set; }
    public string? ApprovedByManagerEmail { get; set; }
    public string? ApprovedByAdminManager { get; set; }
    public string? ApprovedByAdminManagerId { get; set; }
    public string? ApprovedByAdminManagerEmail { get; set; }
    public string? ConfirmedByVp { get; set; }
    public string? ApprovedByPresident { get; set; }
    public byte? CurrentApprovalStep { get; set; }
    public DateTime? ApprovalCompletedAt { get; set; }
    public DateTime? HrReceivedAt { get; set; }
    public string? HrReceivedByName { get; set; }
    public DateTime? HrSupervisorCheckedAt { get; set; }
    public string? HrSupervisorCheckedByName { get; set; }
    public string? HrRemarks { get; set; }
    public DateTime? HrCompletedAt { get; set; }
    public string? HrCompletedByName { get; set; }
    public DateTime? HrAsstManagerCheckedAt { get; set; }
    public string? HrAsstManagerCheckedByName { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool IsTest { get; set; }
}

[Table("employee_transfer_employees")]
internal sealed class EmployeeTransferEmployees
{
    public long Id { get; set; }
    public long EmployeeTransferId { get; set; }
    public byte LineNo { get; set; }
    public string? EmployeeId { get; set; }
    public string? FullName { get; set; }
    public string? Gender { get; set; }
    public string? JobPosition { get; set; }
    public string? EmploymentStatus { get; set; }
    public string? FromDivision { get; set; }
    public string? FromSection { get; set; }
    public string? FromGroup { get; set; }
    public string? FromArea { get; set; }
    public string? ToDivision { get; set; }
    public string? ToSection { get; set; }
    public string? ToGroup { get; set; }
    public string? ToArea { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public string? AcknowledgedName { get; set; }
    public string? AcknowledgedRecordedByName { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("employee_transfer_monitoring_rows")]
internal sealed class EmployeeTransferMonitoringRows
{
    public long Id { get; set; }
    public string Source { get; set; } = "";
    public long? EmployeeTransferId { get; set; }
    public long? EmployeeTransferEmployeeId { get; set; }
    public string? RecordControlNo { get; set; }
    public string? EmployeeId { get; set; }
    public string? LastName { get; set; }
    public string? FirstName { get; set; }
    public string? MiddleInitial { get; set; }
    public string? Suffix { get; set; }
    public string? Position { get; set; }
    public string? EmploymentStatus { get; set; }
    public string? Gender { get; set; }
    public string? Factory { get; set; }
    public string? FromFactory { get; set; }
    public string? FromDivision { get; set; }
    public string? FromSection { get; set; }
    public string? FromGroup { get; set; }
    public string? FromArea { get; set; }
    public string? ToFactory { get; set; }
    public string? ToDivision { get; set; }
    public string? ToSection { get; set; }
    public string? ToGroup { get; set; }
    public string? ToArea { get; set; }
    public string? TransferType { get; set; }
    public string? Reason { get; set; }
    public DateOnly? EffectiveDate { get; set; }
    public DateOnly? HrisUpdatedOn { get; set; }
    public string? JobDescriptionStatus { get; set; }
    public string? MonthTransferred { get; set; }
    public string? UpdatedByName { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool IsTest { get; set; }
}

[Table("disposition")]
internal sealed class Disposition
{
    public int Id { get; set; }
    public int ApplicantPipelineId { get; set; }
    public string ListOrder { get; set; } = "";
    public int AdminId { get; set; }
    public byte Status { get; set; }
    public byte Removed { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

[Table("disposition_approvers")]
internal sealed class DispositionApprovers
{
    public int Id { get; set; }
    public int DispositionId { get; set; }
    public int UserId { get; set; }
    public string Email { get; set; } = "";
    public string Role { get; set; } = "";
    public int RoleOrder { get; set; }
    public string? Status { get; set; }
    public string? Remarks { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? RejectedAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool Removed { get; set; }
    public long? SkipId { get; set; }
    public int? SignedByUserId { get; set; }
    public bool SignedOnBehalf { get; set; }
}

[Table("final_dispositions")]
internal sealed class FinalDispositions
{
    public int Id { get; set; }
    public int ApplicantId { get; set; }
    public DateOnly DateHired { get; set; }
    public string DivSection { get; set; } = "";
    public string Position { get; set; } = "";
    [Column(TypeName = "decimal(10,2)"), S] public decimal BasicWage { get; set; }
    [S] public string? SalaryBasis { get; set; }
    [Column(TypeName = "decimal(10,2)"), S] public decimal? Allowances { get; set; }
    [S] public string? AllowanceType { get; set; }
    [Column(TypeName = "decimal(10,2)"), S] public decimal TotalWage { get; set; }
    public string? Status { get; set; }
    public int? CurrentApprovalOrder { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool Removed { get; set; }
    public long? SkipId { get; set; }
}

[Table("job_offers")]
internal sealed class JobOffers
{
    public long Id { get; set; }
    public long HrId { get; set; }
    public long ApplicantId { get; set; }
    public string Position { get; set; } = "";
    [S] public string? OfferDetails { get; set; }
    public string Status { get; set; } = "";
    public long? ApprovedByUserId { get; set; }
    public long? ManagementId { get; set; }
    public long? FmId { get; set; }
    public DateTime? MngtApprovedAt { get; set; }
    public DateTime? FmApprovedAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    [S] public string? DeclinedReason { get; set; }
    public string? DocumentType { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool Removed { get; set; }
    public long? SkipId { get; set; }
    public long? ReviewById { get; set; }
    public DateTime? ReviewedAt { get; set; }
}

[Table("personnel_approval_tokens")]
internal sealed class PersonnelApprovalTokens
{
    public long Id { get; set; }
    public long PersonnelRequestId { get; set; }
    public byte Step { get; set; }
    public string ApproverType { get; set; } = "";
    public string? ApproverEmployeeId { get; set; }
    public string? ApproverEmail { get; set; }
    public string? SignedByEmployeeId { get; set; }
    public string Status { get; set; } = "";
    public DateTime? ExpiresAt { get; set; }
}

[Table("employee_transfer_approval_tokens")]
internal sealed class EmployeeTransferApprovalTokens
{
    public long Id { get; set; }
    public long EmployeeTransferId { get; set; }
    public byte Step { get; set; }
    public string ApproverType { get; set; } = "";
    public string? ApproverEmployeeId { get; set; }
    public string? ApproverEmail { get; set; }
    public string? SignedByEmployeeId { get; set; }
    public string Status { get; set; } = "";
    public DateTime? ExpiresAt { get; set; }
}

[Table("users")]
internal sealed class Users
{
    public long Id { get; set; }
    public long RoleId { get; set; }
    public int? CompanyId { get; set; }
    public bool? Removed { get; set; }
}
