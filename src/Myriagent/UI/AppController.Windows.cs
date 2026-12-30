using System.Diagnostics;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Sync;
using Myriagent.Update;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;

namespace Myriagent.UI;

/// <summary>
/// AppController 的 Windows 部分：系統匣、對話框、剪貼簿、檔案總管、系統事件、遠端桌面的擷取來源。Mac 的對應在
/// src/Myriagent.Mac/Shell/AppController.Mac.cs——**這裡新增給共用部分呼叫的方法時，Mac 那一份也要有**（方案建置時兩個平台一起編，少了會編譯失敗）
/// </summary>
internal sealed partial class AppController : ApplicationContext
{
    /// <summary>myriagent-remote、myriagent-schedule 在哪個資料夾（放進對話 CLI 的 PATH）：和 app 同一個</summary>
    private static string ToolDirectory => AppContext.BaseDirectory;

    private NotifyIcon tray = null!;

    /// <summary>主視窗工作列按鈕的進度與疊加數字（執行中綠色流動、等你回應琥珀色；TaskbarRules）</summary>
    private readonly TaskbarProgress taskbar = new();
    private readonly TrayIconBadge trayBadge = new();

    /// <summary>建立任何控制項之前就裝好 WinForms 同步內容</summary>
    private static void InstallUiContext()
    {
        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
    }

    /// <summary>訊息迴圈的主視窗（Application.Run 顯示它、它關掉就離開迴圈）</summary>
    private void SetMainForm(MainForm form) => MainForm = form;

    private static Myriagent.Schedules.IScheduleReader CreateScheduleReader(IReadOnlyList<string> workRoots) => new Myriagent.Schedules.TaskSchedulerReader(workRoots);

    private static Myriagent.SystemStatus.IDeviceControls CreateDeviceControls() => new Myriagent.SystemStatus.WindowsDeviceControls();

    private void AttachRemoteDesk()
    {
        // 遠端桌面（docs/sync-protocol.md 14.16）：被看時以 GDI 擷取、SendInput 注入，主螢幕上方顯示提示列（不出現在傳出去的畫面）
        // 鎖定畫面、UAC 的確認畫面一般權限擷取不到：裝了鎖定畫面支援的服務時改向它的幫手要畫面（SecureDeskScreen；沒裝就和以前一樣只說明原因）
        Hub.AttachRemoteDesk(Sync,
            () => new Myriagent.RemoteDesk.SecureDeskScreen(new Myriagent.RemoteDesk.DxgiDeskScreen(),
                new Myriagent.RemoteDesk.SecureDeskCapture(Myriagent.RemoteDesk.DeskServiceManager.IsInstalled,
                    Myriagent.Remote.DeskServiceRules.PipeNameOf(Myriagent.Remote.DeskServiceRules.ServiceName))),
            (text, disconnect) => RemoteDeskBanner.ShowFor(text, disconnect));
        Sync.AttachDesk(Hub.DeskEndpoint);
        // 遠端桌面的鎖定畫面支援（docs/web-protocol.md 的 deskService）：系統服務的安裝與狀態。設定頁的那一區每台都看得到
        // （之前只給設了 MYRIAGENT_DESK_SERVICE=1 的），要不要裝由使用者在那台按、同意 UAC。
        // 裝好的服務之後由它自己驗簽章更新：app 啟動 90 秒後看一次
        var deskTrustSource = Sync;
        Hub.AttachDeskService(new Myriagent.RemoteDesk.DeskServiceManager(AppContext.BaseDirectory, () => deskTrustSource.DeskTrust),
            autoUpdateAfter: TimeSpan.FromSeconds(90),
            preview: true);
    }

    private void CreateTray()
    {
        tray = new NotifyIcon
        {
            Icon = trayBadge.Base,
            Text = "Clode Myriagent",
            Visible = true,
            ContextMenuStrip = BuildTrayMenu(),
        };
        tray.DoubleClick += (_, _) => ShowMain();
        // 點通知：對話的通知回到那個對話；沒有對話的（CLI 換版彙總、背景執行的提示）只開主視窗
        tray.BalloonTipClicked += (_, _) => ShowConversation(lastNotifiedConversation);
    }

    private void HideTray() => tray.Visible = false;

    private void AttachSystemEvents()
    {
        // 網路恢復、從睡眠喚醒：請同步引擎立刻重試（離線退避中才有作用；事件在背景執行緒觸發，協調者自己轉回 UI 執行緒）
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        // Windows 切換深淺色時，主題「跟隨系統」的標題列與底色跟著換（網頁自己以 prefers-color-scheme 切換）
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        // 沒有人看得到畫面時（鎖定、螢幕關閉）網頁不畫（ScreenPresenceRules）。探針模式不接：探針要截圖，跑探針時電腦常是鎖著的
        // （MYRIAGENT_AGENT_PROBE_PRESENCE=1 時照接：在真的 WebView2 裡驗證鎖定時停畫、頁面照樣載入）
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MYRIAGENT_AGENT_PROBE"))
            || Environment.GetEnvironmentVariable("MYRIAGENT_AGENT_PROBE_PRESENCE") == "1")
        {
            screenPresence = new ScreenPresence(mainForm, () => Hub.RemoteDeskActive);
            screenPresence.Changed += AgentWebView.SetScreenUnseen;
            Hub.RemoteDeskActiveChanged = screenPresence.Refresh;
            if (lastDisplayState is { } display)
                screenPresence.OnDisplayState(display);
            AgentWebView.SetScreenUnseen(screenPresence.Unseen);
        }
    }

    private void DetachPowerEvents() => SystemEvents.PowerModeChanged -= OnPowerModeChanged;

    private void DisposePlatform()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        DisposeScreenPresence();
        tray.Visible = false;
        tray.Dispose();
        taskbar.Dispose();
        trayBadge.Dispose();
    }

    /// <summary>系統匣選單：每次打開時重建，列出每個帳戶目前的用量（不必開視窗就能快速監看）</summary>
    private ContextMenuStrip BuildTrayMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            menu.Items.Add("開啟 Clode Myriagent", null, (_, _) => ShowMain());
            menu.Items.Add("開新視窗", null, (_, _) => OpenNewWindow());
            menu.Items.Add("新的臨時對話視窗", null, (_, _) => OpenQuickWindow());
            menu.Items.Add("帳戶儀表板", null, (_, _) => ShowDashboard());
            menu.Items.Add(new ToolStripSeparator());
            foreach (var account in Accounts.Accounts)
            {
                var usage = Accounts.GetUsage(account.Id);
                var windows = usage?.Windows.Take(3).Select(w => $"{w.Label} {w.Percent:0}%").ToList() ?? new List<string>();
                var state = Accounts.GetState(account.Id);
                var text = windows.Count > 0
                    ? $"{account.Label}：{string.Join("・", windows)}{(usage!.Stale ? "（可能過時）" : string.Empty)}"
                    : $"{account.Label}：{state.StatusText}";
                // 點了開啟帳戶儀表板。不能設成停用：停用的項目一律畫成灰字，用量警示的紅字會被蓋掉
                var item = new ToolStripMenuItem(text, null, (_, _) => ShowDashboard());
                if (usage?.Windows.Any(w => w.Percent >= 80 || w.Locked) == true)
                    item.ForeColor = Color.FromArgb(0xD9, 0x4B, 0x3F);
                menu.Items.Add(item);
            }
            int running = Hub.RunningCount;
            if (running > 0)
                menu.Items.Add(new ToolStripMenuItem($"執行中的對話：{running}") { Enabled = false });
            int background = Hub.BackgroundWaitingCount;
            if (background > 0)
                menu.Items.Add(new ToolStripMenuItem($"等背景工作回報的對話：{background}") { Enabled = false });
            // 同步：狀態、暫停／繼續同步、暫停／恢復遠端操作（未配對時沒有）
            var syncItems = TraySyncRules.Items(Sync.Status, Sync.IsPaired, Settings.Sync.Paused, Settings.Sync.RemotePaused, Sync.Backfill, Sync.BackfillPaused);
            if (syncItems.Count > 0)
            {
                menu.Items.Add(new ToolStripSeparator());
                foreach (var syncItem in syncItems)
                {
                    var action = syncItem.Action;
                    EventHandler? onClick = syncItem.Enabled ? (_, _) => OnTraySyncAction(action) : null;
                    menu.Items.Add(new ToolStripMenuItem(syncItem.Text, null, onClick) { Enabled = syncItem.Enabled });
                }
            }
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("結束", null, (_, _) => _ = ExitAsync());
        };
        menu.Items.Add("開啟 Clode Myriagent");   // 讓選單第一次也會觸發 Opening（空選單不會打開）
        return menu;
    }

    private ScreenPresence? screenPresence;

    private int? lastDisplayState;

    private void DisposeScreenPresence()
    {
        Hub.RemoteDeskActiveChanged = null;
        screenPresence?.Dispose();
        screenPresence = null;
    }

    /// <summary>主視窗收到螢幕開關的通知（MainForm.WndProc；ScreenPresence 還沒建立時先記著）</summary>
    internal void OnDisplayState(int state)
    {
        lastDisplayState = state;
        screenPresence?.OnDisplayState(state);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            Sync.OnSystemResumed();
    }

    public void ShowTrayHintOnce()
    {
        if (trayHintShown)
            return;
        trayHintShown = true;
        var running = Hub.RunningCount;
        // 這則提示蓋掉了前一則通知：點它只開主視窗，之後的 CLI 彙總也不再和前一則合併
        lastTrayNotice = null;
        lastNotifiedConversation = null;
        tray.ShowBalloonTip(4000, "Clode Myriagent 仍在背景執行",
            running > 0 ? $"還有 {running} 個對話在執行；雙擊系統匣圖示可回到視窗" : "雙擊系統匣圖示可回到視窗；在選單按「結束」才會完全關閉", ToolTipIcon.None);
    }

    public IReadOnlyList<string> PickFiles(IAgentView view)
    {
        using var dialog = new OpenFileDialog
        {
            Title = "選擇要附加的檔案",
            Multiselect = true,
            Filter = "所有檔案 (*.*)|*.*|圖片|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp;*.tif;*.tiff|影片|*.mp4;*.mov;*.m4v;*.avi;*.mkv;*.webm;*.wmv|"
                     + "文件|*.pdf;*.doc;*.docx;*.xls;*.xlsx;*.csv;*.ppt;*.pptx;*.txt;*.md;*.json;*.xml",
        };
        return dialog.ShowDialog(OwnerOf(view)) == DialogResult.OK ? dialog.FileNames : Array.Empty<string>();
    }

    public string? PickFolder(IAgentView view, string? initialDirectory)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "選擇代理的工作資料夾（代理會在這個資料夾讀寫檔案）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        // 起始資料夾存不存在在背景確認、最多等 2 秒（網路磁碟離線時 Directory.Exists 會卡到 SMB 逾時）；確認不了就不指定
        if (!string.IsNullOrWhiteSpace(initialDirectory) && PathProbe.Check(() => Directory.Exists(initialDirectory), PathProbe.ShortTimeout) == true)
            dialog.InitialDirectory = initialDirectory;
        return dialog.ShowDialog(OwnerOf(view)) == DialogResult.OK ? dialog.SelectedPath : null;
    }

    public string? PickSaveFile(IAgentView view, string fileName)
    {
        var extension = Path.GetExtension(fileName);
        using var dialog = new SaveFileDialog
        {
            Title = "另存新檔",
            FileName = fileName,
            // 預設存到「下載」；這台沒有時由對話框自己決定
            InitialDirectory = KnownDownloadsFolder() ?? string.Empty,
            Filter = string.IsNullOrEmpty(extension) ? "所有檔案 (*.*)|*.*" : $"{extension.TrimStart('.').ToUpperInvariant()} 檔案 (*{extension})|*{extension}|所有檔案 (*.*)|*.*",
            AddExtension = !string.IsNullOrEmpty(extension),
            DefaultExt = extension.TrimStart('.'),
            OverwritePrompt = true,
        };
        return dialog.ShowDialog(OwnerOf(view)) == DialogResult.OK ? dialog.FileName : null;
    }

    public void OpenWithShell(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(mainForm, $"無法開啟：{ex.Message}", "Clode Myriagent", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public void RevealInExplorer(string path) => _ = RevealInExplorerAsync(path);

    /// <summary>
    /// 檔案就選取、資料夾就開啟。是不是檔案在背景確認（網路磁碟離線時 File.Exists 會卡到 SMB 逾時，不能卡住 UI 執行緒）；
    /// 確認不了就用 /select（只選取，不會開啟或執行檔案）
    /// </summary>
    private async Task RevealInExplorerAsync(string path)
    {
        var isFile = await PathProbe.CheckAsync(() => File.Exists(path), PathProbe.ShortTimeout);
        try
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            psi.Arguments = isFile != false ? $"/select,\"{path}\"" : $"\"{path}\"";
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(mainForm, $"無法開啟檔案總管：{ex.Message}", "Clode Myriagent", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or ThreadStateException)
        {
            Log.Warn($"複製失敗：{ex.Message}");
        }
    }

    public bool CopyFile(string path)
    {
        try
        {
            var data = new DataObject();
            data.SetFileDropList([path]);
            // 貼上時是複製、不是搬移（DROPEFFECT_COPY）
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(1)));
            Clipboard.SetDataObject(data, copy: true);
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or ThreadStateException)
        {
            Log.Warn($"複製檔案失敗：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 系統通知。對話的通知點了回到那個對話；〔熱更新〕中樞在一波 CLI 換版都處理完後送的彙總（conversationId 為 null，
    /// 不逐一通知各對話）點了開主視窗，同時到的幾則（Claude Code 與 Codex 一起更新）合併成一則（AppControllerRules.NextTrayNotice）
    /// </summary>
    public void Notify(string title, string message, string? conversationId)
    {
        var notice = AppControllerRules.NextTrayNotice(lastTrayNotice, title, message, conversationId, DateTime.UtcNow);
        lastTrayNotice = notice;
        lastNotifiedConversation = notice.ConversationId;
        // 氣球提示的內容不能是空字串（ShowBalloonTip 會丟例外）
        tray.ShowBalloonTip((int)AppControllerRules.BalloonDuration.TotalMilliseconds, notice.Title,
            notice.Message.Length == 0 ? " " : notice.Message, ToolTipIcon.None);
    }

    /// <summary>Windows 切換深淺色（WM_SETTINGCHANGE「ImmersiveColorSet」，類別是 General）：主題跟隨系統時重新套用</summary>
    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && Settings.Theme == "system" && !Exiting && !mainForm.IsDisposed)
            ApplyTheme(Settings.Theme);
    }

    public void UpdateTray(string tooltip, int running, int waiting)
    {
        try
        {
            tray.Text = tooltip;
        }
        catch (ArgumentException)
        {
            tray.Text = "Clode Myriagent";
        }
        // 系統匣圖示右下角的狀態點（縮到系統匣時看不到工作列按鈕）：狀態變了才換圖示
        trayBadge.Apply(tray, TrayBadgeRules.Decide(running, waiting));
        // 建構期間中樞就可能呼叫（主視窗還沒建）：那時只記系統匣的文字
        if (mainForm is { IsDisposed: false })
            taskbar.Apply(mainForm, TaskbarRules.Decide(running, waiting, Settings.VisualEffects));
    }

    /// <summary>主視窗的工作列按鈕重建了（顯示出來、Explorer 重開）：照最後的狀態重設進度與疊加數字</summary>
    public void ReapplyTaskbar()
    {
        if (mainForm is { IsDisposed: false })
            taskbar.Reapply(mainForm);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            DisposeScreenPresence();
            DetachSyncEvents();
            StopSyncStartTimers();
            tray.Dispose();
            http.Dispose();
        }
        base.Dispose(disposing);
    }
}
