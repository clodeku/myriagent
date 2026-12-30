using Myriagent.Core;
using Newtonsoft.Json.Linq;

namespace Myriagent.UI;

/// <summary>臨時對話的獨立視窗：開在哪裡、釘不釘在最上層、要不要帶到前面（換版後開回來的不搶焦點）</summary>
internal sealed record QuickWindowOptions(Rectangle Bounds, bool TopMost, bool Activate);

/// <summary>只顯示一個對話的彈出視窗；臨時對話的獨立視窗（quick 不是 null）也是這一種（Windows 的對應是 UI/PopoutForm.cs）</summary>
internal sealed class PopoutForm : Form
{
    private readonly AppController app;
    private readonly QuickWindowOptions? quick;
    private bool initialized;

    public PopoutForm(AppController app, string? conversationId, QuickWindowOptions? quick = null)
    {
        this.app = app;
        this.quick = quick;
        ConversationId = conversationId;
        Size minimum;
        Rectangle bounds;
        if (quick != null)
        {
            minimum = ShellRules.FitMinimumSize(ShellRules.QuickWindowMinimum, Screen.AllScreens.Select(s => s.WorkingArea).ToList());
            bounds = quick.Bounds;
        }
        else
        {
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            minimum = ShellRules.FitMinimumSize(new Size(480, 420), [area]);
            var size = ShellRules.FitWithin(new Size(820, 900), area, 0.9, 0.9);
            bounds = new Rectangle(area.Left + (area.Width - size.Width) / 2, area.Top + (area.Height - size.Height) / 2, size.Width, size.Height);
        }
        CreateNative(new JObject
        {
            ["title"] = ShellRules.AppTitle, ["dark"] = app.IsDark, ["popout"] = true, ["minW"] = minimum.Width, ["minH"] = minimum.Height,
            ["w"] = bounds.Width, ["h"] = bounds.Height, ["x"] = bounds.X, ["y"] = bounds.Y,
        });
        if (quick is { TopMost: true })
            TopMost = true;
        View = new PopoutWebView(this, app.Hub, app.Thumbnails, conversationId, isQuick: quick != null);
    }

    /// <summary>只顯示的那個對話；臨時對話的獨立視窗是 null</summary>
    public string? ConversationId { get; }

    /// <summary>臨時對話的獨立視窗</summary>
    public bool IsQuick => quick != null;

    public PopoutWebView View { get; }

    /// <summary>位置由呼叫端以 Bounds 指定（和 WinForms 的同名屬性；這裡建立時就有位置）</summary>
    public FormStartPosition StartPosition { get; set; }

    public override void Show()
    {
        ShowCore(activate: quick is not { Activate: false });
        if (initialized)
            return;
        initialized = true;
        View.Initialize(ConversationId == null ? "?mode=popout&quick=1" : $"?mode=popout&conversation={Uri.EscapeDataString(ConversationId)}", app.IsDark);
    }

    public void ApplyTheme(bool dark)
    {
        MacNative.ms_window_theme(Id, dark ? 1 : 0);
        View.SetBackground(dark);
    }

    public WindowPlacementInfo CapturePlacement()
    {
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        return new WindowPlacementInfo { X = bounds.X, Y = bounds.Y, Width = bounds.Width, Height = bounds.Height };
    }

    protected override void OnWebEvent(int kind, string? text) => View.OnWebEvent(kind, text);

    protected override void OnCloseRequested(CloseReason reason)
    {
        if (IsQuick)
        {
            app.RememberQuickWindow(this);
            // 設定關掉「縮到背景」、又沒有其他看得到的視窗：和另外開的視窗一樣當成結束 app
            if (ShellRules.ExtraWindowClosingAction(reason, app.Exiting, app.Settings.CloseToTray, app.OtherWindowsVisible(this)) == ExtraClosingAction.Exit)
            {
                _ = app.ExitAsync();
                return;
            }
        }
        CloseNative();
    }

    protected override void OnClosed()
    {
        View.Detach();
        app.OnPopoutClosed(this);
    }
}
