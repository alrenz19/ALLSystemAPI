using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace APICenter.Identity;

public sealed class IdentityDb(DbContextOptions<IdentityDb> options) : IdentityDbContext<User, Role, Guid>(options)
{
    // Fixed ids so the seed is stable across environments and Down can remove it.
    public static readonly Guid SystemAdminRoleId = new("6f1d7b0e-5a3c-4c8e-9d41-0a0000000001");
    public static readonly Guid ApproverRoleId = new("6f1d7b0e-5a3c-4c8e-9d41-0a0000000002");
    public static readonly Guid UserRoleId = new("6f1d7b0e-5a3c-4c8e-9d41-0a0000000003");

    public DbSet<AppSystem> Systems => Set<AppSystem>();
    public DbSet<UserSystemLink> UserSystemLinks => Set<UserSystemLink>();
    public DbSet<ApproverRight> ApproverRights => Set<ApproverRight>();
    public DbSet<AdminApproval> AdminApprovals => Set<AdminApproval>();
    public DbSet<UserScopeGrant> UserScopeGrants => Set<UserScopeGrant>();
    public DbSet<AuditEntry> AuditLog => Set<AuditEntry>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<EmailOutboxItem> EmailOutbox => Set<EmailOutboxItem>();

    protected override void ConfigureConventions(ModelConfigurationBuilder cb)
    {
        cb.Properties<DateTime>().HaveColumnType("datetime2(3)");
        cb.Properties<DateTime?>().HaveColumnType("datetime2(3)");
    }

    protected override void OnModelCreating(ModelBuilder mb)
    {
        base.OnModelCreating(mb);
        mb.UseCollation("Latin1_General_100_CI_AS");

        mb.Entity<User>(b =>
        {
            b.ToTable("Users");
            b.Property(u => u.UserName).HasMaxLength(32).IsRequired();
            b.Property(u => u.NormalizedUserName).HasMaxLength(32).IsRequired();
            b.HasIndex(u => u.NormalizedUserName).IsUnique().HasFilter(null);
            b.Property(u => u.PasswordHash).HasMaxLength(256);
            b.Property(u => u.SecurityStamp).HasMaxLength(64);
            b.Property(u => u.ConcurrencyStamp).HasMaxLength(64).IsConcurrencyToken();
            b.Property(u => u.EmailEnc).IsRequired();
            b.Property(u => u.FullNameEnc).IsRequired();
            b.Property(u => u.EmailHash).HasColumnType("binary(32)").IsRequired();
            b.HasIndex(u => u.EmailHash).IsUnique();
            b.Property(u => u.IsActive).HasDefaultValue(true);
        });
        mb.Entity<Role>(b =>
        {
            b.ToTable("Roles");
            b.HasData(
                new Role { Id = SystemAdminRoleId, Name = RoleNames.SystemAdmin, NormalizedName = "SYSTEMADMIN", ConcurrencyStamp = "seed-1" },
                new Role { Id = ApproverRoleId, Name = RoleNames.Approver, NormalizedName = "APPROVER", ConcurrencyStamp = "seed-2" },
                new Role { Id = UserRoleId, Name = RoleNames.User, NormalizedName = "USER", ConcurrencyStamp = "seed-3" });
        });
        mb.Entity<IdentityUserRole<Guid>>(b =>
        {
            b.ToTable("UserRoles");
            b.HasIndex(r => r.UserId).IsUnique(); // one role per user
        });
        mb.Entity<IdentityUserClaim<Guid>>().ToTable("UserClaims");
        mb.Entity<IdentityUserLogin<Guid>>().ToTable("UserLogins");
        mb.Entity<IdentityUserToken<Guid>>().ToTable("UserTokens");
        mb.Entity<IdentityRoleClaim<Guid>>().ToTable("RoleClaims");

        mb.Entity<AppSystem>(b =>
        {
            b.ToTable("Systems");
            b.Property(s => s.Code).HasMaxLength(50).IsRequired();
            b.Property(s => s.Name).HasMaxLength(200).IsRequired();
            b.HasIndex(s => s.Code).IsUnique();
            b.Property(s => s.IsActive).HasDefaultValue(true);
            b.Property(s => s.RowVersion).IsRowVersion();
        });
        mb.Entity<UserSystemLink>(b =>
        {
            b.ToTable("UserSystemLinks");
            b.HasKey(l => new { l.UserId, l.SystemId });
            b.Property(l => l.LegacyUserId).HasMaxLength(64).IsRequired();
            b.HasOne<User>().WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.NoAction);
            b.HasOne(l => l.System).WithMany().HasForeignKey(l => l.SystemId).OnDelete(DeleteBehavior.NoAction);
            b.HasIndex(l => new { l.SystemId, l.LegacyUserId }).IsUnique();
            b.Property(l => l.IsActive).HasDefaultValue(true);
            b.Property(l => l.RowVersion).IsRowVersion();
        });
        mb.Entity<ApproverRight>(b =>
        {
            b.ToTable("ApproverRights");
            b.Property(a => a.ApprovalType).HasMaxLength(64).IsRequired();
            b.HasOne<User>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.NoAction);
            b.HasOne(a => a.System).WithMany().HasForeignKey(a => a.SystemId).OnDelete(DeleteBehavior.NoAction);
            b.HasOne<User>().WithMany().HasForeignKey(a => a.GrantedBy).OnDelete(DeleteBehavior.NoAction);
            b.HasIndex(a => new { a.UserId, a.SystemId, a.ApprovalType }).IsUnique();
            b.HasIndex(a => a.SystemId);
            b.HasIndex(a => a.GrantedBy);
            b.Property(a => a.IsActive).HasDefaultValue(true);
        });
        mb.Entity<AdminApproval>(b =>
        {
            b.ToTable("AdminApprovals");
            b.Property(a => a.Kind).HasMaxLength(32).IsUnicode(false).IsRequired();
            b.Property(a => a.Status).HasMaxLength(16).IsUnicode(false).IsRequired();
            b.HasOne<User>().WithMany().HasForeignKey(a => a.TargetUserId).OnDelete(DeleteBehavior.NoAction);
            b.HasOne<User>().WithMany().HasForeignKey(a => a.RequestedBy).OnDelete(DeleteBehavior.NoAction);
            b.HasOne<User>().WithMany().HasForeignKey(a => a.DecidedBy).OnDelete(DeleteBehavior.NoAction);
            b.HasIndex(a => new { a.Status, a.RequestedAt });
            b.HasIndex(a => a.TargetUserId);
            b.HasIndex(a => a.RequestedBy);
            b.HasIndex(a => a.DecidedBy);
            b.Property(a => a.ClientId).HasMaxLength(100);
            b.Property(a => a.Scopes).HasMaxLength(1000);
            b.Property(a => a.PayloadEnc).HasColumnType("nvarchar(max)"); // ciphertext (PII rule: sized for it)
            b.HasOne<UserScopeGrant>().WithMany().HasForeignKey(a => a.ScopeGrantId).OnDelete(DeleteBehavior.NoAction);
            b.HasIndex(a => a.ScopeGrantId);
        });
        mb.Entity<UserScopeGrant>(b =>
        {
            b.ToTable("UserScopeGrants");
            b.Property(g => g.Scope).HasMaxLength(100).IsRequired();
            b.HasOne<User>().WithMany().HasForeignKey(g => g.UserId).OnDelete(DeleteBehavior.NoAction);
            b.HasOne<User>().WithMany().HasForeignKey(g => g.RequestedBy).OnDelete(DeleteBehavior.NoAction);
            b.HasOne<User>().WithMany().HasForeignKey(g => g.ApprovedBy).OnDelete(DeleteBehavior.NoAction);
            b.HasOne<User>().WithMany().HasForeignKey(g => g.RevokedBy).OnDelete(DeleteBehavior.NoAction);
            b.HasIndex(g => new { g.UserId, g.Scope }).IsUnique(); // per-request lookup; a re-grant reuses the row
            b.HasIndex(g => g.RequestedBy);
            b.HasIndex(g => g.ApprovedBy);
            b.HasIndex(g => g.RevokedBy);
        });
        mb.Entity<AuditEntry>(b =>
        {
            b.ToTable("AuditLog");
            b.Property(a => a.ClientId).HasMaxLength(100);
            b.Property(a => a.AttemptedCompanyId).HasMaxLength(32);
            b.Property(a => a.SystemCode).HasMaxLength(50);
            b.Property(a => a.Resource).HasMaxLength(100);
            b.Property(a => a.RecordId).HasMaxLength(100);
            b.Property(a => a.Action).HasMaxLength(64).IsRequired();
            b.Property(a => a.Result).HasMaxLength(32).IsRequired();
            b.Property(a => a.Fields).HasMaxLength(500);
            b.Property(a => a.CorrelationId).HasMaxLength(64).IsUnicode(false).IsRequired();
            b.Property(a => a.Ip).HasMaxLength(45).IsUnicode(false);
            b.Property(a => a.OccurredAt).HasDefaultValueSql("SYSUTCDATETIME()");
            b.HasIndex(a => a.OccurredAt);
            b.HasIndex(a => new { a.UserId, a.OccurredAt });
            b.HasIndex(a => new { a.SystemCode, a.OccurredAt });
            b.HasIndex(a => a.CorrelationId);
        });
        mb.Entity<PasswordResetToken>(b =>
        {
            b.ToTable("PasswordResetTokens");
            b.Property(t => t.TokenHash).HasColumnType("binary(32)").IsRequired();
            b.Property(t => t.RequestIp).HasMaxLength(45).IsUnicode(false);
            b.HasOne<User>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.NoAction);
            b.HasIndex(t => t.TokenHash).IsUnique();
            b.HasIndex(t => new { t.UserId, t.CreatedAt });
            b.HasIndex(t => t.ExpiresAt);
        });
        mb.Entity<EmailOutboxItem>(b =>
        {
            b.ToTable("EmailOutbox");
            b.Property(e => e.Template).HasMaxLength(64).IsRequired();
            b.Property(e => e.ToEnc).IsRequired();
            b.Property(e => e.PayloadEnc).IsRequired();
            b.HasIndex(e => new { e.Status, e.NextAttemptAt }).IncludeProperties(e => e.LockedUntil);
        });

        mb.UseOpenIddict();
    }
}

/// <summary>Design-time only (dotnet ef). The connection string is a placeholder and is never opened.</summary>
internal sealed class IdentityDbFactory : IDesignTimeDbContextFactory<IdentityDb>
{
    public IdentityDb CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<IdentityDb>()
        .UseSqlServer("Server=design-time-placeholder;Database=APICenter_Identity;Integrated Security=true").Options);
}
