using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using APICenter.Api.Infrastructure;
using APICenter.Identity;
using APICenter.Modules.Kit;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;

namespace APICenter.Api.Auth;

public sealed record ResetRequest(string? CompanyId);
public sealed record ResetConfirm(string? Token, string? NewPassword);

public sealed class ResetRequestValidator : AbstractValidator<ResetRequest>
{
    public ResetRequestValidator() => RuleFor(x => x.CompanyId).NotEmpty().MaximumLength(64);
}

public sealed class ResetConfirmValidator : AbstractValidator<ResetConfirm>
{
    public ResetConfirmValidator()
    {
        RuleFor(x => x.Token).NotEmpty().MaximumLength(128);
        RuleFor(x => x.NewPassword).NotEmpty().Must(PasswordPolicy.IsValid)
            .WithMessage($"password must be {PasswordPolicy.Min} to {PasswordPolicy.Max} characters");
    }
}

public static class ResetPolicy
{
    /// <summary>
    /// "pending": a still-valid link exists, so a new request changes nothing (spam cannot void the owner's link or burn their quota).
    /// "throttled": per account per hour, or per source IP per hour across accounts. Otherwise "issue".
    /// </summary>
    public static string Decide(bool hasLiveToken, int issuedToAccountLastHour, int issuedFromIpLastHour, AuthOptions o) =>
        hasLiveToken ? "pending"
        : issuedToAccountLastHour >= o.ResetMaxPerHour || issuedFromIpLastHour >= o.ResetMaxPerIpPerHour ? "throttled"
        : "issue";
}

public sealed class PasswordResetService(IdentityDb db, IEncryptionService enc, IOptions<AuthOptions> opt,
    ILookupNormalizer normalizer, IPasswordHasher<User> hasher, IOpenIddictTokenManager tokens, IOpenIddictAuthorizationManager auths)
{
    public static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>Always completes the same way for the caller. Limit: ResetMaxPerHour per company_id.</summary>
    public async Task<string> RequestAsync(string companyId, string? ip, CancellationToken ct)
    {
        var auth = opt.Value;
        var norm = normalizer.NormalizeName(companyId.Trim());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // lock the parent row: the 3-per-hour rule spans several rows, so parallel requests must queue
        var ids = await db.Database.SqlQuery<Guid>($"SELECT Id AS [Value] FROM Users WITH (UPDLOCK, ROWLOCK) WHERE NormalizedUserName = {norm}").ToListAsync(ct);
        if (ids.Count == 0)
        {
            enc.Encrypt(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), "dummy"); // dummy work, same shape
            return "unknown";
        }
        var user = await db.Users.FirstAsync(u => u.Id == ids[0], ct);
        if (!user.IsActive) return "inactive";
        var since = DateTime.UtcNow.AddHours(-1);
        var now = DateTime.UtcNow;
        var outcome = ResetPolicy.Decide(
            await db.PasswordResetTokens.AnyAsync(t => t.UserId == user.Id && t.UsedAt == null && t.ExpiresAt > now, ct),
            await db.PasswordResetTokens.CountAsync(t => t.UserId == user.Id && t.CreatedAt > since, ct),
            ip is null ? 0 : await db.PasswordResetTokens.CountAsync(t => t.RequestIp == ip && t.CreatedAt > since, ct), auth);
        if (outcome != "issue") return outcome;
        await IssueAsync(user, "password-reset", ip, ct);
        await tx.CommitAsync(ct);
        return "sent";
    }

    /// <summary>Expires every unused reset token of the user now. The caller owns the transaction.</summary>
    public Task<int> VoidOpenTokensAsync(Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return db.PasswordResetTokens.Where(t => t.UserId == userId && t.UsedAt == null && t.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ExpiresAt, now), ct);
    }

    /// <summary>Queues a notice to the OLD address after an email change. The caller owns the transaction.</summary>
    public async Task NotifyEmailChangedAsync(Guid userId, string oldEmail, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var mail = new EmailOutboxItem { Template = EmailChangedTemplate, ToEnc = "", PayloadEnc = "", NextAttemptAt = now, CreatedAt = now };
        db.EmailOutbox.Add(mail);
        await db.SaveChangesAsync(ct);
        mail.ToEnc = enc.Encrypt(oldEmail, PiiContext.Of("EmailOutbox", "ToEnc", mail.Id));
        mail.PayloadEnc = enc.Encrypt("{}", PiiContext.Of("EmailOutbox", "PayloadEnc", mail.Id));
        await db.SaveChangesAsync(ct);
    }

    public const string EmailChangedTemplate = "email-changed";

    /// <summary>Voids older tokens, stores the SHA-256 of a new one and queues the email. The caller owns the transaction.</summary>
    public async Task<string> IssueAsync(User user, string template, string? ip, CancellationToken ct, bool queueEmail = true)
    {
        var now = DateTime.UtcNow;
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        await VoidOpenTokensAsync(user.Id, ct);
        db.PasswordResetTokens.Add(new PasswordResetToken
        {
            UserId = user.Id, TokenHash = HashToken(token), CreatedAt = now, ExpiresAt = now.AddMinutes(opt.Value.ResetTokenMinutes), RequestIp = ip,
        });
        EmailOutboxItem? mail = null;
        if (queueEmail)
            db.EmailOutbox.Add(mail = new EmailOutboxItem { Template = template, ToEnc = "", PayloadEnc = "", NextAttemptAt = now, CreatedAt = now });
        await db.SaveChangesAsync(ct);
        if (mail is not null)
        {
            // the outbox id is DB-generated: encrypt after the insert so both ciphertexts are bound to their row (same transaction)
            mail.ToEnc = enc.Encrypt(enc.Decrypt(user.EmailEnc, PiiContext.Of("Users", "EmailEnc", user.Id)), PiiContext.Of("EmailOutbox", "ToEnc", mail.Id));
            mail.PayloadEnc = enc.Encrypt(JsonSerializer.Serialize(new { token }), PiiContext.Of("EmailOutbox", "PayloadEnc", mail.Id));
            await db.SaveChangesAsync(ct);
        }
        return token;
    }

    /// <summary>Single use under concurrent submits: one atomic UPDATE decides the winner.</summary>
    public async Task<Guid> ConfirmAsync(string token, string newPassword, CancellationToken ct)
    {
        var hash = HashToken(token);
        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.PasswordResetTokens.Where(t => t.TokenHash == hash && t.UsedAt == null && t.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now), ct);
        if (rows != 1) throw new ApiProblem(400, ProblemCodes.ValidationFailed, "The token is invalid, used or expired.");
        var userId = await db.PasswordResetTokens.Where(t => t.TokenHash == hash).Select(t => t.UserId).FirstAsync(ct);
        var user = await db.Users.FirstAsync(u => u.Id == userId, ct);
        user.PasswordHash = hasher.HashPassword(user, newPassword);
        user.SecurityStamp = Guid.NewGuid().ToString("N");   // old access and refresh tokens fail on the next call
        user.ConcurrencyStamp = Guid.NewGuid().ToString("N");
        user.AccessFailedCount = 0;
        user.LockoutEnd = null;
        user.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await tokens.RevokeBySubjectAsync(userId.ToString(), ct);
        await auths.RevokeBySubjectAsync(userId.ToString(), ct);
        return userId;
    }
}

internal static class PasswordResetEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        var g = v1.MapGroup("/auth/password-reset").AllowAnonymous().RequireRateLimiting("auth").WithTags("auth");

        g.MapPost("/request", async (ResetRequest body, PasswordResetService svc, AuditWriter audit, IOptions<AuthOptions> opt, HttpContext ctx, CancellationToken ct) =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var ip = ctx.Connection.RemoteIpAddress?.ToString();
            var outcome = await svc.RequestAsync(body.CompanyId!, ip, ct);
            await audit.WriteAsync(new AuditRecord("reset_request", outcome, ProblemMapping.Correlation(ctx), AttemptedCompanyId: body.CompanyId, Ip: ip), ct);
            await TimingFloor.PadAsync(clock, TimeSpan.FromMilliseconds(opt.Value.ResetMinMilliseconds), ct); // known and unknown company_id answer in the same time
            return Results.Json(new { message = "If the account exists, an email was sent." }, statusCode: 202); // identical for every outcome
        }).WithValidation<ResetRequest>();

        g.MapPost("/confirm", async (ResetConfirm body, PasswordResetService svc, AuditWriter audit, HttpContext ctx, CancellationToken ct) =>
        {
            var userId = await svc.ConfirmAsync(body.Token!, body.NewPassword!, ct);
            await audit.WriteAsync(new AuditRecord("reset_confirm", "success", ProblemMapping.Correlation(ctx), userId, Ip: ctx.Connection.RemoteIpAddress?.ToString()), ct);
            return Results.NoContent();
        }).WithValidation<ResetConfirm>();
    }
}
