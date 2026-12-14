using System.Text.RegularExpressions;

namespace APICenter.Identity;

/// <summary>Bound from the Auth section (env: Auth__*).</summary>
public sealed class AuthOptions
{
    public const string DefaultCompanyIdPattern = "^[A-Za-z0-9-]{3,32}$";
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshIdleMinutes { get; set; } = 120;
    public int SessionMaxHours { get; set; } = 12;
    public int LockoutMaxAttempts { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 15;
    /// <summary>Failures from ONE IP against one account before that IP is refused (the account stays open to everyone else).</summary>
    public int LockoutPerIpMaxAttempts { get; set; } = 5;
    /// <summary>Account-wide lock only after this many failures from all IPs together (default 5x), so one guesser cannot lock the owner out.</summary>
    public int AccountLockoutMaxAttempts { get; set; } = 25;
    /// <summary>Password-reset request always takes at least this long, known or unknown company_id.</summary>
    public int ResetMinMilliseconds { get; set; } = 800;
    public int ResetTokenMinutes { get; set; } = 30;
    public int ResetMaxPerHour { get; set; } = 3;
    /// <summary>Reset tokens issued to requests from one IP per hour, across all accounts.</summary>
    public int ResetMaxPerIpPerHour { get; set; } = 10;
    public string CompanyIdPattern { get; set; } = DefaultCompanyIdPattern;
    public string? ResetLinkTemplate { get; set; }
    /// <summary>A pending two-admin request can no longer be approved after this many hours (env Auth__AdminApprovalTtlHours).</summary>
    public int AdminApprovalTtlHours { get; set; } = 72;
}

public static class CompanyIdRule
{
    /// <summary>True when the value fits the configured company_id format (and the 32-char column).</summary>
    public static bool IsValid(string? value, string pattern)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32 || value.Any(char.IsControl)) return false;
        return Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }

    /// <summary>
    /// Value to store in AuditLog.AttemptedCompanyId: the input only if it looks like a company_id,
    /// otherwise null. People paste passwords into the username field, so never store arbitrary input.
    /// </summary>
    public static string? ForAudit(string? raw, string pattern)
    {
        var trimmed = raw?.Trim();
        return IsValid(trimmed, pattern) ? trimmed : null;
    }
}

public static class LockoutPolicy
{
    public const int MaxIpDelaySeconds = 8;

    /// <summary>
    /// Pause for an IP that keeps failing against one account: 1 s, 2 s, 4 s ... up to 8 s. It is a delay, never a refusal,
    /// so the real owner behind the same NAT address can still sign in with the right password.
    /// </summary>
    public static TimeSpan IpDelay(int failuresFromThisIp, AuthOptions o) => failuresFromThisIp < o.LockoutPerIpMaxAttempts
        ? TimeSpan.Zero
        : TimeSpan.FromSeconds(Math.Min(Math.Pow(2, Math.Min(failuresFromThisIp - o.LockoutPerIpMaxAttempts, 10)), MaxIpDelaySeconds));

    /// <summary>Failures from all IPs together before the account itself is locked.</summary>
    public static int AccountThreshold(AuthOptions o) => o.AccountLockoutMaxAttempts;
}
