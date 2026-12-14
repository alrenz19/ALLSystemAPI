using System.Security.Cryptography;
using System.Text;

namespace APICenter.Identity;

public interface IEncryptionService
{
    /// <summary>`context` is authenticated (AAD): build it with <see cref="PiiContext.Of"/>. Decrypt needs the same value.</summary>
    string Encrypt(string plain, string context);
    string Decrypt(string cipher, string context);
}

/// <summary>Binds a ciphertext to its table, column and row id, so swapping ciphertexts between rows or columns fails the tag check.</summary>
public static class PiiContext
{
    public static string Of(string table, string column, object rowId) => $"{table}.{column}#{rowId}";
}

/// <summary>
/// AES-256-GCM. Output: base64(keyVersion | nonce12 | ciphertext | tag16), random nonce per call.
/// AAD = keyVersion byte + UTF-8 context (table.column#rowId).
/// The key version byte is the first byte of SHA-256(key), so rotation needs no extra setting:
/// set the old key as the previous key and the new one as the current key.
/// </summary>
public sealed class PiiProtector : IEncryptionService
{
    private const int NonceSize = 12, TagSize = 16;
    private readonly byte[] _key;
    private readonly byte _version;
    private readonly Dictionary<byte, byte[]> _all = [];

    public PiiProtector(byte[] key, byte[]? previousKey = null)
    {
        _key = CheckKey(key);
        _version = VersionOf(key);
        _all[_version] = key;
        if (previousKey is not null)
        {
            CheckKey(previousKey);
            var pv = VersionOf(previousKey);
            if (pv == _version) throw new ArgumentException("Previous key collides with the current key version.");
            _all[pv] = previousKey;
        }
    }

    private static byte[] CheckKey(byte[] key) =>
        key is { Length: 32 } ? key : throw new ArgumentException("PII key must be exactly 32 bytes (AES-256).");

    internal static byte VersionOf(byte[] key) => SHA256.HashData(key)[0];

    public static byte[] ParseKey(string? base64, string name)
    {
        if (string.IsNullOrWhiteSpace(base64)) throw new InvalidOperationException($"{name} is not set.");
        try { return CheckKey(Convert.FromBase64String(base64)); }
        catch (FormatException) { throw new InvalidOperationException($"{name} must be base64 of 32 bytes."); }
        catch (ArgumentException) { throw new InvalidOperationException($"{name} must be base64 of 32 bytes."); }
    }

    private static byte[] Aad(byte version, string context)
    {
        if (string.IsNullOrEmpty(context)) throw new ArgumentException("A PII context (table, column, row id) is required.", nameof(context));
        var c = Encoding.UTF8.GetBytes(context);
        var aad = new byte[1 + c.Length];
        aad[0] = version;
        c.CopyTo(aad, 1);
        return aad;
    }

    public string Encrypt(string plain, string context)
    {
        var data = Encoding.UTF8.GetBytes(plain);
        var buf = new byte[1 + NonceSize + data.Length + TagSize];
        buf[0] = _version;
        var nonce = buf.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, data, buf.AsSpan(1 + NonceSize, data.Length), buf.AsSpan(1 + NonceSize + data.Length, TagSize), Aad(_version, context));
        return Convert.ToBase64String(buf);
    }

    public string Decrypt(string cipher, string context)
    {
        var buf = Convert.FromBase64String(cipher);
        if (buf.Length < 1 + NonceSize + TagSize) throw new CryptographicException("Ciphertext is too short.");
        if (!_all.TryGetValue(buf[0], out var key)) throw new CryptographicException("Unknown key version.");
        var ctLen = buf.Length - 1 - NonceSize - TagSize;
        var plain = new byte[ctLen];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(buf.AsSpan(1, NonceSize), buf.AsSpan(1 + NonceSize, ctLen), buf.AsSpan(1 + NonceSize + ctLen, TagSize), plain, Aad(buf[0], context));
        return Encoding.UTF8.GetString(plain);
    }
}

/// <summary>HMAC-SHA256 blind index: exact-match lookup and uniqueness for email without storing it in clear.</summary>
public sealed class BlindIndex(byte[] key)
{
    private readonly byte[] _key = key is { Length: >= 32 } ? key : throw new ArgumentException("Email hash key must be at least 32 bytes.");

    public byte[] Hash(string email) =>
        HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant()));
}
