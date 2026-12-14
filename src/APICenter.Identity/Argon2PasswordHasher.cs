using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using Microsoft.AspNetCore.Identity;

namespace APICenter.Identity;

/// <summary>Argon2id (m=19 MiB, t=2, p=1, 16-byte salt). Encoded: $argon2id$v=19$m=..,t=..,p=..$salt$hash (unpadded base64).</summary>
public sealed class Argon2PasswordHasher : IPasswordHasher<User>
{
    private const int MemoryKiB = 19456, Iterations = 2, Parallelism = 1, SaltSize = 16, HashSize = 32;
    private static readonly Lazy<string> Dummy = new(() => Encode(RandomNumberGenerator.GetBytes(SaltSize), MemoryKiB, Iterations, Parallelism, Compute("dummy-password", RandomNumberGenerator.GetBytes(SaltSize), MemoryKiB, Iterations, Parallelism)));

    // Each Argon2 run holds 19 MiB and a core: cap parallel runs at the core count and keep them off the request thread.
    private static readonly SemaphoreSlim Gate = new(Environment.ProcessorCount);

    /// <summary>Runs a hash or verify on the thread pool behind the concurrency cap, so a burst queues instead of exhausting memory or request threads.</summary>
    public static async Task<T> RunBoundedAsync<T>(Func<T> work, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try { return await Task.Run(work, CancellationToken.None); }
        finally { Gate.Release(); }
    }

    public string HashPassword(User user, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        return Encode(salt, MemoryKiB, Iterations, Parallelism, Compute(password, salt, MemoryKiB, Iterations, Parallelism));
    }

    public PasswordVerificationResult VerifyHashedPassword(User user, string? hashedPassword, string providedPassword)
    {
        // no password set yet (NULL until the set-password email is used): same cost as a real verify, no timing tell
        if (hashedPassword is null) { BurnTime(providedPassword); return PasswordVerificationResult.Failed; }
        return Verify(hashedPassword, providedPassword);
    }

    /// <summary>Costs the same as a real verify. Call it for unknown or disabled accounts to equalise timing.</summary>
    public static void BurnTime(string password) => Verify(Dummy.Value, password);

    internal static PasswordVerificationResult Verify(string? encoded, string password)
    {
        if (!TryParse(encoded, out var m, out var t, out var p, out var salt, out var hash)) return PasswordVerificationResult.Failed;
        var actual = Compute(password, salt, m, t, p, hash.Length);
        if (!CryptographicOperations.FixedTimeEquals(actual, hash)) return PasswordVerificationResult.Failed;
        return m == MemoryKiB && t == Iterations && p == Parallelism ? PasswordVerificationResult.Success : PasswordVerificationResult.SuccessRehashNeeded;
    }

    private static byte[] Compute(string password, byte[] salt, int m, int t, int p, int len = HashSize)
    {
        using var a = new Argon2id(Encoding.UTF8.GetBytes(password)) { Salt = salt, MemorySize = m, Iterations = t, DegreeOfParallelism = p };
        return a.GetBytes(len);
    }

    private static string Encode(byte[] salt, int m, int t, int p, byte[] hash) =>
        $"$argon2id$v=19$m={m},t={t},p={p}${B64(salt)}${B64(hash)}";

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=');

    private static byte[] FromB64(string s) => Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));

    private static bool TryParse(string? s, out int m, out int t, out int p, out byte[] salt, out byte[] hash)
    {
        m = t = p = 0; salt = hash = [];
        var parts = s?.Split('$');
        if (parts is not { Length: 6 } || parts[1] != "argon2id" || parts[2] != "v=19") return false;
        var kv = parts[3].Split(',');
        if (kv.Length != 3 || !kv[0].StartsWith("m=") || !kv[1].StartsWith("t=") || !kv[2].StartsWith("p=")) return false;
        if (!int.TryParse(kv[0][2..], out m) || !int.TryParse(kv[1][2..], out t) || !int.TryParse(kv[2][2..], out p)) return false;
        if (m is < 8 or > 1 << 20 || t is < 1 or > 20 || p is < 1 or > 16) return false;
        try { salt = FromB64(parts[4]); hash = FromB64(parts[5]); }
        catch (FormatException) { return false; }
        return salt.Length >= 8 && hash.Length >= 16;
    }
}

public static class PasswordPolicy
{
    public const int Min = 12, Max = 128;
    public static bool IsValid(string? p) => p is { Length: >= Min and <= Max };
}
