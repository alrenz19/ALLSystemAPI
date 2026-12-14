using System.Security.Cryptography;
using APICenter.Identity;
using Microsoft.AspNetCore.Identity;

namespace APICenter.Tests.Unit;

public class PiiProtectorTests
{
    private static byte[] Key() => RandomNumberGenerator.GetBytes(32);
    private static readonly string Ctx = PiiContext.Of("Users", "EmailEnc", Guid.Parse("11111111-1111-1111-1111-111111111111"));

    // Step 7 fix: AAD binds table, column and row id (ciphertext swap between rows or columns is rejected)
    [Fact]
    public void CiphertextMovedToAnotherRow_IsRejected()
    {
        var p = new PiiProtector(Key());
        var c = p.Encrypt("a@b.example", PiiContext.Of("Users", "EmailEnc", 1));
        Assert.ThrowsAny<CryptographicException>(() => p.Decrypt(c, PiiContext.Of("Users", "EmailEnc", 2)));
    }

    [Fact]
    public void CiphertextMovedToAnotherColumnOrTable_IsRejected()
    {
        var p = new PiiProtector(Key());
        var c = p.Encrypt("Juan", PiiContext.Of("Users", "FullNameEnc", 1));
        Assert.ThrowsAny<CryptographicException>(() => p.Decrypt(c, PiiContext.Of("Users", "EmailEnc", 1)));
        Assert.ThrowsAny<CryptographicException>(() => p.Decrypt(c, PiiContext.Of("EmailOutbox", "FullNameEnc", 1)));
        Assert.Equal("Juan", p.Decrypt(c, PiiContext.Of("Users", "FullNameEnc", 1)));
    }

    [Fact]
    public void EmptyContext_IsRefused()
    {
        var p = new PiiProtector(Key());
        Assert.Throws<ArgumentException>(() => p.Encrypt("x", ""));
    }

    [Theory]
    [InlineData("a@b.example")]
    [InlineData("Juan Dela Cruz Ñandú 日本")]
    [InlineData("")]
    public void RoundTrip(string plain)
    {
        var p = new PiiProtector(Key());
        Assert.Equal(plain, p.Decrypt(p.Encrypt(plain, Ctx), Ctx));
    }

    [Fact]
    public void RandomNonce_SamePlaintextGivesDifferentCiphertext()
    {
        var p = new PiiProtector(Key());
        Assert.NotEqual(p.Encrypt("same", Ctx), p.Encrypt("same", Ctx));
    }

    [Fact]
    public void CiphertextFormat_VersionNonceCiphertextTag()
    {
        var p = new PiiProtector(Key());
        var raw = Convert.FromBase64String(p.Encrypt("abcd", Ctx));
        Assert.Equal(1 + 12 + 4 + 16, raw.Length);
    }

    [Fact]
    public void TamperedCiphertext_IsRejected()
    {
        var p = new PiiProtector(Key());
        var raw = Convert.FromBase64String(p.Encrypt("secret", Ctx));
        raw[^1] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => p.Decrypt(Convert.ToBase64String(raw), Ctx));
    }

    [Fact]
    public void WrongKey_IsRejected()
    {
        var cipher = new PiiProtector(Key()).Encrypt("secret", Ctx);
        Assert.ThrowsAny<CryptographicException>(() => new PiiProtector(Key()).Decrypt(cipher, Ctx));
    }

    [Fact]
    public void KeyRotation_PreviousKeyStillDecrypts_NewDataUsesCurrentKey()
    {
        var oldKey = Key();
        var oldCipher = new PiiProtector(oldKey).Encrypt("legacy", Ctx);
        var newKey = Key();
        var rotated = new PiiProtector(newKey, oldKey);
        Assert.Equal("legacy", rotated.Decrypt(oldCipher, Ctx));
        // data written now must be readable with the new key alone (old key can be retired later)
        Assert.Equal("fresh", new PiiProtector(newKey).Decrypt(rotated.Encrypt("fresh", Ctx), Ctx));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(33)]
    public void KeyMustBe32Bytes(int len) => Assert.Throws<ArgumentException>(() => new PiiProtector(new byte[len]));

    [Fact]
    public void ParseKey_RejectsMissingAndMalformed()
    {
        Assert.Throws<InvalidOperationException>(() => PiiProtector.ParseKey(null, "K"));
        Assert.Throws<InvalidOperationException>(() => PiiProtector.ParseKey("not base64!!", "K"));
        Assert.Throws<InvalidOperationException>(() => PiiProtector.ParseKey(Convert.ToBase64String(new byte[10]), "K"));
        Assert.Equal(32, PiiProtector.ParseKey(Convert.ToBase64String(Key()), "K").Length);
    }
}

public class BlindIndexTests
{
    private static readonly byte[] K = RandomNumberGenerator.GetBytes(32);

    [Fact]
    public void IsCaseAndWhitespaceInsensitive_AndFixedLength()
    {
        var b = new BlindIndex(K);
        Assert.Equal(b.Hash("Ana@Corp.example"), b.Hash("  ana@corp.example "));
        Assert.Equal(32, b.Hash("x@y.example").Length);
    }

    [Fact]
    public void DifferentEmail_OrDifferentKey_GivesDifferentHash()
    {
        var b = new BlindIndex(K);
        Assert.NotEqual(b.Hash("a@x.example"), b.Hash("b@x.example"));
        Assert.NotEqual(b.Hash("a@x.example"), new BlindIndex(RandomNumberGenerator.GetBytes(32)).Hash("a@x.example"));
    }

    [Fact]
    public void ShortKey_IsRejected() => Assert.Throws<ArgumentException>(() => new BlindIndex(new byte[8]));
}

public class Argon2PasswordHasherTests
{
    private static readonly Argon2PasswordHasher H = new();
    private static readonly User U = new();

    [Fact]
    public void HashThenVerify_Succeeds_WrongPasswordFails()
    {
        var hash = H.HashPassword(U, "correct horse battery");
        Assert.Equal(PasswordVerificationResult.Success, H.VerifyHashedPassword(U, hash, "correct horse battery"));
        Assert.Equal(PasswordVerificationResult.Failed, H.VerifyHashedPassword(U, hash, "correct horse batterY"));
    }

    [Fact]
    public void Hash_IsArgon2idWithAgreedParameters_AndSalted()
    {
        var a = H.HashPassword(U, "same-password-123");
        Assert.StartsWith("$argon2id$v=19$m=19456,t=2,p=1$", a);
        Assert.NotEqual(a, H.HashPassword(U, "same-password-123"));
        Assert.DoesNotContain("same-password-123", a);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plaintext")]
    [InlineData("$argon2id$v=19$m=19456,t=2,p=1$@@@$@@@")]
    [InlineData("$argon2i$v=19$m=19456,t=2,p=1$c2FsdHNhbHRzYWx0$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=99999999,t=2,p=1$c2FsdHNhbHRzYWx0$aGFzaGhhc2hoYXNoaGFzaA")]
    public void GarbageOrHostileEncoding_FailsWithoutThrowing(string? encoded) =>
        Assert.Equal(PasswordVerificationResult.Failed, H.VerifyHashedPassword(U, encoded!, "x"));

    [Theory]
    [InlineData("short", false)]
    [InlineData("exactly12chr", true)]
    [InlineData(null, false)]
    public void PasswordPolicy_Min12(string? pw, bool ok) => Assert.Equal(ok, PasswordPolicy.IsValid(pw));

    [Fact]
    public void PasswordPolicy_Max128() =>
        Assert.True(PasswordPolicy.IsValid(new string('a', 128)) && !PasswordPolicy.IsValid(new string('a', 129)));
}
