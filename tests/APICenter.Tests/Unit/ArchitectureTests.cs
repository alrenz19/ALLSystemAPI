using System.Reflection;
using System.Text.RegularExpressions;
using APICenter.Api;
using APICenter.Modules.Kit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace APICenter.Tests.Unit;

public partial class ArchitectureTests
{
    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "APICenter.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("APICenter.slnx not found.");
    }

    [GeneratedRegex(@"APICenter\.Modules\.(\w+)")]
    private static partial Regex ModuleRef();

    [Fact]
    public void ModulesNeverReferenceEachOther_OnlyKit()
    {
        var modules = Path.Combine(RepoRoot(), "src", "APICenter.Modules");
        var bad = new List<string>();
        foreach (var dir in Directory.GetDirectories(modules))
        {
            var self = Path.GetFileName(dir);
            if (self is "Kit" or "bin" or "obj") continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
                foreach (Match m in ModuleRef().Matches(File.ReadAllText(f)))
                    if (m.Groups[1].Value != self && m.Groups[1].Value != "Kit") bad.Add($"{Path.GetRelativePath(modules, f)} -> {m.Value}");
        }
        Assert.Empty(bad);
    }

    [Fact]
    public void ModulesProject_ReferencesNoInternalProject()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", "APICenter.Modules", "APICenter.Modules.csproj"));
        Assert.DoesNotContain("ProjectReference", csproj);
    }

    [Fact]
    public void LegacyDbContexts_HaveNoMigrations()
    {
        // A legacy module context must never carry migrations (no DDL on legacy databases). Scans Modules, Api and the test Sample module.
        var asms = new[] { typeof(ModuleDefinition).Assembly, typeof(ModuleCatalog).Assembly, typeof(ArchitectureTests).Assembly };
        Assert.DoesNotContain(asms.SelectMany(a => a.GetTypes()), t => t.GetCustomAttribute<MigrationAttribute>() is not null);
        Assert.DoesNotContain(asms.SelectMany(a => a.GetTypes()), t => t.IsSubclassOf(typeof(DbContext)) && t.GetCustomAttribute<DbContextAttribute>() is not null);
    }

    [Fact]
    public void SourcesContainNoSecrets()
    {
        var hit = new List<string>();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.*", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && (f.EndsWith(".cs") || f.EndsWith(".json"))))
        {
            var text = File.ReadAllText(f);
            if (Regex.IsMatch(text, @"(?i)(password|pwd)\s*=\s*[^;<""{$ ][^;""]*;") || text.Contains("BEGIN PRIVATE KEY", StringComparison.Ordinal)) hit.Add(f);
        }
        Assert.Empty(hit);
    }

    [Fact]
    public void ModuleHost_RejectsReservedRouteNames()
    {
        var def = new ModuleDefinition("admin", "Admin", (_, _) => { }, _ => { }, null, false);
        Assert.Throws<InvalidOperationException>(() =>
            ModuleHost.Register(new Microsoft.Extensions.DependencyInjection.ServiceCollection(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), def));
    }

    [Fact]
    public void WaveOneCatalog_HasTheThreeReadOnlyModules() =>
        Assert.Equal(["attendtrack", "hr-labor", "toyo_recruitment"], ModuleCatalog.All.Select(m => m.Code).Order());
}
