using System.Net;
using System.Net.Mail;
using System.Text.Json;
using APICenter.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;

namespace APICenter.Api.Infrastructure;

/// <summary>
/// Sends queued emails. Several API instances run this: the claim uses UPDLOCK, READPAST so no mail is sent twice.
/// The SMTP call happens outside the transaction. Logs never contain recipients, tokens or SMTP messages.
/// </summary>
public sealed class EmailOutboxWorker(IDbContextFactory<IdentityDb> factory, IEncryptionService enc, IOptions<AuthOptions> auth,
    IConfiguration cfg, IHostEnvironment env, ILogger<EmailOutboxWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogError("Outbox cycle failed. exception={ExceptionType}", e.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(10), stop).ContinueWith(_ => { }, CancellationToken.None);
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        List<long> ids;
        await using (var db = await factory.CreateDbContextAsync(ct))
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            ids = await db.Database.SqlQuery<long>($"""
                SELECT TOP (10) Id AS [Value] FROM EmailOutbox WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE Status = 0 AND NextAttemptAt <= {now} AND (LockedUntil IS NULL OR LockedUntil < {now})
                ORDER BY NextAttemptAt
                """).ToListAsync(ct);
            var until = now.AddMinutes(5);
            await db.EmailOutbox.Where(e => ids.Contains(e.Id)).ExecuteUpdateAsync(s => s.SetProperty(e => e.LockedUntil, until), ct);
            await tx.CommitAsync(ct);
        }

        foreach (var id in ids)
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var item = await db.EmailOutbox.FirstAsync(e => e.Id == id, ct);
            try
            {
                await SendAsync(enc.Decrypt(item.ToEnc, PiiContext.Of("EmailOutbox", "ToEnc", item.Id)), item.Template, enc.Decrypt(item.PayloadEnc, PiiContext.Of("EmailOutbox", "PayloadEnc", item.Id)), ct);
                item.Status = OutboxStatus.Sent; item.SentAt = DateTime.UtcNow;
            }
            catch (Exception e)
            {
                item.Attempts++;
                item.Status = item.Attempts >= 5 ? OutboxStatus.Failed : OutboxStatus.Pending;
                item.NextAttemptAt = DateTime.UtcNow.AddMinutes(Math.Pow(2, item.Attempts));
                log.LogWarning("Email send failed. id={OutboxId} attempts={Attempts} exception={ExceptionType}", id, item.Attempts, e.GetType().Name);
            }
            item.LockedUntil = null;
            await db.SaveChangesAsync(ct);
        }
        return ids.Count;
    }

    private async Task SendAsync(string to, string template, string payloadJson, CancellationToken ct)
    {
        string subject, body;
        if (template == Auth.PasswordResetService.EmailChangedTemplate)
        {
            subject = "Your APICenter email address was changed";
            body = "The email address on your APICenter account was changed by an administrator. This address no longer receives account email.\n\nIf you did not expect this, contact your administrator now.";
        }
        else if (template == Admin.ApprovalsAdminEndpoints.PendingTemplate)
        {
            var p = JsonDocument.Parse(payloadJson).RootElement;
            subject = "APICenter: a change waits for a second administrator";
            body = $"An administrator asked for a change that needs your approval ({p.GetProperty("kind").GetString()}, request {p.GetProperty("approvalId").GetString()}).\n\n" +
                "Review it under /api/v1/admin/pending-actions. If you did not expect this request, reject it and check the audit log.";
        }
        else
        {
            var token = JsonDocument.Parse(payloadJson).RootElement.GetProperty("token").GetString()!;
            var link = auth.Value.ResetLinkTemplate;
            var what = link is { Length: > 0 } ? link.Replace("{token}", Uri.EscapeDataString(token), StringComparison.Ordinal) : token;
            subject = template == "password-set" ? "Set your APICenter password" : "Reset your APICenter password";
            body = $"Use this to {(link is { Length: > 0 } ? "open the page" : "enter the code")} (valid {auth.Value.ResetTokenMinutes} minutes, single use):\n\n{what}\n\nIf you did not ask for this, ignore this email.";
        }
        using var msg = new MailMessage(cfg["Smtp:From"] ?? "apicenter@localhost.invalid", to, subject, body);
        using var smtp = new SmtpClient();
        var host = cfg["Smtp:Host"];
        if (string.IsNullOrWhiteSpace(host))
        {
            if (!env.IsDevelopment()) throw new InvalidOperationException("Smtp:Host is not set.");
            var dir = Path.Combine(AppContext.BaseDirectory, "logs", "mail"); // Development pickup directory
            Directory.CreateDirectory(dir);
            smtp.DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory;
            smtp.PickupDirectoryLocation = dir;
        }
        else
        {
            SmtpPolicy.Apply(smtp, cfg);
        }
        await smtp.SendMailAsync(msg, ct);
    }
}

/// <summary>Hourly cleanup: OpenIddict tokens and authorizations older than 14 days, reset tokens and sent mail per the retention table, expired admin approvals.</summary>
public sealed class TokenPruneWorker(IServiceScopeFactory scopes, ILogger<TokenPruneWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var sp = scope.ServiceProvider;
                var cutoff = DateTimeOffset.UtcNow.AddDays(-14);
                await sp.GetRequiredService<IOpenIddictTokenManager>().PruneAsync(cutoff, stop);
                await sp.GetRequiredService<IOpenIddictAuthorizationManager>().PruneAsync(cutoff, stop);
                var db = sp.GetRequiredService<IdentityDb>();
                var week = DateTime.UtcNow.AddDays(-7);
                var month = DateTime.UtcNow.AddDays(-30);
                await db.PasswordResetTokens.Where(t => t.ExpiresAt < week || (t.UsedAt != null && t.UsedAt < week)).ExecuteDeleteAsync(stop);
                await db.EmailOutbox.Where(e => (e.Status == OutboxStatus.Sent && e.SentAt < week) || (e.Status == OutboxStatus.Failed && e.CreatedAt < month)).ExecuteDeleteAsync(stop);
                // past-TTL requests are already unapprovable (Decide); marking them frees the "one pending request" slot for a new one
                var ttl = Admin.ApprovalsAdminEndpoints.Cutoff(sp.GetRequiredService<IOptions<AuthOptions>>().Value);
                await db.AdminApprovals.Where(a => a.Status == AdminApprovalRules.Pending && a.RequestedAt <= ttl)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AdminApprovalRules.Expired), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogError("Prune cycle failed. exception={ExceptionType}", e.GetType().Name); }
            await Task.Delay(TimeSpan.FromHours(1), stop).ContinueWith(_ => { }, CancellationToken.None);
        }
    }
}
