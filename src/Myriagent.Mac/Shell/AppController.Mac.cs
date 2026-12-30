using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.RemoteDesk;
using Myriagent.Schedules;
using Myriagent.Sync;
using Myriagent.SystemStatus;
using Myriagent.Update;
using Newtonsoft.Json.Linq;

namespace Myriagent.UI;

/// <summary>
/// AppController 的 Mac 部分：選單列圖示、Dock、對話框、剪貼簿、Finder、系統事件、遠端桌面的擷取來源。
/// Windows 的對應是 UI/AppController.Windows.cs；服務的接線與結束、換版的流程兩邊共用（UI/AppController.cs）
/// </summary>
internal sealed partial class AppController : IDisposable
{
    private static readonly MacSynchronizationContext UiContext = new();

    /// <summary>myriagent-remote、myriagent-schedule 的腳本在哪個資料夾（放進對話 CLI 的 PATH）：app 包的 Contents/Resources/bin</summary>
    private static string ToolDirectory => Myriagent.Platform.MacTools.Folder;

    /// <summary>對話的通知以這個開頭、後面是對話的 id：app 重開之後點以前的通知也認得出是哪個對話</summary>
    private const string ConversationNotice = "c-";

    private int nextNotification;
    private readonly Dictionary<string, Action> menuActions = new(StringComparer.Ordinal);
    private bool trayCreated;

    /// <summary>被要求結束（kill、系統關機）時最多花多久收尾，超過就直接結束</summary>
    private static readonly TimeSpan SignalExitLimit = TimeSpan.FromSeconds(10);

    private readonly List<System.Runtime.InteropServices.PosixSignalRegistration> signals = new();

    private static void InstallUiContext() => SynchronizationContext.SetSynchronizationContext(UiContext);

    private static void SetMainForm(MainForm form)
    {
    }

    private static IScheduleReader CreateScheduleReader(IReadOnlyList<string> workRoots) => new LaunchdReader(workRoots);

    private static IDeviceControls CreateDeviceControls() => new MacDeviceControls();

    private void AttachRemoteDesk()
    {
        Hub.AttachRemoteDesk(Sync, () => new MacDeskScreen(), (text, disconnect) => RemoteDeskBanner.ShowFor(text, disconnect));
        Sync.AttachDesk(Hub.DeskEndpoint);
    }

    // ───────────────────────────── 選單列與 Dock ─────────────────────────────

    private void CreateTray()
    {
        MacShell.AppEvent += OnAppEvent;
        // Cmd+Q、Dock 的「結束」：走 app 自己的結束流程（收尾代理程序），收尾好了才真的離開。登出、重新開機、關機一定要馬上答應——
        // 回「還不行」的話 macOS 整個取消登出；來不及等代理收尾，存檔就結束（同 Windows 的 WM_ENDSESSION），下次啟動照樣接續
        MacShell.QuitRequested = sessionEnding =>
        {
            if (sessionEnding)
            {
                ExitForSystem("系統登出或關機");
                return true;
            }
            if (!Exiting)
                BeginInvoke(() => _ = ExitAsync());
            return false;
        };
        MacNative.ms_tray_set(ShellRules.AppTitle, 0);
        trayCreated = true;
    }

    private void HideTray()
    {
        trayCreated = false;
        MacNative.ms_tray_remove();
    }

    private void OnAppEvent(int kind, string? text, long value)
    {
        switch (kind)
        {
            case MacNative.TrayOpening:
                MacNative.ms_tray_set_menu(BuildTrayMenu().ToString(Newtonsoft.Json.Formatting.None));
                break;
            case MacNative.Menu when text != null:
                OnMenu(text);
                break;
            case MacNative.Reopen:
                ShowMain();
                break;
            case MacNative.NotificationClick when text != null:
                ShowConversation(text.StartsWith(ConversationNotice, StringComparison.Ordinal) ? text[ConversationNotice.Length..] : null);
                break;
            case MacNative.ThemeChanged when Settings.Theme == "system" && !Exiting:
                ApplyTheme(Settings.Theme);
                break;
            case MacNative.Wake:
                Sync.OnSystemResumed();
                break;
            case MacNative.ScreenUnseen:
                AgentWebView.SetScreenUnseen(value != 0);
                break;
            case MacNative.SessionEnd:
                // 系統說要登出、關機（使用者或別的程式還可能取消）：先把視窗位置、設定與執行中的對話存好；確定要結束時會再要求 app 結束
                if (Exiting)
                    break;
                if (mainForm.Visible)
                    Settings.Window = mainForm.CapturePlacement();
                foreach (var window in extraWindows.ToList())
                    RememberWindow(window);
                Settings.Save();
                Hub.SaveRunningConversations();
                break;
        }
    }

    private void OnMenu(string id)
    {
        if (Exiting)
            return;
        switch (id)
        {
            case "settings":
                ShowMain();
                mainForm.View.PostToWeb(new JObject { ["type"] = "showView", ["view"] = "settings" });
                break;
            case "newWindow":
                OpenNewWindow();
                break;
            case "quickWindow":
                OpenQuickWindow();
                break;
            default:
                if (menuActions.TryGetValue(id, out var action))
                    action();
                break;
        }
    }

    /// <summary>選單列的選單：每次打開時重建，列出每個帳戶目前的用量</summary>
    private JArray BuildTrayMenu()
    {
        var items = new JArray();
        menuActions.Clear();
        void Add(string text, Action? action, bool alert = false)
        {
            var id = "m" + menuActions.Count;
            menuActions[id] = action ?? (() => { });
            items.Add(new JObject { ["id"] = id, ["text"] = text, ["enabled"] = action != null, ["alert"] = alert });
        }
        void Separator() => items.Add(new JObject { ["separator"] = true });

        Add($"開啟 {ShellRules.AppTitle}", ShowMain);
        Add("開新視窗", OpenNewWindow);
        Add("新的臨時對話視窗", OpenQuickWindow);
        Add("帳戶儀表板", ShowDashboard);
        Separator();
        foreach (var account in Accounts.Accounts)
        {
            var usage = Accounts.GetUsage(account.Id);
            var windows = usage?.Windows.Take(3).Select(w => $"{w.Label} {w.Percent:0}%").ToList() ?? [];
            var text = windows.Count > 0
                ? $"{account.Label}：{string.Join("・", windows)}{(usage!.Stale ? "（可能過時）" : string.Empty)}"
                : $"{account.Label}：{Accounts.GetState(account.Id).StatusText}";
            Add(text, ShowDashboard, alert: usage?.Windows.Any(w => w.Percent >= 80 || w.Locked) == true);
        }
        if (Hub.RunningCount is > 0 and var running)
            Add($"執行中的對話：{running}", null);
        if (Hub.BackgroundWaitingCount is > 0 and var background)
            Add($"等背景工作回報的對話：{background}", null);
        var syncItems = TraySyncRules.Items(Sync.Status, Sync.IsPaired, Settings.Sync.Paused, Settings.Sync.RemotePaused, Sync.Backfill, Sync.BackfillPaused);
        if (syncItems.Count > 0)
        {
            Separator();
            foreach (var item in syncItems)
                Add(item.Text, item.Enabled ? () => OnTraySyncAction(item.Action) : null);
        }
        Separator();
        Add($"結束 {ShellRules.AppTitle}", () => _ = ExitAsync());
        return items;
    }

    public void ShowTrayHintOnce()
    {
        // Mac 的使用者習慣關掉視窗 app 還在（Dock 上看得到）：只在有對話執行時說一次
        if (trayHintShown)
            return;
        trayHintShown = true;
        if (Hub.RunningCount is > 0 and var running)
            Notify($"{ShellRules.AppTitle} 仍在背景執行", $"還有 {running} 個對話在執行；點 Dock 或選單列的圖示可回到視窗", conversationId: null);
    }

    public void Notify(string title, string message, string? conversationId)
    {
        var notice = AppControllerRules.NextTrayNotice(lastTrayNotice, title, message, conversationId, DateTime.UtcNow);
        lastTrayNotice = notice;
        lastNotifiedConversation = notice.ConversationId;
        // 同一個對話的通知互相取代，不堆一整排
        var id = notice.ConversationId == null ? $"app-{nextNotification++ % 8}" : ConversationNotice + notice.ConversationId;
        MacNative.ms_notify(id, notice.Title, notice.Message.Length == 0 ? " " : notice.Message);
    }

    public void UpdateTray(string tooltip, int running, int waiting)
    {
        if (!trayCreated)
            return;
        MacNative.ms_tray_set(tooltip, waiting > 0 ? 2 : running > 0 ? 1 : 0);
        // Dock 圖示：等你回應的數量（和工作列按鈕的疊加數字同一個意思）
        MacNative.ms_dock_badge(waiting > 0 ? waiting.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty);
    }

    public void ReapplyTaskbar()
    {
    }

    // ───────────────────────────── 系統事件 ─────────────────────────────

    private void AttachSystemEvents()
    {
        // 事件都由原生外殼經 OnAppEvent 送來（CreateTray 掛上）；這裡只讀一次目前的狀態
        AgentWebView.SetScreenUnseen(MacNative.ms_screen_unseen() != 0);
        // kill、「活動監視器」的結束、關機時的最後通知：系統的預設是馬上結束，CLI 會留下來繼續跑（同 Windows 的工作管理員：存檔、收掉 CLI 就結束）
        foreach (var signal in new[] { System.Runtime.InteropServices.PosixSignal.SIGTERM, System.Runtime.InteropServices.PosixSignal.SIGINT, System.Runtime.InteropServices.PosixSignal.SIGHUP })
        {
            signals.Add(System.Runtime.InteropServices.PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                var reason = $"收到 {context.Signal}";
                new Thread(static () =>
                {
                    Thread.Sleep(SignalExitLimit);
                    Myriagent.Platform.MacProcess.Signal(Environment.ProcessId, Myriagent.Platform.MacProcess.SignalKill);
                }) { IsBackground = true, Name = "SignalExit" }.Start();
                BeginInvoke(() =>
                {
                    // 已經在結束（代理正在收尾）就讓它做完，最多等上面那段時間；開著對話框時主迴圈停不下來，所以存好檔直接結束程序
                    if (Exiting)
                        return;
                    ExitForSystem(reason);
                    Environment.Exit(0);
                });
            }));
        }
    }

    /// <summary>系統要這個程序結束：不問、不等代理收尾，存檔並結束 CLI</summary>
    private void ExitForSystem(string reason)
    {
        Log.Info($"{reason}：存檔並結束");
        if (!Exiting)
        {
            if (mainForm.Visible)
                Settings.Window = mainForm.CapturePlacement();
            ExitImmediately();
        }
        Log.Flush();
    }

    private static void DetachPowerEvents()
    {
    }

    private void DisposePlatform()
    {
        MacShell.AppEvent -= OnAppEvent;
        MacShell.QuitRequested = _ => true;
        HideTray();
    }

    /// <summary>離開主迴圈（Program 的 Application.Run 接著返回）</summary>
    private static void ExitThread() => MacNative.ms_stop();

    public void Dispose()
    {
        DetachSyncEvents();
        StopSyncStartTimers();
        http.Dispose();
    }

    // ───────────────────────────── 對話框、剪貼簿、Finder ─────────────────────────────

    public unsafe IReadOnlyList<string> PickFiles(IAgentView view)
        => MacNative.TakeArray(MacNative.ms_file_dialog(new JObject { ["kind"] = "files", ["title"] = "選擇要附加的檔案" }.ToString())).Values<string>().OfType<string>().ToList();

    public unsafe string? PickFolder(IAgentView view, string? initialDirectory)
        => MacNative.TakeArray(MacNative.ms_file_dialog(new JObject
        {
            ["kind"] = "folder",
            ["title"] = "選擇代理的工作資料夾（代理會在這個資料夾讀寫檔案）",
            ["directory"] = !string.IsNullOrWhiteSpace(initialDirectory) && PathProbe.Check(() => Directory.Exists(initialDirectory), PathProbe.ShortTimeout) == true ? initialDirectory : null,
        }.ToString())).Values<string>().FirstOrDefault();

    public unsafe string? PickSaveFile(IAgentView view, string fileName)
        => MacNative.TakeArray(MacNative.ms_file_dialog(new JObject
        {
            ["kind"] = "save", ["title"] = "另存新檔", ["name"] = fileName,
            ["directory"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        }.ToString())).Values<string>().FirstOrDefault();

    public void OpenWithShell(string target)
    {
        if (MacNative.ms_open(target) == 0)
            MessageBox.Show(mainForm, $"無法開啟：{target}", ShellRules.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    public void RevealInExplorer(string path) => MacNative.ms_reveal(path);

    public void CopyText(string text)
    {
        if (MacNative.ms_copy_text(text) == 0)
            Log.Warn("複製失敗：剪貼簿不收");
    }

    public bool CopyFile(string path) => MacNative.ms_copy_file(path) != 0;
}
