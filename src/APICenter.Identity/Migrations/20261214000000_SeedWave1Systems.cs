using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace APICenter.Identity.Migrations;

/// <summary>
/// Wave 1 data only (Identity DB, no legacy DB is touched): the three Systems rows and their OpenIddict scopes
/// ({code}:read, :write, :approve, :sensitive). Idempotent: a row an admin already created is left alone.
/// No model change, so the snapshot is unchanged. Rows this migration inserts carry exact keys: scope Id 'seed-w1:{code}:{suffix}' and
/// Systems.CreatedAt = <see cref="SeededAt"/>. Down deletes only rows with those keys, never a row an admin created before Up ran.
/// Down fails while links or rights still point at a seeded system: remove those first.
/// </summary>
[DbContext(typeof(IdentityDb))]
[Migration("20261214000000_SeedWave1Systems")]
public partial class SeedWave1Systems : Migration
{
    private static readonly (string Code, string Name)[] Systems =
        [("attendtrack", "Attendtrack"), ("hr-labor", "HR Labor"), ("toyo_recruitment", "Toyo Recruitment")];
    private static readonly string[] ScopeSuffixes = ["read", "write", "approve", "sensitive"];
    public const string SeededAt = "2026-12-14T00:00:00.000"; // marker: an admin-created row has its real creation time
    public static string ScopeId(string code, string suffix) => $"seed-w1:{code}:{suffix}";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach (var (code, name) in Systems) // constants only: nothing here comes from input
        {
            migrationBuilder.Sql($"IF NOT EXISTS (SELECT 1 FROM [Systems] WHERE [Code] = N'{code}') INSERT INTO [Systems] ([Code], [Name], [IsActive], [CreatedAt]) VALUES (N'{code}', N'{name}', 1, '{SeededAt}');");
            foreach (var s in ScopeSuffixes)
                migrationBuilder.Sql($"IF NOT EXISTS (SELECT 1 FROM [OpenIddictScopes] WHERE [Name] = N'{code}:{s}') INSERT INTO [OpenIddictScopes] ([Id], [ConcurrencyToken], [Name], [DisplayName]) VALUES (N'{ScopeId(code, s)}', CONVERT(nvarchar(50), NEWID()), N'{code}:{s}', N'{code}:{s}');");
        }
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var (code, _) in Systems)
        {
            foreach (var s in ScopeSuffixes) migrationBuilder.Sql($"DELETE FROM [OpenIddictScopes] WHERE [Id] = N'{ScopeId(code, s)}';");
            migrationBuilder.Sql($"DELETE FROM [Systems] WHERE [Code] = N'{code}' AND [CreatedAt] = '{SeededAt}';");
        }
    }
}
