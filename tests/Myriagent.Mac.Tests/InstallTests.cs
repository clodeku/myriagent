using Myriagent.Core;
using Myriagent.Schedules;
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

    [Fact]
    public void 換到一半當掉留下的_下次換版清掉()
    {
        Assert.SkipUnless(layout.Current.StartsWith("/private/tmp/", StringComparison.Ordinal), layout.Current);
        var parent = Path.GetDirectoryName(layout.Current)!;
        var left = Directory.CreateDirectory(Path.Combine(parent, $".{Path.GetFileNameWithoutExtension(layout.Current)}.new-99999.app")).FullName;
        CurrentVersion.Create(layout, Version("0.2.3-ccccccc"));
        Assert.False(Directory.Exists(left));
        Assert.True(CurrentVersion.CanReplace(layout));
        Assert.False(CurrentVersion.CanWrite("/usr/bin"));
    }

    /// <summary>/Applications 是共用的：別的帳號換到一半留下的刪不掉時，以前每一次換版都失敗。鎖定的檔（uchg）連 root 也刪不掉</summary>
    [Fact]
    public void 別人留下的刪不掉_照樣換版()
    {
        Assert.SkipUnless(layout.Current.StartsWith("/private/tmp/", StringComparison.Ordinal), layout.Current);
        CurrentVersion.Create(layout, Version("0.2.1-aaaaaaa"));
        var left = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(layout.Current)!, $".{Path.GetFileNameWithoutExtension(layout.Current)}.new-99998.app")).FullName;
        var locked = Path.Combine(left, "locked");
        File.WriteAllText(locked, "x");
        MacTool.Run("/usr/bin/chflags", "uchg", locked);
        try
        {
            CurrentVersion.Retarget(layout, Version("0.2.2-bbbbbbb"));
            Assert.Equal("0.2.2-bbbbbbb", CurrentVersion.ReleaseOf(layout.Current));
            Assert.True(File.Exists(locked));
        }
        finally
        {
            MacTool.Run("/usr/bin/chflags", "nouchg", locked);
        }
    }

    [Fact]
    public void 手動裝回以前的版本_記成目前的版本_副本沒有隔離標記()
    {
        Assert.SkipUnless(layout.Current.StartsWith("/private/tmp/", StringComparison.Ordinal), layout.Current);
        const string one = "0.2.1-aaaaaaa", two = "0.2.2-bbbbbbb";
        Assert.True(ReleaseIdentity.TryParseRelease(one, out var first));
        Assert.True(ReleaseIdentity.TryParseRelease(two, out var second));
        CurrentVersion.Create(layout, Version(one));
        Directory.Delete(layout.VersionDirectory(one), recursive: true);   // 使用者拖進來的：還沒有副本
        Assert.True(MarkOfTheWeb.Mark(Path.Combine(layout.Current, "Contents/MacOS/Myriagent")));
        CurrentVersion.AdoptCurrent(layout, first!);
        Assert.Equal(one, UpdaterStateStore.Load(layout).Current);
        Assert.DoesNotContain(MarkOfTheWeb.AttributeName, MacTool.Run("/usr/bin/xattr", "-r", layout.VersionDirectory(one)));

        CurrentVersion.Retarget(layout, Version(two));
        CurrentVersion.AdoptCurrent(layout, second!);
        Assert.Equal((two, one), (UpdaterStateStore.Load(layout).Current, UpdaterStateStore.Load(layout).Previous));
        CurrentVersion.Retarget(layout, layout.VersionDirectory(one));
        CurrentVersion.AdoptCurrent(layout, first!);
        Assert.Equal((one, two), (UpdaterStateStore.Load(layout).Current, UpdaterStateStore.Load(layout).Previous));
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
