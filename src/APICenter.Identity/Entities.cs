using Microsoft.AspNetCore.Identity;

namespace APICenter.Identity;

public sealed class User : IdentityUser<Guid>
{
    // Identity Email, NormalizedEmail and PhoneNumber stay null on purpose (documented PII exception).
    public string EmailEnc { get; set; } = "";
    public byte[] EmailHash { get; set; } = [];
    public string FullNameEnc { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class Role : IdentityRole<Guid>
{
    public Role() { }
    public Role(string name) : base(name) { }
}

public static class RoleNames
{
    public const string SystemAdmin = "SystemAdmin";
    public const string Approver = "Approver";
    public const string User = "User";
    public static readonly string[] All = [SystemAdmin, Approver, User];
}

public sealed class AppSystem
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public byte[] RowVersion { get; set; } = [];
}

public sealed class UserSystemLink
{
    public Guid UserId { get; set; }
    public int SystemId { get; set; }
    public AppSystem? System { get; set; }
    public string LegacyUserId { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public byte[] RowVersion { get; set; } = [];
}

public sealed class ApproverRight
{
    public int Id { get; set; }
    public Guid UserId { get; set; }
    public int SystemId { get; set; }
    public AppSystem? System { get; set; }
    public string ApprovalType { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public Guid GrantedBy { get; set; }
    public DateTime GrantedAt { get; set; } = DateTime.UtcNow;
}

public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTime OccurredAt { get; set; } = DateTime.UtcNow;
    public Guid? UserId { get; set; }
    public string? ClientId { get; set; }
    public string? AttemptedCompanyId { get; set; }
    public string? SystemCode { get; set; }
    public string? Resource { get; set; }
    public string? RecordId { get; set; }
    public string Action { get; set; } = "";
    public string Result { get; set; } = "";
    public string? Fields { get; set; }
    public string? ReasonEnc { get; set; }
    public string CorrelationId { get; set; } = "";
    public string? Ip { get; set; }
}

public sealed class PasswordResetToken
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public byte[] TokenHash { get; set; } = [];
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? RequestIp { get; set; }
}

public enum OutboxStatus : byte { Pending = 0, Sent = 1, Failed = 2 }

public sealed class EmailOutboxItem
{
    public long Id { get; set; }
    public string ToEnc { get; set; } = "";
    public string Template { get; set; } = "";
    public string PayloadEnc { get; set; } = "";
    public OutboxStatus Status { get; set; }
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; } = DateTime.UtcNow;
    public DateTime? LockedUntil { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? SentAt { get; set; }
}

/// <summary>
/// Per-user scope entitlement (decision D4): `{system}:read` and `{system}:sensitive` only for people the admins entitled
/// (HR roles). A grant goes live only when a second admin approves (<see cref="AdminApproval"/> kind grant_scope); revoke is one admin.
/// </summary>
public sealed class UserScopeGrant
{
    public int Id { get; set; }
    public Guid UserId { get; set; }
    public string Scope { get; set; } = "";
    public bool IsActive { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTime RequestedAt { get; set; } = DateTime.UtcNow;
    public Guid? ApprovedBy { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public Guid? RevokedBy { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>
/// A change that needs a second SystemAdmin: creating a SystemAdmin user (the user stays inactive), granting approver
/// rights or a user scope (the row stays inactive), or adding :read/:sensitive of a PII system to a client (the scopes are
/// left off the client) until someone other than the requester approves.
/// </summary>
public sealed class AdminApproval
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Kind { get; set; } = "";
    /// <summary>The user the change is about; null for a client change.</summary>
    public Guid? TargetUserId { get; set; }
    public int? RightId { get; set; }
    public int? ScopeGrantId { get; set; }
    /// <summary>client_scope: the client and the space-separated scopes to add on approval.</summary>
    public string? ClientId { get; set; }
    public string? Scopes { get; set; }
    /// <summary>change_email: the new address, AES-256 encrypted, bound to (AdminApprovals, PayloadEnc, Id). Never logged or mailed.</summary>
    public string? PayloadEnc { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTime RequestedAt { get; set; } = DateTime.UtcNow;
    public string Status { get; set; } = AdminApprovalRules.Pending;
    public Guid? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
}

public static class AdminApprovalRules
{
    public const string CreateAdmin = "create_admin", GrantRight = "grant_right", GrantScope = "grant_scope", ClientScope = "client_scope",
        ChangeEmail = "change_email", DisableAdmin = "disable_admin";
    public const string Pending = "pending", Approved = "approved", Rejected = "rejected", Expired = "expired";

    public static bool NeedsApproval(string? role) => role == RoleNames.SystemAdmin;

    /// <summary>
    /// Only an authenticated admin who is neither the requester nor the user the change is about may decide.
    /// Returns null when allowed, otherwise the audit reason ("same_admin" or "beneficiary").
    /// </summary>
    public static string? DenyReason(Guid requestedBy, Guid? targetUserId, Guid? decider) =>
        decider is not { } d || d == Guid.Empty || d == requestedBy ? "same_admin"
        : d == targetUserId ? "beneficiary"
        : null;

    public static bool CanDecide(Guid requestedBy, Guid? targetUserId, Guid? decider) => DenyReason(requestedBy, targetUserId, decider) is null;

    /// <summary>The last active SystemAdmin can never be disabled.</summary>
    public static bool MayDisableAdmin(int otherActiveAdmins) => otherActiveAdmins > 0;
}
