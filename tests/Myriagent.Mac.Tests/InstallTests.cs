using Myriagent.Update;
using Xunit;

namespace Myriagent.Mac.Tests;

/// <summary>「應用程式」裡的 app 包互換（真的 APFS）。整條換版流程（下載、驗證、健康閘門、退回）在 tools/mac/update-e2e.mjs</summary>
public sealed class InstallTests : IDisposable
{
    private readonly TestFolder temp = new();
    private readonly InstallLayout layout;

    public InstallTests() => layout = new InstallLayout(temp.Dir("root"));

    public void Dispose() => temp.Dispose();

    private string Version(string release)
    {
        var folder = $"root/versions/{release}";
        temp.File($"{folder}/{CurrentVersion.MarkerPath}", release);
        temp.File($"{folder}/Contents/MacOS/Myriagent", release);
        foreach (var name in ReleasePackageRules.ReservedRootFiles)
            temp.File($"{folder}/{name}", "清單");
        return layout.VersionDirectory(release);
    }

    [Fact]
    public void 換版整包互換_不留下舊的_清單不放進app包()
    {
        // 目前的位置在 ~/Applications 或 /Applications：HOME 是暫存資料夾，所以在暫存資料夾裡
        Assert.SkipUnless(layout.Current.StartsWith("/private/tmp/", StringComparison.Ordinal), $"安裝位置是 {layout.Current}，不在暫存資料夾");
        const string one = "0.2.1-aaaaaaa", two = "0.2.2-bbbbbbb";
        CurrentVersion.Create(layout, Version(one));
        Assert.Equal(one, CurrentVersion.ReleaseOf(layout.Current));
        CurrentVersion.Retarget(layout, Version(two));
        Assert.Equal(two, CurrentVersion.ReleaseOf(layout.Current));
        Assert.Equal(layout.VersionDirectory(two), CurrentVersion.GetTarget(layout));
        Assert.Equal(["Contents"], Directory.EnumerateFileSystemEntries(layout.Current).Select(Path.GetFileName));
        Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(layout.Current)!, "*", new EnumerationOptions { AttributesToSkip = 0 }), p => p.EndsWith(".app", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(layout.VersionDirectory(one), "Contents/MacOS/Myriagent")), "舊版的副本留著才退得回去");
    }

    [Theory]
    [InlineData("/Applications/X.app/Contents/MacOS", "/Applications/X.app")]
    [InlineData("/Applications/X.app/Contents/Resources/app/", "/Applications/X.app")]
    [InlineData("/Users/me/repo/bin", null)]
    public void 執行檔屬於哪個app包(string directory, string? expected) => Assert.Equal(expected, InstallLayout.BundleOf(directory));

    [Fact]
    public void 沒有記號或記號不合格的不算安裝好的()
    {
        Assert.Null(CurrentVersion.ReleaseOf(temp.Dir("empty.app")));
        temp.File($"bad.app/{CurrentVersion.MarkerPath}", "dev");
        Assert.Null(CurrentVersion.ReleaseOf(Path.Combine(temp.Root, "bad.app")));
    }
}
