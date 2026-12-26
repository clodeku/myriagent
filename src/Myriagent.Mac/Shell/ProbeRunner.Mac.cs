using System.Diagnostics;
using Myriagent.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.UI;

/// <summary>
/// 實機探針（環境變數 MYRIAGENT_AGENT_PROBE=資料夾 才啟用；搭配 --data 暫存資料夾使用，不碰正常資料）。Windows 版可以用瀏覽器的除錯埠操作網頁，
/// WKWebView 沒有，所以這裡以檔案收指令（tools/mac/drive.mjs 會寫）：
///   in\{名稱}.js    在主視窗的網頁裡執行（函式本體，可以 return 與 await）→ out\{名稱}.json：{"value":…} 或 {"error":…}
///   in\{名稱}.shot  主視窗的網頁畫面 → out\{名稱}.png，好了才寫 out\{名稱}.json
///   in\{名稱}.quit  照一般的流程結束 app
/// 名稱以「w數字-」開頭時是第幾個視窗（1 起）。準備好了寫 ready.json。app 不在 Dock 顯示、不提示權限
/// </summary>
internal sealed class ProbeRunner(AppController app, string folder, Stopwatch clock)
{
    private readonly string input = Path.Combine(folder, "in");
    private readonly string output = Path.Combine(folder, "out");

    public static void AttachIfRequested(AppController app, MainForm form, Stopwatch clock)
    {
        var folder = Environment.GetEnvironmentVariable(ProbeRules.ProbeVariable);
        if (string.IsNullOrWhiteSpace(folder))
            return;
        // 探針絕不自動更新使用者的 CLI
        app.Settings.AutoUpdateCli = false;
        var runner = new ProbeRunner(app, folder, clock);
        Directory.CreateDirectory(runner.input);
        Directory.CreateDirectory(runner.output);
        var started = false;
        form.ViewLoaded += () =>
        {
            if (started)
                return;
            started = true;
            _ = runner.RunAsync();
        };
    }

    private async Task RunAsync()
    {
        Write(Path.Combine(folder, "ready.json"), new JObject { ["pid"] = Environment.ProcessId, ["loadedMs"] = clock.ElapsedMilliseconds, ["version"] = Update.AppVersionInfo.Display });
        while (!app.Exiting)
        {
            foreach (var file in Directory.EnumerateFiles(input).Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList())
                await RunOneAsync(file);
            await Task.Delay(100);
        }
    }

    private async Task RunOneAsync(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var result = Path.Combine(output, name + ".json");
        try
        {
            var text = await File.ReadAllTextAsync(file);
            File.Delete(file);
            var forms = MacShell.All;
            var dash = name.IndexOf('-');
            var index = name.StartsWith('w') && dash > 1 && int.TryParse(name[1..dash], out var n) ? n - 1 : 0;
            if (index < 0 || index >= forms.Count)
            {
                Write(result, new JObject { ["error"] = $"沒有第 {index + 1} 個視窗（共 {forms.Count} 個）" });
                return;
            }
            var window = forms[index].Id;
            switch (Path.GetExtension(file))
            {
                case ".js":
                    Write(result, JObject.Parse(await MacShell.EvalAsync(window, text)));
                    break;
                case ".shot":
                    var problem = await MacShell.SnapshotAsync(window, Path.Combine(output, name + ".png"));
                    Write(result, problem.Length == 0 ? new JObject { ["value"] = name + ".png" } : new JObject { ["error"] = problem });
                    break;
                case ".quit":
                    Write(result, new JObject { ["value"] = "bye" });
                    await app.ExitAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"探針的指令失敗（{name}）", ex);
            Write(result, new JObject { ["error"] = ex.Message });
        }
    }

    private static void Write(string path, JObject value)
    {
        File.WriteAllText(path + ".tmp", value.ToString(Formatting.None));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
