[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace Myriagent.Mac.Tests;

/// <summary>
/// 一個暫存資料夾，用完刪掉。路徑是真正的位置（/private/tmp，不是 /tmp 這個連結：守門員不跟進連結）。
/// 執行的腳本把 HOME 指到暫存資料夾：測試碰不到使用者真的資料
/// </summary>
internal sealed class TestFolder : IDisposable
{
    public TestFolder() => Directory.CreateDirectory(Root);

    public string Root { get; } = Path.Combine("/private/tmp", "myriagent-mac-test-" + Guid.NewGuid().ToString("N")[..12]);

    public string Dir(string relative) => Directory.CreateDirectory(Path.Combine(Root, relative)).FullName;

    public string File(string relative, string content = "x")
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);

    public static async Task<bool> UntilAsync(Func<bool> condition, double seconds = 10)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(30))
        {
            if (condition())
                return true;
        }
        return condition();
    }
}
