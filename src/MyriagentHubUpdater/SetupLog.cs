using System.Text;

namespace MyriagentHubUpdater;

/// <summary>
/// 記錄檔（InstallRoot/logs/updater-yyyyMMdd.log，留 30 天）與標準輸出。安裝畫面讀標準輸出：
/// 「@step 百分比 文字」是進度，「@login 帳號 密碼」是第一次登入用的、「@url 網址」是 Hub 的網址（這兩個只在標準輸出），「@done ok|fail 文字」是最後的結果，其他行是細節。
/// Mac 的安裝程式拿不到以管理者身分執行的程式的輸出，改讀 progress 檔（同樣的內容，每次安裝重寫）
/// </summary>
internal sealed class SetupLog : ISetupLog, IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly object gate = new();
    private readonly TextWriter console;
    private StreamWriter? file;
    private StreamWriter? progress;

    public SetupLog(TextWriter console) => this.console = console;

    /// <summary>開始寫檔（資料夾建好之後才能叫）；寫不了就只有標準輸出</summary>
    public void Attach(string logsDir, DateTimeOffset now, bool writeProgress)
    {
        try
        {
            Directory.CreateDirectory(logsDir);
            foreach (var old in Directory.EnumerateFiles(logsDir, "updater-*.log").Where(f => File.GetLastWriteTimeUtc(f) < now.UtcDateTime.AddDays(-30)).ToList())
                File.Delete(old);
            file = new StreamWriter(new FileStream(Path.Combine(logsDir, $"updater-{now:yyyyMMdd}.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite), Utf8) { AutoFlush = true };
            if (writeProgress)
                progress = new StreamWriter(new FileStream(Path.Combine(logsDir, "setup-progress.txt"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite), Utf8) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Write("寫不了記錄檔：" + ex.Message);
        }
    }

    public void Step(int percent, string text) => Write($"@step {Math.Clamp(percent, 0, 100)} {OneLine(text)}");

    public void Info(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (line.Trim() is { Length: > 0 } trimmed)
                Write(trimmed.TrimStart('@'));
        }
    }

    public void Done(bool ok, string text) => Write($"@done {(ok ? "ok" : "fail")} {OneLine(text)}");

    public const string LoginKey = "login";

    public const string UrlKey = "url";

    public void Tell(string key, string value)
    {
        lock (gate)
            console.WriteLine($"@{key} {OneLine(value)}");
    }

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();

    private void Write(string line)
    {
        lock (gate)
        {
            console.WriteLine(line);
            progress?.WriteLine(line);
            file?.WriteLine($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {line}");
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            file?.Dispose();
            progress?.Dispose();
            file = progress = null;
        }
    }
}
