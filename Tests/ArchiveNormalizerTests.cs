using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using Xunit;

namespace EbiFetch.Tests;

public sealed class ArchiveNormalizerTests
{
    private static bool NeverProtected(string _) => false;

    [Fact]
    public void BuildPlan_NormalizesBackslashesWrappersCasingAndDiscardsClutter()
    {
        var entries = new List<ArchiveRawEntry>
        {
            new(@"MyMod-v1.2.3\README.md", 100, 50, false, false),
            new(@"MyMod-v1.2.3\LICENSE.txt", 200, 100, false, false),
            new(@"MyMod-v1.2.3\.git\config", 50, 30, false, false),
            new(@"__MACOSX/MyMod-v1.2.3/._foo", 10, 10, false, false),
            new(@"MyMod-v1.2.3\bepinex\PLUGINS\CoolMod\CoolMod.dll", 1024, 512, false, false),
            new(@"MyMod-v1.2.3\BepInEx\Config\com.cool.mod.cfg", 256, 128, false, false),
            new(@"MyMod-v1.2.3\BepInEx\Patchers\CoolPatcher.dll", 512, 256, false, false),
            new(@"MyMod-v1.2.3\SPT\user\mods\CoolServer\CoolServer.dll", 2048, 1024, false, false),
            new(@"user\mods\CoolServer\config.json", 64, 32, false, false),
            new(@"MyMod-v1.2.3\SPT\user\mods\CoolServer\CHANGELOG.md", 120, 60, false, false),
        };

        string? error = ArchiveNormalizer.BuildPlan(entries, NeverProtected, out var plan);

        Assert.Null(error);
        Assert.NotNull(plan);
        Assert.Equal(5, plan.DiscardedClutter.Count);
        Assert.Equal(5, plan.Files.Count);

        Assert.Contains(plan.Files, f => f.RelativePath == "BepInEx/plugins/CoolMod/CoolMod.dll" && f.Side == FileSides.Client);
        Assert.Contains(plan.Files, f => f.RelativePath == "BepInEx/config/com.cool.mod.cfg" && f.Side == FileSides.Client);
        Assert.Contains(plan.Files, f => f.RelativePath == "BepInEx/patchers/CoolPatcher.dll" && f.Side == FileSides.Client);
        Assert.Contains(plan.Files, f => f.RelativePath == "SPT_Runtime/user/mods/CoolServer/CoolServer.dll" && f.Side == FileSides.Server);
        Assert.Contains(plan.Files, f => f.RelativePath == "SPT_Runtime/user/mods/CoolServer/config.json" && f.Side == FileSides.Server);
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("BepInEx/plugins/../../evil.dll")]
    [InlineData("/etc/passwd")]
    [InlineData(@"C:\Windows\System32\evil.dll")]
    public void BuildPlan_RefusesUnsafePaths(string rawPath)
    {
        var entries = new List<ArchiveRawEntry>
        {
            new(rawPath, 100, 50, false, false)
        };

        string? error = ArchiveNormalizer.BuildPlan(entries, NeverProtected, out var plan);

        Assert.NotNull(error);
        Assert.Null(plan);
    }

    [Fact]
    public void BuildPlan_RefusesSymlinkAndZipBombAndProtectedSelf()
    {
        var symlink = new List<ArchiveRawEntry> { new("BepInEx/plugins/link.dll", 10, 10, false, true) };
        Assert.Contains("symbolic link", ArchiveNormalizer.BuildPlan(symlink, NeverProtected, out _), StringComparison.OrdinalIgnoreCase);

        var bomb = new List<ArchiveRawEntry> { new("BepInEx/plugins/bomb.bin", 500L * 1024 * 1024, 1024, false, false) };
        Assert.Contains("compression ratio", ArchiveNormalizer.BuildPlan(bomb, NeverProtected, out _), StringComparison.OrdinalIgnoreCase);

        var selfOverwrite = new List<ArchiveRawEntry> { new("SPT_Runtime/user/mods/EbiFetch/EbiFetch.dll", 100, 50, false, false) };
        Assert.Contains("protected", ArchiveNormalizer.BuildPlan(
            selfOverwrite,
            p => p.StartsWith("SPT_Runtime/user/mods/EbiFetch/", StringComparison.OrdinalIgnoreCase),
            out _), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildPlan_RefusesUntrackedRootsAndDuplicates()
    {
        var untracked = new List<ArchiveRawEntry> { new("BepInEx/core/0Harmony.dll", 100, 50, false, false) };
        Assert.Contains("outside tracked roots", ArchiveNormalizer.BuildPlan(untracked, NeverProtected, out _), StringComparison.OrdinalIgnoreCase);

        var duplicate = new List<ArchiveRawEntry>
        {
            new("a/BepInEx/plugins/Dup.dll", 100, 50, false, false),
            new("b/bepinex/plugins/dup.dll", 100, 50, false, false)
        };
        Assert.Contains("duplicate", ArchiveNormalizer.BuildPlan(duplicate, NeverProtected, out _), StringComparison.OrdinalIgnoreCase);
    }
}
