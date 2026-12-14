using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace APICenter.Modules.Kit;

/// <summary>
/// `version` in read DTOs: base64url(HMAC-SHA256 over the mapped column values in a fixed order), keyed with APICENTER_VERSION_KEY.
/// Legacy updated_at has 1 s resolution, so contended tables hash every mapped column, not just updated_at.
/// The input includes S columns, so an unkeyed hash would let a caller without :sensitive guess them offline from the N/P values
/// it already sees (a wage, an allowance type). The key makes that impossible without the server secret.
/// </summary>
public static class RowVersion
{
    public const string KeyVariable = "APICENTER_VERSION_KEY";
    private static byte[]? _key;

    /// <summary>Set once at startup from APICENTER_VERSION_KEY. Without it (Development, Testing, unit tests) a random per-process key is used:
    /// versions then change on restart, which is harmless for an optimistic-concurrency token.</summary>
    public static void UseKey(byte[] key) => _key = key.Length >= 32 ? key : throw new InvalidOperationException($"{KeyVariable} must be at least 32 bytes.");

    /// <summary>null when blank; throws when set but not base64 of at least 32 bytes.</summary>
    public static byte[]? ParseKey(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        byte[] k;
        try { k = Convert.FromBase64String(base64); } catch (FormatException) { throw new InvalidOperationException($"{KeyVariable} must be base64 of at least 32 bytes."); }
        return k.Length >= 32 ? k : throw new InvalidOperationException($"{KeyVariable} must be base64 of at least 32 bytes.");
    }

    private static byte[] Key => _key ??= ParseKey(Environment.GetEnvironmentVariable(KeyVariable)) ?? RandomNumberGenerator.GetBytes(32);

    public static string Compute(params object?[] values)
    {
        var sb = new StringBuilder();
        foreach (var v in values)
        {
            var s = v switch
            {
                null => "\0N",
                DateTime d => "D" + (d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : d).Ticks.ToString(CultureInfo.InvariantCulture),
                DateTimeOffset o => "D" + o.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture),
                byte[] b => "B" + Convert.ToHexString(b),
                bool f => f ? "T1" : "T0",
                IFormattable f => "V" + f.ToString(null, CultureInfo.InvariantCulture),
                _ => "S" + v,
            };
            sb.Append(s.Length).Append(':').Append(s).Append('|'); // length prefix: ("ab","c") differs from ("a","bc")
        }
        return WebEncoders.Base64UrlEncode(HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>409 stale_version when the client's version no longer matches the row.</summary>
    public static void Check(string current, string? supplied)
    {
        var a = Encoding.UTF8.GetBytes(current);
        var b = Encoding.UTF8.GetBytes(supplied ?? "");
        if (!CryptographicOperations.FixedTimeEquals(a, b)) throw ApiProblem.Stale();
    }
}
