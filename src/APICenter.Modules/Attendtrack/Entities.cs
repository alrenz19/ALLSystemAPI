// Generated once from db-schema/attendtrack.sql + deploy/sql/mysql-grants.wave1.template.sql + DATABASE_SCHEMA.md (S marks). Edit by hand from here.
// ONLY granted columns (classes N, P, S) exist here: G and X columns are deliberately absent (column-level grants).
using System.ComponentModel.DataAnnotations.Schema;
using APICenter.Modules.Kit;

namespace APICenter.Modules.Attendtrack;

[Table("employee_profiles")]
internal sealed class EmployeeProfiles
{
    public long Id { get; set; }
    public string Company { get; set; } = "";
    public string? DepartmentFactory { get; set; }
    public string? Division { get; set; }
    public string? Section { get; set; }
    public string? GroupName { get; set; }
    public string? Area { get; set; }
    public string? CostCenter { get; set; }
    public string? Position { get; set; }
    public string Status { get; set; } = "";
    public string? ContractStatus { get; set; }
    public DateOnly? DateHired { get; set; }
    public DateOnly? RegularizationDate { get; set; }
    public string? AstNo { get; set; }
    public string EmployeeId { get; set; } = "";
    public string? BioId { get; set; }
    public string LastName { get; set; } = "";
    public string FirstName { get; set; } = "";
    public string? MiddleName { get; set; }
    public string? Suffix { get; set; }
    public string? CompanyEmail { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("attendance_records")]
internal sealed class AttendanceRecords
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public DateOnly? AttendanceDate { get; set; }
    public TimeSpan? TimeIn { get; set; }
    public TimeSpan? TimeOut { get; set; }
    public string Status { get; set; } = "";
    public int LateMinutes { get; set; }
    public int UndertimeMinutes { get; set; }
    public string Shift { get; set; } = "";
    [S] public string? Remarks { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("schedules")]
internal sealed class Schedules
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public DateOnly WorkDate { get; set; }
    public TimeSpan TimeIn { get; set; }
    public TimeSpan TimeOut { get; set; }
    public string ShiftType { get; set; } = "";
    [Column(TypeName = "decimal(5,2)")] public decimal? OtHours { get; set; }
    [Column(TypeName = "decimal(5,2)")] public decimal? AdvOtHours { get; set; }
    public bool RestDay { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("request_forms")]
internal sealed class RequestForms
{
    public long Id { get; set; }
    public string FormType { get; set; } = "";
    public string Status { get; set; } = "";
    public string Reference { get; set; } = "";
    public string? RequestNumber { get; set; }
    public string? ShiftType { get; set; }
    [JsonCol] public string? RequestType { get; set; }
    public string? DivisionSection { get; set; }
    public string? FormDepartmentFactory { get; set; }
    public string? FormGroup { get; set; }
    public string? DepartmentFactory { get; set; }
    public string? Division { get; set; }
    public string? Section { get; set; }
    public string? GroupName { get; set; }
    public string? Area { get; set; }
    public string? CalendarType { get; set; }
    public DateOnly DateFiled { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public DateTime? StageStartedAt { get; set; }
    public long RevisionCount { get; set; }
    [S, JsonCol] public string? RevisionRequest { get; set; }
    [S, JsonCol] public string? RevisionChanges { get; set; }
    public long? FiledBy { get; set; }
    public string? RequestedBy { get; set; }
    public DateTime? RequestedBySignedAt { get; set; }
    public string? CheckedBy { get; set; }
    public string? CheckedByEmployeeId { get; set; }
    public string? CheckedByEmail { get; set; }
    public bool CheckedBySkipped { get; set; }
    public string? CheckedByDecision { get; set; }
    public DateTime? CheckedBySignedAt { get; set; }
    [S] public string? CheckedByRemarks { get; set; }
    public string? ApprovedBy { get; set; }
    public string? ApprovedByEmployeeId { get; set; }
    public string? ApprovedByEmail { get; set; }
    public string? ApprovedByDecision { get; set; }
    public DateTime? ApprovedBySignedAt { get; set; }
    [S] public string? ApprovedByRemarks { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
}

[Table("request_form_checkers")]
internal sealed class RequestFormCheckers
{
    public long Id { get; set; }
    public long RequestFormId { get; set; }
    public int Position { get; set; }
    public string Name { get; set; } = "";
    public string? EmployeeId { get; set; }
    public string? Email { get; set; }
    public string? Decision { get; set; }
    public DateTime? SignedAt { get; set; }
    [S] public string? Remarks { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("request_form_items")]
internal sealed class RequestFormItems
{
    public long Id { get; set; }
    public long RequestFormId { get; set; }
    public long RowIndex { get; set; }
    public string? EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    public DateOnly? DateFrom { get; set; }
    public DateOnly? DateTo { get; set; }
    [S] public string? Reason { get; set; }
    public string? ShiftCode { get; set; }
    public TimeSpan? DurationFrom { get; set; }
    public TimeSpan? DurationTo { get; set; }
    [Column(TypeName = "decimal(5,2)")] public decimal? OtHours { get; set; }
    public bool Acknowledged { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("request_form_histories")]
internal sealed class RequestFormHistories
{
    public long Id { get; set; }
    public long RequestFormId { get; set; }
    public string Action { get; set; } = "";
    public string? Description { get; set; }
    [S] public string? Field { get; set; }
    [S] public string? OldValue { get; set; }
    [S] public string? NewValue { get; set; }
    public string? StatusAfter { get; set; }
    public string? ActorName { get; set; }
    public string? ActorRole { get; set; }
    public long? ActorId { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("schedule_change_batches")]
internal sealed class ScheduleChangeBatches
{
    public long Id { get; set; }
    public long FiledBy { get; set; }
    public string BatchReference { get; set; } = "";
    public string? Filename { get; set; }
    public string Status { get; set; } = "";
    [S] public string? Remarks { get; set; }
    public long? ReviewedBy { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public int TotalRecords { get; set; }
    public int ProcessedRecords { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("schedule_change_items")]
internal sealed class ScheduleChangeItems
{
    public long Id { get; set; }
    public long BatchId { get; set; }
    public long UserId { get; set; }
    public DateOnly WorkDate { get; set; }
    public TimeSpan NewTimeIn { get; set; }
    public TimeSpan NewTimeOut { get; set; }
    public TimeSpan? OldTimeIn { get; set; }
    public TimeSpan? OldTimeOut { get; set; }
    public string ShiftType { get; set; } = "";
    public string ChangeType { get; set; } = "";
    [Column(TypeName = "decimal(5,2)")] public decimal? OtHours { get; set; }
    [Column(TypeName = "decimal(5,2)")] public decimal? AdvOtHours { get; set; }
    public DateOnly? DateRangeStart { get; set; }
    public DateOnly? DateRangeEnd { get; set; }
    public bool RestDay { get; set; }
    public string ItemStatus { get; set; } = "";
    public string? ErrorMessage { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("users")]
internal sealed class Users
{
    public long Id { get; set; }
    public string EmployeeId { get; set; } = "";
    public bool IsActive { get; set; }
    public string Role { get; set; } = "";
}
