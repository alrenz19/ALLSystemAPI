// Generated once from db-schema/hr-labor.sql + deploy/sql/mysql-grants.wave1.template.sql + DATABASE_SCHEMA.md (S marks). Edit by hand from here.
// ONLY granted columns (classes N, P, S) exist here: G and X columns are deliberately absent (column-level grants).
using System.ComponentModel.DataAnnotations.Schema;
using APICenter.Modules.Kit;

namespace APICenter.Modules.HrLabor;

[Table("basic_profile")]
internal sealed class BasicProfile
{
    public int Id { get; set; }
    public string Company { get; set; } = "";
    public int? DepartmentId { get; set; }
    public int? DivisionId { get; set; }
    public int? SectionId { get; set; }
    public int? GroupId { get; set; }
    public int? AreaId { get; set; }
    public int? CostCenterId { get; set; }
    public string? DepartmentFactory { get; set; }
    public string? Division { get; set; }
    public string? Section { get; set; }
    public string? Group { get; set; }
    public string? Area { get; set; }
    public string? CostCenter { get; set; }
    public int EmployeeId { get; set; }
    public string AstNo { get; set; } = "";
    public string BioId { get; set; } = "";
    public string LastName { get; set; } = "";
    public string FirstName { get; set; } = "";
    public string? MiddleName { get; set; }
    public string Suffix { get; set; } = "";
    public string Nickname { get; set; } = "";
    [S] public string MaidenName { get; set; } = "";
    [S, LooseDate] public string BirthDate { get; set; } = "";
    [S] public string Age { get; set; } = "";
    public string Gender { get; set; } = "";
    [S] public string PlaceOfBirth { get; set; } = "";
    public string Nationality { get; set; } = "";
    public string ExpatLocal { get; set; } = "";
    [S] public string CivilStatus { get; set; } = "";
    [S] public string SpouseName { get; set; } = "";
    [S] public string NumberOfChildren { get; set; } = "";
    [S] public string MotherName { get; set; } = "";
    [S] public string FatherName { get; set; } = "";
    public string Position { get; set; } = "";
    public string JobLevel { get; set; } = "";
    public string Activity { get; set; } = "";
    [LooseDate] public string DateHired { get; set; } = "";
    [LooseDate] public string RegularizationDate { get; set; } = "";
    public string Status { get; set; } = "";
    public string ContractStatus { get; set; } = "";
    [LooseDate] public string EndOfContract { get; set; } = "";
    public string RemainingContractDays { get; set; } = "";
    [LooseDate] public string SeparationDate { get; set; } = "";
    public string LengthOfService { get; set; } = "";
    public string RelativesInCompany { get; set; } = "";
    public string ReferredBy { get; set; } = "";
    public string ImmediateSuperior { get; set; } = "";
    public string ManagerAm { get; set; } = "";
    public int? ReportsTo { get; set; }
    public string HeadOfDepartment { get; set; } = "";
    public string Hrbp { get; set; } = "";
    public string HrAdmin { get; set; } = "";
    public string Classification { get; set; } = "";
    public bool? IsSectionHead { get; set; }
    public bool? IsHrStaff { get; set; }
    public bool? IsHrPayroll { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? CompanyEmail { get; set; }
}

[Table("contact_details")]
internal sealed class ContactDetails
{
    public int Id { get; set; }
    public int EmployeeId { get; set; }
    public string? LastName { get; set; }
    public string? FirstName { get; set; }
    public string? MiddleName { get; set; }
    public string? Suffix { get; set; }
    public string? Status { get; set; }
    public string? DepartmentFactory { get; set; }
    public string? Division { get; set; }
    public string? Section { get; set; }
    public string? Group { get; set; }
    public string? Area { get; set; }
    public string? JobTitle { get; set; }
    public string? JobLevel { get; set; }
    public string? ExpatLocal { get; set; }
    public string? Nationality { get; set; }
    [S] public string? PresentAddress { get; set; }
    [S] public string? PresentCountry { get; set; }
    [S] public string? PresentZipCode { get; set; }
    [S] public string? PresentCountryCode { get; set; }
    [S] public string? PresentAreaCode { get; set; }
    [S] public string? LandlineNo { get; set; }
    [S] public string? MobileNo { get; set; }
    [S] public string? AlternativeMobileNo { get; set; }
    [S] public string? PersonalEmail { get; set; }
    [S] public string? PermanentAddress { get; set; }
    [S] public string? PermanentCountry { get; set; }
    [S] public string? PermanentZipCode { get; set; }
    [S] public string? PermanentCountryCode { get; set; }
    [S] public string? PermanentAreaCode { get; set; }
    [S] public string? PermanentMobileNo { get; set; }
    public string? CompanyPhoneNo { get; set; }
    public string? CompanyEmail { get; set; }
    public string? Site { get; set; }
}

[Table("department")]
internal sealed class Department
{
    public int Id { get; set; }
    [Column("Name")] public string Name { get; set; } = "";
    public int? HeadEmployeeId { get; set; }
    public bool? Removed { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("division")]
internal sealed class Division
{
    [Column("Id")] public int Id { get; set; }
    public string Name { get; set; } = "";
    public int? DepartmentId { get; set; }
    public int? HeadEmployeeId { get; set; }
    public bool? Removed { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("section")]
internal sealed class Section
{
    [Column("Id")] public int Id { get; set; }
    public string Name { get; set; } = "";
    public int? DivisionId { get; set; }
    public int? HeadEmployeeId { get; set; }
    public bool? Removed { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("group")]
internal sealed class Group
{
    public int Id { get; set; }
    public int? SectionId { get; set; }
    public string Name { get; set; } = "";
    public int? HeadEmployeeId { get; set; }
    public bool? Removed { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("area")]
internal sealed class Area
{
    public int Id { get; set; }
    public int? GroupId { get; set; }
    public string Name { get; set; } = "";
    public int? HeadEmployeeId { get; set; }
    public bool? Removed { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("cost_center")]
internal sealed class CostCenter
{
    public int Id { get; set; }
    public int? AreaId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int? HeadEmployeeId { get; set; }
    public bool? Removed { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("coc_violations")]
internal sealed class CocViolations
{
    public int Id { get; set; }
    public string Article { get; set; } = "";
    public string SectionNo { get; set; } = "";
    public string ViolationDescription { get; set; } = "";
    public string? DegreeOfSanctions { get; set; }
    public DateTime? CreatedAt { get; set; }
}

[Table("violations")]
internal sealed class Violations
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

[Table("noted_by_matrix")]
internal sealed class NotedByMatrix
{
    public long Id { get; set; }
    public string? DepartmentFactory { get; set; }
    public string? Division { get; set; }
    public string? Section { get; set; }
    public string? Group { get; set; }
    [Column("notedby_1_employee_id")] public string? Notedby1EmployeeId { get; set; }
    [Column("notedby_2_employee_id")] public string? Notedby2EmployeeId { get; set; }
    [Column("notedby_3_employee_id")] public string? Notedby3EmployeeId { get; set; }
    public string? JobLevel { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("signatory_list")]
internal sealed class SignatoryList
{
    public int Id { get; set; }
    public string Department { get; set; } = "";
    public string Division { get; set; } = "";
    public string? Section { get; set; }
    public string? Group { get; set; }
    public string? NtePreparedByName { get; set; }
    public int? NtePreparedById { get; set; }
    public string? NteCheckedByName { get; set; }
    public int? NteCheckedById { get; set; }
    public string? NteApprovedBy1Name { get; set; }
    public int? NteApprovedBy1Id { get; set; }
    public string? NteApprovedBy2Name { get; set; }
    public int? NteApprovedBy2Id { get; set; }
    public string? NodPreparedByName { get; set; }
    public int? NodPreparedById { get; set; }
    public string? NodCheckedByName { get; set; }
    public int? NodCheckedById { get; set; }
    public string? NodNotedBy1Name { get; set; }
    public int? NodNotedBy1Id { get; set; }
    public string? NodNotedBy2Name { get; set; }
    public int? NodNotedBy2Id { get; set; }
    public string? NodNotedBy3Name { get; set; }
    public int? NodNotedBy3Id { get; set; }
    public string? NodNotedBy4Name { get; set; }
    public long? NodNotedBy4Id { get; set; }
    public string? NodApprovedBy1Name { get; set; }
    public int? NodApprovedBy1Id { get; set; }
    public string? NodApprovedBy2Name { get; set; }
    public int? NodApprovedBy2Id { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("approvals")]
internal sealed class Approvals
{
    public int Id { get; set; }
    [Column("case")] public string CaseType { get; set; } = "";
    public string? CaseNumber { get; set; }
    public int Username { get; set; }
    public int? PreparedByUsername { get; set; }
    public string? Assignee { get; set; }
    public string Level { get; set; } = "";
    public byte LevelIndicator { get; set; }
    public string Status { get; set; } = "";
    [S] public string? NteRegarding { get; set; }
    [S] public string? NteMessage { get; set; }
    [S] public string? RejectReason { get; set; }
    [S] public bool ReceiverSignature { get; set; }
    [S] public bool EmployeeSigned { get; set; }
    [S] public bool ConductedBySigned { get; set; }
    [S] public DateOnly? ReceivedDate { get; set; }
    [S] public string? NodRegarding { get; set; }
    [S] public string? NodMessage { get; set; }
    [S] public string? ViolationDetails { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("disciplinary_report")]
internal sealed class DisciplinaryReport
{
    public int Id { get; set; }
    public int EmployeeId { get; set; }
    [S] public DateOnly? DateCommitted { get; set; }
    [S] public string DegreeOfViolation { get; set; } = "";
    [S] public string NoOfCommission { get; set; } = "";
    [S] public string DescriptionOfViolation { get; set; } = "";
    [S] public string Penalty { get; set; } = "";
    [S] public string SuspensionDates { get; set; } = "";
    public string Status { get; set; } = "";
}

[Table("disciplinary_report_approvals")]
internal sealed class DisciplinaryReportApprovals
{
    public int Id { get; set; }
    public int DisciplinaryReportId { get; set; }
    public int ApproverId { get; set; }
    public string ApproverRole { get; set; } = "";
    public int LevelOrder { get; set; }
    public string? Status { get; set; }
    public DateTime? ApprovedAt { get; set; }
    [S] public string? Remarks { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("disciplinary_cases")]
internal sealed class DisciplinaryCases
{
    public int Id { get; set; }
    public string CaseNumber { get; set; } = "";
    public int EmployeeId { get; set; }
    public int? ViolationId { get; set; }
    [S] public string? ViolationDescriptionOriginal { get; set; }
    [S] public string? Article { get; set; }
    [S] public string? SectionNo { get; set; }
    [S] public string? DegreeOfSanction { get; set; }
    public int FileSize { get; set; }
    public long? UploadedBy { get; set; }
    public DateTime? UploadedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? CreatedAt { get; set; }
}

[Table("violation_cases")]
internal sealed class ViolationCases
{
    public long Id { get; set; }
    public string CaseNumber { get; set; } = "";
    public string EmployeeId { get; set; } = "";
    public long ViolationId { get; set; }
    [S] public string Article { get; set; } = "";
    [S] public string Section { get; set; } = "";
    [S] public string DegreeOfSanction { get; set; } = "";
    public long UploadedBy { get; set; }
    [S] public string Status { get; set; } = "";
    [S] public string? Remarks { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("warning_uploads")]
internal sealed class WarningUploads
{
    public long Id { get; set; }
    public string CaseNumber { get; set; } = "";
    public int Username { get; set; }
    public string Uploader { get; set; } = "";
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

[Table("case_activities")]
internal sealed class CaseActivities
{
    public long Id { get; set; }
    public string CaseNumber { get; set; } = "";
    public string Action { get; set; } = "";
    [S] public string Description { get; set; } = "";
    public string PerformedBy { get; set; } = "";
    public string? Role { get; set; }
    [S] public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
}

[Table("users")]
internal sealed class Users
{
    public int Id { get; set; }
    public int? EmployeeId { get; set; }
    public int Username { get; set; }
    public string Role { get; set; } = "";
    public bool Removed { get; set; }
}
