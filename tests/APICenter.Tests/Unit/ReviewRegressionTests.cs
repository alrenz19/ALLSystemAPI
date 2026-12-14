using System.Collections.Immutable;
using APICenter.Api.Auth;
using APICenter.Identity;
using APICenter.Modules.Kit;
using APICenter.Tests.Modules.Sample;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace APICenter.Tests.Unit;

// Step 6 review regressions. Each test fails on the code before the fix.
public class ReviewRegressionTests
{
    // Never opened: ToQueryString does not connect.
    private static SampleDb Sample() => new(new DbContextOptionsBuilder<SampleDb>().UseMySQL("Server=127.0.0.1;Database=never_opened").Options);

    [Fact]
    public void LockingRows_SendsTheForUpdateSqlUnwrapped_EvenOnASoftDeleteFilteredEntity()
    {
        using var db = Sample();
        var sql = Locking.RowsQuery(db.Items, $"SELECT * FROM sample_items WHERE id = {1} AND deleted_at IS NULL FOR UPDATE").ToQueryString();
        Assert.DoesNotContain("FROM (", sql, StringComparison.OrdinalIgnoreCase);    // no derived table around FOR UPDATE
        Assert.EndsWith("FOR UPDATE", sql.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlainFromSql_OnAFilteredEntity_IsWrapped_WhichIsWhyTheHelperExists()
    {
        using var db = Sample();
        var sql = db.Items.FromSql($"SELECT * FROM sample_items WHERE id = {1} FOR UPDATE").ToQueryString();
        Assert.Contains("FROM (", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LockingRows_RejectsSqlWithoutForUpdate()
    {
        using var db = Sample();
        Assert.Throws<ArgumentException>(() => Locking.RowsQuery(db.Items, $"SELECT * FROM sample_items WHERE id = {1}"));
    }

    [Fact]
    public void RefreshPrincipal_KeepsTheAuthorizationId_SoReuseRevokesTheWholeFamily()
    {
        var p = TokenEndpoint.Build(Guid.NewGuid().ToString(), "app", ImmutableArray.Create("offline_access"), "User", "stamp", DateTimeOffset.UtcNow, "auth-1");
        Assert.Equal("auth-1", p.GetAuthorizationId());
    }

    [Fact]
    public void AuthTime_IsAnIntegerClaim_BecauseOpenIddictRejectsAStringOneAtSignIn()
    {
        var p = TokenEndpoint.Build(Guid.NewGuid().ToString(), "app", ImmutableArray.Create("offline_access"), "User", "stamp", DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        var c = p.FindFirst(TokenEndpoint.AuthTimeClaim)!;
        Assert.Equal(System.Security.Claims.ClaimValueTypes.Integer64, c.ValueType);
        Assert.Equal("1700000000", c.Value);   // the refresh path parses it back with long.TryParse
    }

    [Fact]
    public void UserWithoutPassword_FailsVerify_WithoutThrowing()
    {
        Assert.Equal(PasswordVerificationResult.Failed, new Argon2PasswordHasher().VerifyHashedPassword(new User(), null, "any-password-123"));
    }
}
