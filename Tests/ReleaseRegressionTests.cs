using EbiFetch.Server.Services;
using EbiFetch.Server.Models;
using Xunit;

namespace EbiFetch.Tests;

public sealed class ReleaseRegressionTests
{
    [Theory]
    [InlineData(">=5.0.2 <5.1.0", "5.0.1")]
    [InlineData(">=5.0.0 <5.0.2", "5.0.2")]
    public void SelfUpdateRespectsPatchExclusion(string constraint, string server)
    {
        var release = new ForgeModVersion(1, "2.0.5", "https://example.test/a", 10, constraint, "", [], "");
        Assert.Null(ForgeClient.SelectSelfUpdateVersion([release], server, "2.0.4"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RepairHonorsPin(bool addon)
    {
        var release = new ForgeModVersion(1, "2.0.5", "https://example.test/a", 10, "~5.0.0", "", [], "");
        var pinned = new ModEntry { Name = "test", Version = "2.0.4", PinVersion = true };
        Assert.Throws<InvalidOperationException>(() => ForgeClient.SelectRepairVersion([release], "5.0.0", pinned, addon));
        Assert.Equal(release, ForgeClient.SelectRepairVersion([release], "5.0.0", pinned with { PinVersion = false }, addon));
        var exact = release with { Version = "2.0.4" };
        Assert.Equal(exact, ForgeClient.SelectRepairVersion([release, exact], "5.0.0", pinned, addon));
        Assert.Null(ForgeClient.SelectBestVersion([release with { SptVersions = ["5.0.1"] }], "5.0.0"));
    }
    [Fact]
    public void ExcludedDocsCountTowardBudget()
    {
        var error = ArchiveNormalizer.BuildPlan([
            new("README.md", ArchiveNormalizer.MaxUnpackedBytes + 1, ArchiveNormalizer.MaxUnpackedBytes, false, false),
            new("BepInEx/plugins/Example.dll", 1, 1, false, false)
        ], _ => false, true, out _, out _, out _);
        Assert.Contains("unpacked size", error);
    }

    [Fact]
    public void OrdinaryDotDirectoryAllowed()
    {
        var error = ArchiveNormalizer.BuildPlan([
            new("./", 0, 0, true, false),
            new("./BepInEx/plugins/Example.dll", 1, 1, false, false)
        ], _ => false, out _);
        Assert.Null(error);
    }

    [Fact]
    public void ResolveLoadedInstallationWhenCwdIsAnotherServer()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var mod = Directory.CreateDirectory(Path.Combine(dir.FullName, "A", "SPT_Runtime", "user", "mods", "EbiFetch"));
            var cwd = Directory.CreateDirectory(Path.Combine(dir.FullName, "B", "SPT_Runtime"));
            Directory.CreateDirectory(Path.Combine(cwd.FullName, "user", "mods"));
            var layout = ServerPathService.DetectLayout(mod.FullName, cwd.FullName);
            Assert.Equal(mod.FullName, layout.ModFolder);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void TrackedMarkdownLicense()
    {
        var error = ArchiveNormalizer.BuildPlan([
            new("BepInEx/plugins/Test/LICENSE.md", 100, 100, false, false),
            new("BepInEx/plugins/Test/Example.dll", 1, 1, false, false)
        ], _ => false, out var plan);
        Assert.Null(error);
        Assert.Equal(2, plan!.Files.Count);
    }

    [Fact]
    public void SelectCompatibleBuild()
    {
        var ok = new ForgeModVersion(1, "1.0.0", "https://example.test/a", 1000, "~5.0.0", "compatible", [], "");
        var wrong = ok with { Id = 2, Version = "2.0.0", SptVersionConstraint = ">=4.1.0 < 5.0.0" };
        Assert.Equal(1, ForgeClient.SelectBestVersion([wrong, ok], "5.0.0")!.Id);
    }
}
