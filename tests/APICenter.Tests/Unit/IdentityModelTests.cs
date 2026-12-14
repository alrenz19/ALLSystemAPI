using System.Reflection;
using APICenter.Identity;
using APICenter.Identity.Migrations;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace APICenter.Tests.Unit;

public class IdentityModelTests
{
    // Never opened: ToQueryString and Model do not connect.
    private static IdentityDb Db() => new(new DbContextOptionsBuilder<IdentityDb>()
        .UseSqlServer("Server=unit-test-placeholder;Database=x;Integrated Security=true").Options);

    [Fact]
    public void AccessSnapshot_TranslatesToOneSelectOnUsers()
    {
        using var db = Db();
        var sql = AccessQueries.Snapshot(db, Guid.NewGuid(), "client-a", "sample").ToQueryString();
        Assert.Contains("FROM [Users]", sql);
        Assert.Contains("[UserSystemLinks]", sql);
        Assert.Contains("[Systems]", sql);
        Assert.Contains("[OpenIddictApplications]", sql);
        Assert.DoesNotContain("GO", sql.Split('\n').Select(l => l.Trim()));
    }

    [Fact]
    public void OtherAccessQueriesTranslate()
    {
        using var db = Db();
        Assert.Contains("[ApproverRights]", AccessQueries.ApprovalTypes(db, Guid.NewGuid(), "sample").ToQueryString());
        Assert.Contains("[ApproverRights]", AccessQueries.ApprovalSystems(db, Guid.NewGuid()).ToQueryString());
        Assert.Contains("[Systems]", AccessQueries.Client(db, "c", "sample").ToQueryString());
    }

    [Fact]
    public void ClientDisabledMarker_MatchesWhatTheAdminApiWrites()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, System.Text.Json.JsonElement> { ["disabled"] = System.Text.Json.JsonSerializer.SerializeToElement(true) });
        Assert.True(AccessQueries.ClientDisabled(json));
        Assert.False(AccessQueries.ClientDisabled("{}"));
        Assert.False(AccessQueries.ClientDisabled(null));
    }

    [Fact]
    public void LockoutIncrementIsOneAtomicUpdateWithOutput()
    {
        var sql = AccessQueries.RegisterFailureSql;
        Assert.Contains("AccessFailedCount = CASE WHEN AccessFailedCount + 1", sql);
        Assert.Contains("OUTPUT inserted.AccessFailedCount", sql);
        Assert.DoesNotContain("SELECT", sql, StringComparison.OrdinalIgnoreCase); // no read-then-write
    }

    [Fact]
    public void Model_UniqueKeysAndNoPlaintextEmail()
    {
        using var db = Db();
        var users = db.Model.FindEntityType(typeof(User))!;
        var nameIdx = users.GetIndexes().Single(i => i.Properties.Single().Name == nameof(User.NormalizedUserName));
        Assert.True(nameIdx.IsUnique); Assert.Null(nameIdx.GetFilter());
        Assert.True(users.GetIndexes().Single(i => i.Properties.Single().Name == nameof(User.EmailHash)).IsUnique);
        Assert.Contains(db.Model.FindEntityType(typeof(IdentityUserRole<Guid>))!.GetIndexes(), i => i.IsUnique && i.Properties.Single().Name == "UserId");
        Assert.Equal(32, users.FindProperty(nameof(User.UserName))!.GetMaxLength());
        Assert.False(db.Model.FindEntityType(typeof(AuditEntry))!.GetForeignKeys().Any());
    }

    [Fact]
    public void Roles_AreSeededWithFixedGuids()
    {
        using var db = Db();
        var seed = db.GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>().Model.FindEntityType(typeof(Role))!.GetSeedData().Select(d => (Guid)d["Id"]!).ToHashSet();
        Assert.Equal([IdentityDb.SystemAdminRoleId, IdentityDb.ApproverRoleId, IdentityDb.UserRoleId], seed.OrderBy(x => x.ToString()).ToArray());
    }

    [Fact]
    public void InitialMigration_HasDown_ThatDropsWhatUpCreated()
    {
        var m = new Initial();
        var up = Ops(m, "Up");
        var down = Ops(m, "Down");
        var created = up.OfType<CreateTableOperation>().Select(o => o.Name).ToHashSet();
        var dropped = down.OfType<DropTableOperation>().Select(o => o.Name).ToHashSet();
        Assert.Contains("Users", created); Assert.Contains("Roles", created); Assert.Contains("AuditLog", created);
        Assert.True(created.SetEquals(dropped));
        Assert.Equal(3, up.OfType<InsertDataOperation>().Sum(o => o.Values.GetLength(0)));
    }

    private static IReadOnlyList<MigrationOperation> Ops(Migration m, string method)
    {
        var b = new MigrationBuilder("Microsoft.EntityFrameworkCore.SqlServer");
        typeof(Migration).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance, [typeof(MigrationBuilder)])!.Invoke(m, [b]);
        return b.Operations;
    }
}
