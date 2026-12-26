using System.Diagnostics;
using System.Text;
using Myriagent.Core;

namespace Myriagent.Platform;

/// <summary>
/// 從 Finder、Dock 或登入項目開的 app 只有系統預設的 PATH（/usr/bin:/bin:/usr/sbin:/sbin），使用者在 .zshrc、.zprofile 加的都沒有：找不到 node、git、
/// 各家 CLI，代理執行指令也會找不到工具。啟動時讀一次登入 shell 的 PATH 補進這個程序的環境（之後開的 CLI 都沿用）。
/// 開登入 shell 要零點幾秒到幾秒（看使用者的設定檔）：上一次讀到的存起來先用，背景再讀一次、不一樣就換上
/// </summary>
internal static class MacEnvironment
{
    internal const string Marker = "__MYRIAGENT_PATH__";

    private static readonly TimeSpan ShellTimeout = TimeSpan.FromSeconds(8);

    private static string CacheFile => Path.Combine(AppPaths.DefaultRoot, "cache", "login-path.txt");

    public static void Prepare()
    {
        // 終端機的程式（git、python、各家 CLI）靠 LANG 決定輸出的編碼；Finder 開的 app 沒有設，中文會變成問號
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LANG")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LC_ALL")))
            Environment.SetEnvironmentVariable("LANG", "en_US.UTF-8");

        var current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var cached = ReadCache();
        // 已經有使用者的 PATH：從終端機開的，或換版時沿用上一版的（一路沿用下去會停在第一次開的那天）——原本的順序不動，之後多出來的資料夾接在後面
        var fromShell = LaunchedFromShell(current);
        Apply(current, cached ?? (fromShell ? null : ReadLoginPath()), fromShell);
        if (fromShell || cached != null)
            new Thread(() =>
            {
                if (ReadLoginPath() is { } fresh && fresh != cached)
                    Apply(current, fresh, fromShell);
            }) { IsBackground = true, Name = "LoginPath" }.Start();
    }

    /// <summary>
    /// 把工作目錄定在資料根目錄：短命的查詢（登入狀態、版本）沿用 app 的工作目錄，而它可能是讀不到的（別的使用者開的）、
    /// 或換版後已經刪掉的舊 app 包裡面——各家 CLI 讀不到工作目錄就直接失敗
    /// </summary>
    public static void SettleWorkingDirectory(string root)
    {
        try
        {
            Environment.CurrentDirectory = Directory.CreateDirectory(root).FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Environment.CurrentDirectory = "/";
        }
    }

    /// <summary>已經是使用者的 PATH（從終端機開的、換版時由舊版帶過來的）：有系統預設以外的資料夾</summary>
    internal static bool LaunchedFromShell(string path)
        => path.Split(':', StringSplitOptions.RemoveEmptyEntries).Any(p => p is not ("/usr/bin" or "/bin" or "/usr/sbin" or "/sbin" or "/usr/local/bin"));

    /// <summary>登入 shell 的排在前面、原本的接在後面，再補上常見的安裝位置（只補存在的）</summary>
    internal static string Merge(string current, string? login, string home, Func<string, bool> exists)
    {
        var known = new[]
        {
            Path.Combine(home, ".local/bin"), "/opt/homebrew/bin", "/opt/homebrew/sbin", "/usr/local/bin", Path.Combine(home, ".npm-global/bin"),
            Path.Combine(home, ".bun/bin"), Path.Combine(home, ".cargo/bin"), Path.Combine(home, "bin"),
        };
        return string.Join(':', (login ?? string.Empty).Split(':').Concat(current.Split(':')).Where(p => p.StartsWith('/'))
            .Concat(known.Where(exists)).Concat(["/usr/bin", "/bin", "/usr/sbin", "/sbin"]).Distinct(StringComparer.Ordinal));
    }

    private static void Apply(string current, string? login, bool currentFirst)
        => Environment.SetEnvironmentVariable("PATH", currentFirst
            ? Merge(current + ":" + login, null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Directory.Exists)
            : Merge(current, login, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Directory.Exists));

    private static string? ReadCache()
    {
        try
        {
            return File.Exists(CacheFile) && File.ReadAllText(CacheFile).Trim() is { Length: > 0 } text ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 讀到第二個記號為止，回中間的內容。不等輸出結束：設定檔在背景開的程式（ssh-agent、同步工具）握著同一條輸出不放，等結尾會等到逾時、把已經印出來的丟掉
    /// </summary>
    internal static string? ReadBetweenMarkers(TextReader reader, TimeSpan timeout, out bool timedOut)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        var clock = Stopwatch.StartNew();
        timedOut = false;
        while (true)
        {
            var read = reader.ReadAsync(buffer, 0, buffer.Length);
            var left = timeout - clock.Elapsed;
            if (left <= TimeSpan.Zero || !read.Wait(left))
            {
                timedOut = true;
                return null;
            }
            if (read.Result == 0)
                return null;
            text.Append(buffer, 0, read.Result);
            var all = text.ToString();
            var from = all.IndexOf(Marker, StringComparison.Ordinal);
            var to = all.LastIndexOf(Marker, StringComparison.Ordinal);
            if (from >= 0 && to > from)
                return all[(from + Marker.Length)..to].Trim();
        }
    }

    /// <summary>開使用者的登入 shell 問 PATH（以記號包住：設定檔可能自己印東西）；超過時間或失敗回 null</summary>
    private static string? ReadLoginPath()
    {
        var shell = Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } s && File.Exists(s) ? s : "/bin/zsh";
        try
        {
            var psi = new ProcessStartInfo(shell) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("-ilc");
            psi.ArgumentList.Add($"/usr/bin/printf '%s%s%s' {Marker} \"$PATH\" {Marker}");
            using var process = Process.Start(psi)!;
            process.StandardInput.Close();
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginErrorReadLine();
            if (ReadBetweenMarkers(process.StandardOutput, ShellTimeout, out var timedOut) is not { } path)
            {
                if (timedOut)
                {
                    process.Kill(entireProcessTree: true);
                    Log.Warn($"{shell} 在 {ShellTimeout.TotalSeconds:0} 秒內沒有回報 PATH（設定檔可能在等輸入），先用常見的安裝位置");
                }
                return null;
            }
            // fish 的 $PATH 以空白隔開
            if (!path.Contains(':') && path.Contains(" /", StringComparison.Ordinal))
                path = path.Replace(" /", ":/", StringComparison.Ordinal);
            if (path.Length == 0)
                return null;
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
            File.WriteAllText(CacheFile, path);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or AggregateException)
        {
            Log.Warn($"讀不到登入 shell 的 PATH：{ex.Message}");
            return null;
        }
    }
}

/// <summary>
/// 給對話裡的代理用的命令列工具（Windows 是 app 資料夾裡的 myriagent-remote.exe、myriagent-schedule.exe）：在 app 包的 Contents/Resources/bin 是兩個小腳本，
/// 轉呼叫這個執行檔，不必各帶一份 .NET
/// </summary>
internal static class MacTools
{
    /// <summary>工具腳本的資料夾：放進對話 CLI 的 PATH 最前面</summary>
    public static string Folder => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty) ?? "/", "..", "Resources", "bin"));

    /// <summary>不是工具的參數回 null（照一般的 app 啟動）</summary>
    public static int? Run(string[] args) => args[0] switch
    {
        "--myriagent-remote" => MyriagentRemote.Program.Main(args[1..]),
        "--myriagent-schedule" => MyriagentSchedule.Program.Main(args[1..]),
        _ => null,
    };
}
