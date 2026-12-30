using Myriagent.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Myriagent.UI;

/// <summary>臨時對話的獨立視窗：開在哪裡（實體像素）、釘不釘在最上層、要不要帶到前面（換版後開回來的不搶焦點）</summary>
internal sealed record QuickWindowOptions(Rectangle Bounds, bool TopMost, bool Activate);

/// <summary>
/// 彈出視窗：只顯示一個對話（多螢幕並排用），與主視窗共用同一個 WebView2 環境與中樞。
/// 臨時對話的獨立視窗（quick 不是 null）也是這一種：比較小、可以釘在最上層，視窗裡可以換成別的臨時對話（ConversationId 是 null，中樞看 ViewIds）
/// </summary>
internal sealed class PopoutForm : Form
{
    /// <summary>最小大小與預設大小（邏輯像素，依螢幕縮放換算成實體像素）</summary>
    private static readonly Size LogicalMinimumSize = new(520, 480);

    private static readonly Size LogicalDefaultSize = new(820, 900);

    private readonly AppController app;
    private readonly WebView2 webView;
    private readonly QuickWindowOptions? quick;
    private bool initialized;

    /// <summary>瀏覽器程序結束而關掉的（不是使用者關的）：不當成要結束 app</summary>
    private bool crashed;

    public PopoutForm(AppController app, string? conversationId, QuickWindowOptions? quick = null)
    {
        this.app = app;
        this.quick = quick;
        ConversationId = conversationId;
        Text = ShellRules.AppTitle;
        Icon = AppIcons.Window;
        // 程式建立的表單沒有設計時的縮放基準，大小直接以實體像素生效：依 DPI 換算（150% 縮放時 820×900 → 1230×1350），
        // 放不下就縮到置中所在螢幕（滑鼠所在的螢幕）工作區的九成
        if (quick != null)
        {
            MinimumSize = ShellRules.FitMinimumSize(ShellRules.ScaleForDpi(ShellRules.QuickWindowMinimum, DeviceDpi), Screen.AllScreens.Select(s => s.WorkingArea).ToList());
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.Dpi;
            Bounds = quick.Bounds;
            TopMost = quick.TopMost;
        }
        else
        {
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            MinimumSize = ShellRules.FitMinimumSize(ShellRules.ScaleForDpi(LogicalMinimumSize, DeviceDpi), new[] { area });
            Size = ShellRules.FitWithin(ShellRules.ScaleForDpi(LogicalDefaultSize, DeviceDpi), area, 0.9, 0.9);
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
        }
        BackColor = app.IsDark ? Color.FromArgb(0x18, 0x18, 0x1B) : Color.FromArgb(0xF7, 0xF7, 0xF8);

        webView = new WebView2 { Dock = DockStyle.Fill };
        ((System.ComponentModel.ISupportInitialize)webView).BeginInit();
        Controls.Add(webView);
        ((System.ComponentModel.ISupportInitialize)webView).EndInit();
        View = new PopoutWebView(this, webView, app.Hub, app.Thumbnails, conversationId, isQuick: quick != null);
        // 瀏覽器程序結束：主視窗會自己重建，彈出視窗直接關閉（使用者可再從主視窗彈出；臨時對話留在歷史裡）
        View.BrowserCrashed += () =>
        {
            crashed = true;
            Close();
        };
        // 臨時對話的獨立視窗開好就能打字：視窗顯示時網頁還沒建立，鍵盤焦點停在空的控制項上，載入後再交給網頁一次
        if (quick != null)
            View.Loaded += FocusPage;
    }

    /// <summary>只顯示的那個對話；臨時對話的獨立視窗是 null</summary>
    public string? ConversationId { get; }

    /// <summary>臨時對話的獨立視窗</summary>
    public bool IsQuick => quick != null;

    protected override bool ShowWithoutActivation => quick is { Activate: false };

    private void FocusPage()
    {
        if (IsDisposed || ActiveForm != this)
            return;
        ActiveControl = null;
        webView.Focus();
    }

    public WindowPlacementInfo CapturePlacement()
    {
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        return new WindowPlacementInfo { X = bounds.X, Y = bounds.Y, Width = bounds.Width, Height = bounds.Height };
    }

    public PopoutWebView View { get; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.ApplyTitleBarTheme(Handle, app.IsDark);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (initialized)
            return;
        initialized = true;
        try
        {
            await View.InitializeAsync(ConversationId == null ? "?mode=popout&quick=1" : $"?mode=popout&conversation={Uri.EscapeDataString(ConversationId)}", app.IsDark);
        }
        catch (Exception ex)
        {
            Log.Error("彈出視窗初始化失敗", ex);
            Close();
        }
    }

    public void ApplyTheme(bool dark)
    {
        BackColor = dark ? Color.FromArgb(0x18, 0x18, 0x1B) : Color.FromArgb(0xF7, 0xF7, 0xF8);
        NativeMethods.ApplyTitleBarTheme(Handle, dark);
        View.SetBackground(dark);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // 最小化時網頁停掉動畫（同主視窗，AgentWebView.SetMinimized）；建構式設定大小時 View 還沒建立
        View?.SetMinimized(WindowState == FormWindowState.Minimized);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (IsQuick)
        {
            app.RememberQuickWindow(this);
            // 不縮到系統匣、又沒有其他看得到的視窗：和另外開的視窗一樣當成結束 app（有執行中的對話先確認）
            if (!crashed && ShellRules.ExtraWindowClosingAction(e.CloseReason, app.Exiting, app.Settings.CloseToTray, app.OtherWindowsVisible(this)) == ExtraClosingAction.Exit)
            {
                e.Cancel = true;
                _ = app.ExitAsync();
            }
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        View.Detach();
        app.OnPopoutClosed(this);
        base.OnFormClosed(e);
    }
}
