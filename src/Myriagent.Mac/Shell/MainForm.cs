using Myriagent.Core;
using Myriagent.Hub;
using Newtonsoft.Json.Linq;

namespace Myriagent.UI;

/// <summary>完整的視窗（Windows 的對應是 UI/MainForm.cs）：主視窗之外可以另外開幾個，共用同一個中樞、各有自己的版面</summary>
internal sealed class MainForm : Form
{
    private static readonly Size MinimumLogical = new(960, 620);
    private static readonly Size DefaultLogical = new(1500, 940);

    private readonly AppController app;
    private readonly AppWindowState? extra;
    private bool showInactive;
    private bool initialized;

    /// <summary>啟動時不顯示（換版前主視窗藏著、登入時自動啟動）</summary>
    private bool keepHidden;

    public MainForm(AppController app, AppWindowState? extra = null, bool showInactive = false)
    {
        this.app = app;
        this.extra = extra;
        this.showInactive = showInactive;
        var placement = extra == null ? app.Settings.Window : extra.Placement;
        var areas = Screen.AllScreens.Select(s => s.WorkingArea).ToList();
        var minimum = ShellRules.FitMinimumSize(MinimumLogical, areas);
        var options = new JObject { ["title"] = ShellRules.AppTitle, ["dark"] = app.IsDark, ["minW"] = minimum.Width, ["minH"] = minimum.Height };
        var saved = placement is { } p && p.Width >= MinimumLogical.Width && p.Height >= MinimumLogical.Height
            ? ShellRules.FitToScreens(new Rectangle(p.X, p.Y, Math.Max(p.Width, minimum.Width), Math.Max(p.Height, minimum.Height)), areas) : null;
        if (saved is { } rect)
        {
            (options["x"], options["y"], options["w"], options["h"]) = (rect.X, rect.Y, rect.Width, rect.Height);
            options["maximized"] = placement!.Maximized;
        }
        else
        {
            var size = ShellRules.FitWithin(DefaultLogical, areas[0], 0.92, 0.92);
            (options["w"], options["h"]) = (size.Width, size.Height);
        }
        CreateNative(options);
        View = new MainWebView(this, app.Hub, app.Thumbnails, WindowKey, IsPrimary);
        View.Loaded += () => ViewLoaded?.Invoke();
    }

    public AgentWebView View { get; }

    public bool IsPrimary => extra == null;

    public AppWindowState? Extra => extra;

    public string WindowKey => extra?.Key ?? WindowRules.PrimaryKey;

    public event Action? ViewLoaded;

    public void KeepHiddenOnStart() => keepHidden = true;

    public void StopKeepingHidden() => keepHidden = false;

    public override void Show()
    {
        if (keepHidden)
            return;
        ShowCore(activate: !showInactive);
        showInactive = false;
        StartInitialization();
    }

    /// <summary>載入介面（只做一次；可在視窗顯示前呼叫）</summary>
    public void StartInitialization()
    {
        if (initialized)
            return;
        initialized = true;
        View.Initialize(string.Empty, app.IsDark);
    }

    public void ApplyTheme(bool dark)
    {
        MacNative.ms_window_theme(Id, dark ? 1 : 0);
        View.SetBackground(dark);
    }

    public WindowPlacementInfo CapturePlacement()
    {
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        return new WindowPlacementInfo { X = bounds.X, Y = bounds.Y, Width = bounds.Width, Height = bounds.Height, Maximized = WindowState == FormWindowState.Maximized };
    }

    protected override void OnWebEvent(int kind, string? text) => View.OnWebEvent(kind, text);

    protected override void OnCloseRequested(CloseReason reason)
    {
        if (extra != null)
        {
            switch (ShellRules.ExtraWindowClosingAction(reason, app.Exiting, app.Settings.CloseToTray, app.OtherWindowsVisible(this)))
            {
                case ExtraClosingAction.Discard:
                    app.ForgetWindow(this);
                    CloseNative();
                    break;
                case ExtraClosingAction.Keep:
                    app.RememberWindow(this);
                    CloseNative();
                    break;
                case ExtraClosingAction.Exit:
                    _ = app.ExitAsync();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(reason), reason, "不認得的視窗關閉動作");
            }
            return;
        }
        app.Settings.Window = CapturePlacement();
        // Mac 的慣例：關掉視窗不等於結束 app（還在 Dock 與選單列，點圖示叫回來）；設定關掉「縮到背景」的照設定結束
        switch (ShellRules.ClosingAction(reason, app.Exiting, app.Settings.CloseToTray, app.OtherWindowsVisible(this)))
        {
            case MainClosingAction.HideToTray:
                Hide();
                app.ShowTrayHintOnce();
                break;
            case MainClosingAction.Hide:
                Hide();
                break;
            case MainClosingAction.Exit:
                _ = app.ExitAsync();
                break;
            default:
                CloseNative();
                break;
        }
    }

    protected override void OnClosed() => View.Detach();
}
