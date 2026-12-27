using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MyriagentHubUpdater;

internal sealed record CommandResult(int ExitCode, string Output)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>執行系統的指令並等它結束（測試換成假的）</summary>
internal interface ICommandRunner
{
    /// <param name="user">以這個帳號執行（只有 Mac、root 時）；null 是自己</param>
    /// <param name="onLine">每一行輸出（標準輸出與錯誤）</param>
    CommandResult Run(string file, IReadOnlyList<string> args, TimeSpan timeout, string? user = null, IReadOnlyDictionary<string, string>? environment = null, Action<string>? onLine = null);
}

internal sealed class CommandRunner : ICommandRunner
{
    private const int MaxOutputChars = 200_000;

    /// <summary>系統指令的輸出編碼：Windows 的 PowerShell 5.1 照主控台的字碼頁（繁體中文是 950），Mac 是 UTF-8</summary>
    private static readonly Encoding NativeEncoding = OperatingSystem.IsWindows() ? OemEncoding() : new UTF8Encoding(false);

    private static Encoding OemEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding((int)GetOEMCP());
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    public CommandResult Run(string file, IReadOnlyList<string> args, TimeSpan timeout, string? user = null, IReadOnlyDictionary<string, string>? environment = null, Action<string>? onLine = null)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = NativeEncoding,
            StandardErrorEncoding = NativeEncoding,
            // 目前的資料夾可能是別人讀不到的（換帳號執行時）
            WorkingDirectory = OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/",
        };
        if (user is not null)
            info.UserName = user;
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        // 從 PowerShell 7 執行時會繼承它的模組位置，Windows PowerShell 5.1 照著載入 7 的模組就全部失敗；拿掉，讓它用自己的預設值
        if (OperatingSystem.IsWindows())
            info.Environment.Remove("PSModulePath");
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
            info.Environment[key] = value;

        var output = new StringBuilder();
        void Collect(string? line)
        {
            if (line is null)
                return;
            lock (output)
            {
                if (output.Length < MaxOutputChars)
                    output.AppendLine(line);
            }
            onLine?.Invoke(line);
        }
        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => Collect(e.Data);
        process.ErrorDataReceived += (_, e) => Collect(e.Data);
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new CommandResult(-1, $"無法執行 {file}：{ex.Message}");
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(timeout))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 剛好結束了
            }
            lock (output)
                return new CommandResult(-2, output + $"（超過 {timeout.TotalSeconds:0} 秒沒有結束，已停止）");
        }
        process.WaitForExit();   // 等輸出都讀完
        lock (output)
            return new CommandResult(process.ExitCode, output.ToString());
    }
}
