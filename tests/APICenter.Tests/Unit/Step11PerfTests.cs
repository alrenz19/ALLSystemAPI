using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.AspNetCore.Identity;

namespace APICenter.Tests.Unit;

// Step 11 performance: no COUNT when the page proves the total; Argon2 runs bounded and off the caller thread.
public class Step11PerfTests
{
    [Theory]
    [InlineData(3, 1, 25, 3L)]    // short first page
    [InlineData(10, 3, 25, 60L)]  // short last page: skip 50 + 10
    [InlineData(0, 1, 25, 0L)]    // empty first page
    public void KnownTotal_IsDerived_WithoutCount(int fetched, int page, int size, long total) =>
        Assert.Equal(total, PagedResult<int>.KnownTotal(fetched, new PageQuery(page, size)));

    [Theory]
    [InlineData(25, 1, 25)]  // full page: more may follow
    [InlineData(0, 4, 25)]   // empty deep page: needs the real count
    public void KnownTotal_NeedsCount_WhenUnproven(int fetched, int page, int size) =>
        Assert.Null(PagedResult<int>.KnownTotal(fetched, new PageQuery(page, size)));

    [Fact]
    public async Task RunBounded_RunsOffTheCallerThread_AndReturnsTheResult()
    {
        var caller = Environment.CurrentManagedThreadId;
        var h = new Argon2PasswordHasher();
        var user = new User();
        var hash = await Argon2PasswordHasher.RunBoundedAsync(() => (Environment.CurrentManagedThreadId, h.HashPassword(user, "correct horse battery")), CancellationToken.None);
        Assert.NotEqual(caller, hash.Item1);
        Assert.Equal(PasswordVerificationResult.Success, h.VerifyHashedPassword(user, hash.Item2, "correct horse battery"));
    }
}
