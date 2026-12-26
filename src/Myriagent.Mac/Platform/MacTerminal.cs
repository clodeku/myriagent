using System.Diagnostics;
using System.Text;
using Myriagent.Core;
using Myriagent.UI;

namespace Myriagent.Platform;

/// <summary>
/// 開一個看得到的「終端機」視窗跑指令（官方安裝程式、登入）。Windows 的主控台視窗就是那個程序；Mac 的終端機是另一個 app，指令在它裡面跑，
/// 所以寫成一次性的 .command 腳本交給它開，另開一個等待用的小程序：腳本結束（或視窗被關掉）時以同樣的結束碼結束，呼叫端照樣等得到
/// </summary>
internal static class MacTerminal
{
    /// <summary>等腳本開始的上限：終端機沒開起來時不會一直等</summary>
    private const int StartTimeoutSeconds = 60;

    private static string Folder => Path.Combine(AppPaths.CacheDirectory, "terminal");

    /// <summary>執行一個程式（登入）</summary>
    public static Process Start(string title, string fileName, IEnumerable<string> args, IDictionary<string, string?> environment, string? workingDirectory)
        => StartScript(title, string.Join(' ', args.Prepend(fileName).Select(Quote)), environment, workingDirectory);

    /// <summary>執行一段 bash（官方安裝指令）</summary>
    public static Process StartScript(string title, string script, IDictionary<string, string?> environment, string? workingDirectory)
    {
        Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var name = Path.Combine(Folder, Guid.NewGuid().ToString("N"));
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
        };
        using (var writer = new StreamWriter(name + ".command", new UTF8Encoding(false), options))
            writer.Write(BuildCommandFile(name, title, script, environment, workingDirectory));
        if (MacNative.ms_open_terminal(name + ".command") == 0)
        {
            File.Delete(name + ".command");
            throw new InvalidOperationException("找不到「終端機」app");
        }

        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(WaiterScript);
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add(name);
        var process = Process.Start(psi) ?? throw new InvalidOperationException($"無法等待{title}視窗");
        process.EnableRaisingEvents = true;
        return process;
    }

    /// <summary>
    /// 腳本的內容。一開始就刪掉自己（環境變數寫在裡面；bash 已經開著檔，刪了照樣讀得到）；
    /// 以 env -i 給完全一樣的環境：終端機的登入 shell 會讀使用者的設定檔，裡面的 API 金鑰、別的帳戶資料夾不能混進來
    /// </summary>
    internal static string BuildCommandFile(string name, string title, string script, IDictionary<string, string?> environment, string? workingDirectory)
    {
        var sb = new StringBuilder();
        sb.Append("#!/bin/bash\n");
        sb.Append("rm -f -- \"$0\"\n");
        sb.Append($"base={Quote(name)}\n");
        sb.Append("printf '%s' \"$$\" > \"$base.started\"\n");
        sb.Append("finish() { code=$?; trap - EXIT; printf '%s' \"$code\" > \"$base.tmp\" && mv \"$base.tmp\" \"$base.done\"; exit \"$code\"; }\n");
        sb.Append("trap finish EXIT\n");
        sb.Append("trap 'exit 129' HUP\n");
        sb.Append("trap 'exit 130' INT TERM\n");
        sb.Append($"printf '\\033]0;%s\\007' {Quote(title)}\n");
        sb.Append("clear\n");
        if (!string.IsNullOrWhiteSpace(workingDirectory))
            sb.Append($"cd {Quote(workingDirectory)} || exit 1\n");
        else
            sb.Append("cd \"$HOME\"\n");
        sb.Append("/usr/bin/env -i TERM=\"${TERM:-xterm-256color}\"");
        foreach (var (key, value) in environment.Where(e => e.Value != null && !e.Key.Equals("TERM", StringComparison.Ordinal)).OrderBy(e => e.Key, StringComparer.Ordinal))
            sb.Append(' ').Append(Quote($"{key}={value}"));
        sb.Append(" /bin/bash -c ").Append(Quote(script)).Append('\n');
        sb.Append("code=$?\n");
        sb.Append("printf '\\n%s\\n' '完成了，可以關掉這個視窗'\n");
        sb.Append("exit $code\n");
        return sb.ToString();
    }

    private static readonly string WaiterScript =
        $"n=0; while [ ! -f \"$1.started\" ]; do n=$((n+1)); [ $n -gt {StartTimeoutSeconds * 2} ] && exit 124; sleep 0.5; done; "
        + "pid=$(cat \"$1.started\"); while [ ! -f \"$1.done\" ]; do kill -0 \"$pid\" 2>/dev/null || { sleep 1; break; }; sleep 0.5; done; "
        + "code=$(cat \"$1.done\" 2>/dev/null || echo 129); rm -f \"$1.started\" \"$1.done\" \"$1.tmp\"; exit \"$code\"";

    /// <summary>單引號包起來：shell 不解讀裡面任何字元</summary>
    internal static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
