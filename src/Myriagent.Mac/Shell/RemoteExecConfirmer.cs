using Myriagent.Hub;
using Myriagent.RemoteExec;
using Newtonsoft.Json.Linq;

namespace Myriagent.UI;

/// <summary>
/// 高風險的遠端指令先問這台的人（Windows 的對應是 UI/RemoteExecConfirmer.cs 的置頂視窗）。NSAlert 會停住主執行緒，
/// 所以在另一個程序（osascript）開：這段期間 app 照常運作，時間到或取消就結束它、當成拒絕
/// </summary>
internal sealed class RemoteExecConfirmer(IAgentHost host) : IRemoteExecConfirmer
{
    public async Task<RemoteExecConfirmResult> ConfirmAsync(RemoteExecConfirmation confirmation, TimeSpan timeout, CancellationToken cancellationToken)
    {
        host.RequestAttention([]);
        var text = $"{confirmation.IssuerLabel} 的代理要在這台執行：\n\n{Clip(confirmation.Request.Command)}\n\n原因：{confirmation.Risk.Category}（{confirmation.Risk.Match}）";
        // JSON 字串是合法的 AppleScript 以外的東西：改以參數傳進去，不拼進腳本
        const string script = "on run argv\ndisplay dialog (item 1 of argv) with title (item 2 of argv) buttons {\"允許\", \"拒絕\"} default button \"拒絕\" with icon caution giving up after (item 3 of argv as integer)\nreturn (button returned of result) & \"|\" & (gave up of result)\nend run";
        var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "-e", script, text, ShellRules.AppTitle, ((int)timeout.TotalSeconds).ToString() })
            psi.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(psi);
        if (process == null)
            return RemoteExecConfirmResult.Denied;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            var answer = (await output).Trim();
            return answer.EndsWith("|true", StringComparison.Ordinal) ? RemoteExecConfirmResult.TimedOut
                : answer.StartsWith("允許|", StringComparison.Ordinal) ? RemoteExecConfirmResult.Allowed : RemoteExecConfirmResult.Denied;
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            return RemoteExecConfirmResult.Denied;
        }
    }

    private static string Clip(string text) => text.Length > 1200 ? text[..1200] + "…" : text;
}
