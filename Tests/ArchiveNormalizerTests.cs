using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using Xunit;

namespace EbiFetch.Tests;

public sealed class ArchiveNormalizerTests
{
    private static bool NeverProtected(string _) => false;

    [Fact]
    public void BuildPlan_NormalizesBackslashesWrappersCasingAndKeepsTrackedDocs()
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
            new(@"MyMod-v1.2.3\escapefromtarkov_data\Managed\Unity.VectorGraphics.dll", 768, 384, false, false),
            new(@"MyMod-v1.2.3\EscapeFromTarkov_Data\StreamingAssets\Windows\custom.bundle", 4096, 2048, false, false),
            new(@"MyMod-v1.2.3\SPT\user\mods\CoolServer\CoolServer.dll", 2048, 1024, false, false),
            new(@"MyMod-v1.2.3\SPT\user\mods\CoolServer\LICENSE", 400, 200, false, false),
            new(@"MyMod-v1.2.3\BepInEx\plugins\CoolMod\LICENSE.txt", 300, 150, false, false),
            new(@"user\mods\CoolServer\config.json", 64, 32, false, false),
            new(@"MyMod-v1.2.3\SPT\user\mods\CoolServer\CHANGELOG.md", 120, 60, false, false),
        };

        string? error = ArchiveNormalizer.BuildPlan(entries, NeverProtected, true, out var plan, out _, out _);

        Assert.Null(error);
        Assert.NotNull(plan);
        Assert.Equal(4, plan.DiscardedClutter.Count);
        Assert.Equal(10, plan.Files.Count);

        Assert.Contains(plan.Files, f => f.RelativePath == "BepInEx/plugins/CoolMod/CoolMod.dll" && f.Side == FileSides.Client);
        Assert.Contains(plan.Files, f => f.RelativePath == "BepInEx/plugins/CoolMod/LICENSE.txt" && f.Side == FileSides.Client);
        Assert.Contains(plan.Files, f => f.RelativePath == "BepInEx/config/com.cool.mod.cfg" && f.Side == FileSides.Client);
        Assert.Contains(plan.Files, f => f.RelativePath == "BepInEx/patchers/CoolPatcher.dll" && f.Side == FileSides.Client);
        Assert.Contains(plan.Files, f => f.RelativePath == "EscapeFromTarkov_Data/Managed/Unity.VectorGraphics.dll" && f.Side == FileSides.Client);
        Assert.Contains(plan.Files, f => f.RelativePath == "EscapeFromTarkov_Data/StreamingAssets/Windows/custom.bundle" && f.Side == FileSides.Client);
        Assert.Contains(plan.Files, f => f.RelativePath == "SPT_Runtime/user/mods/CoolServer/CoolServer.dll" && f.Side == FileSides.Server);
        Assert.Contains(plan.Files, f => f.RelativePath == "SPT_Runtime/user/mods/CoolServer/LICENSE" && f.Side == FileSides.Server);
        Assert.Contains(plan.Files, f => f.RelativePath == "SPT_Runtime/user/mods/CoolServer/config.json" && f.Side == FileSides.Server);
    }

    [Theory]
    [InlineData("BepInEx/config/.ebifetch-originals/test")]
    [InlineData("BepInEx/config/.ebifetch-ledger.json")]
    [InlineData("../evil.dll")]
    [InlineData("BepInEx/plugins/../../evil.dll")]
    [InlineData("/etc/passwd")]
    [InlineData(@"C:\Windows\System32\evil.dll")]
    [InlineData("BepInEx/plugins/Mod.dll:evil")]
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

        var selfOverwrite = new List<ArchiveRawEntry> { new("SPT_Runtime/user/mods/EbiFetch/EbiFetchServer.dll", 100, 50, false, false) };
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

    [Fact]
    public void BuildPlan_CanDiscardUntrackedFilesWhenConfirmedWhileStillRefusingEmptyOrUnsafeArchives()
    {
        var mixed = new List<ArchiveRawEntry>
        {
            new("BepInEx/plugins/ScopeWheelZoom/ScopeWheelZoom.dll", 1024, 512, false, false),
            new("build-info.json", 120, 80, false, false),
            new("FORGE-SUBMISSION.md", 200, 100, false, false),
            new("README.md", 300, 150, false, false)
        };

        // Strict default reports untracked files and installable count
        string? errStrict = ArchiveNormalizer.BuildPlan(mixed, NeverProtected, false, out var strictPlan, out var untracked, out int installable);
        Assert.NotNull(errStrict);
        Assert.Null(strictPlan);
        Assert.Equal(1, installable);
        Assert.Equal(["build-info.json", "FORGE-SUBMISSION.md", "README.md"], untracked);

        // Opt-in discard installs tracked DLL and counts build-info.json + .md files as discarded
        string? errIgnored = ArchiveNormalizer.BuildPlan(mixed, NeverProtected, true, out var plan, out var remainingUntracked, out int ignoredInstallable);
        Assert.Null(errIgnored);
        Assert.NotNull(plan);
        Assert.Empty(remainingUntracked);
        Assert.Equal(1, ignoredInstallable);
        Assert.Single(plan.Files);
        Assert.Equal("BepInEx/plugins/ScopeWheelZoom/ScopeWheelZoom.dll", plan.Files[0].RelativePath);
        Assert.Contains("build-info.json", plan.DiscardedClutter);

        // Archive with ONLY untracked files still fails even with ignoreUntrackedFiles=true
        var untrackedOnly = new List<ArchiveRawEntry> { new("build-info.json", 100, 50, false, false) };
        string? errOnly = ArchiveNormalizer.BuildPlan(untrackedOnly, NeverProtected, true, out var onlyPlan, out _, out int onlyInstallable);
        Assert.NotNull(errOnly);
        Assert.Null(onlyPlan);
        Assert.Equal(0, onlyInstallable);
    }

    [Fact]
    public void ForEachPlannedFile_ExtractsSolidSevenZipWithScopeExclusionSinglePass()
    {
        if (!OperatingSystem.IsMacOS() && !File.Exists("/usr/bin/7z"))
        {
            return;
        }

        string dir = Path.Combine(Path.GetTempPath(), $"ebifetch-7z-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string src = Path.Combine(dir, "src");
            Directory.CreateDirectory(Path.Combine(src, "BepInEx", "plugins", "SolidMod"));
            File.WriteAllText(Path.Combine(src, "README.md"), "clutter-to-skip");
            File.WriteAllText(Path.Combine(src, "BepInEx", "plugins", "SolidMod", "a.bin"), new string('A', 65536));
            File.WriteAllText(Path.Combine(src, "BepInEx", "plugins", "SolidMod", "b.bin"), new string('B', 65536));
            File.WriteAllText(Path.Combine(src, "BepInEx", "plugins", "SolidMod", "c.bin"), new string('C', 65536));

            string archivePath = Path.Combine(dir, "solid.7z");
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/7z", $"a -ms=on \"{archivePath}\" .")
            {
                WorkingDirectory = src,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (OperatingSystem.IsMacOS())
            {
                psi.FileName = "/usr/bin/tar";
                psi.Arguments = $"--format 7zip -cf \"{archivePath}\" BepInEx README.md";
            }
            using var proc = System.Diagnostics.Process.Start(psi)!;
            proc.WaitForExit();
            Assert.Equal(0, proc.ExitCode);

            var entries = ArchiveNormalizer.ListEntries(archivePath);
            string? err = ArchiveNormalizer.BuildPlan(entries, NeverProtected, true, out var plan, out _, out _);
            Assert.Null(err);
            Assert.NotNull(plan);
            Assert.Equal(3, plan!.Files.Count);
            Assert.Single(plan.DiscardedClutter);

            var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ArchiveNormalizer.ForEachPlannedFile(archivePath, plan, (planned, stream) =>
            {
                using var sr = new StreamReader(stream);
                extracted[planned.RelativePath] = sr.ReadToEnd();
            });

            Assert.Equal(3, extracted.Count);
            Assert.Equal(new string('A', 65536), extracted["BepInEx/plugins/SolidMod/a.bin"]);
            Assert.Equal(new string('B', 65536), extracted["BepInEx/plugins/SolidMod/b.bin"]);
            Assert.Equal(new string('C', 65536), extracted["BepInEx/plugins/SolidMod/c.bin"]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void ListAndExtract_DetectsZipByMagicBytesEvenWhenNamed7z()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ebifetch-misnamed-{Guid.NewGuid():N}.7z");
        try
        {
            using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("BepInEx/plugins/BringBackConcussion/BringBackConcussion.dll");
                using var sw = new StreamWriter(entry.Open());
                sw.Write("fake-dll-bytes");
            }

            var entries = ArchiveNormalizer.ListEntries(path);
            string? err = ArchiveNormalizer.BuildPlan(entries, NeverProtected, out var plan);
            Assert.Null(err);
            Assert.NotNull(plan);
            Assert.Single(plan!.Files);

            string? extracted = null;
            ArchiveNormalizer.ForEachPlannedFile(path, plan, (_, stream) =>
            {
                using var sr = new StreamReader(stream);
                extracted = sr.ReadToEnd();
            });
            Assert.Equal("fake-dll-bytes", extracted);
        }
        finally
        {
            try { File.Delete(path); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Audit_TrackedMarkdownLicense_AndReadmePreserved()
    {
        var entries = new List<ArchiveRawEntry>
        {
            new("BepInEx/plugins/Test/Example.dll", 128, 64, false, false),
            new("BepInEx/plugins/Test/LICENSE.md", 64, 32, false, false),
            new("BepInEx/plugins/Test/License.txt", 64, 32, false, false),
            new("BepInEx/plugins/Test/LICENSE", 64, 32, false, false),
            new("BepInEx/plugins/Test/README.md", 64, 32, false, false),
            new("LICENSE.md", 64, 32, false, false)
        };

        string? err = ArchiveNormalizer.BuildPlan(entries, NeverProtected, true, out var plan, out _, out _);
        Assert.Null(err);
        Assert.NotNull(plan);

        var paths = plan!.Files.Select(f => f.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("BepInEx/plugins/Test/Example.dll", paths);
        Assert.Contains("BepInEx/plugins/Test/LICENSE.md", paths);
        Assert.Contains("BepInEx/plugins/Test/License.txt", paths);
        Assert.Contains("BepInEx/plugins/Test/LICENSE", paths);
        Assert.Contains("BepInEx/plugins/Test/README.md", paths);
        Assert.DoesNotContain("LICENSE.md", paths);
    }
}
