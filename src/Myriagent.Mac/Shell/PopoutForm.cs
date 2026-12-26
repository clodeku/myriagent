using Newtonsoft.Json.Linq;

namespace Myriagent.UI;

/// <summary>只顯示一個對話的彈出視窗（Windows 的對應是 UI/PopoutForm.cs）</summary>
internal sealed class PopoutForm : Form
{
    private readonly AppController app;
    private bool initialized;

    public PopoutForm(AppController app, string conversationId)
    {
        this.app = app;
        ConversationId = conversationId;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        var minimum = ShellRules.FitMinimumSize(new Size(480, 420), [area]);
        var size = ShellRules.FitWithin(new Size(820, 900), area, 0.9, 0.9);
        CreateNative(new JObject
        {
            ["title"] = ShellRules.AppTitle, ["dark"] = app.IsDark, ["popout"] = true, ["minW"] = minimum.Width, ["minH"] = minimum.Height, ["w"] = size.Width, ["h"] = size.Height,
            ["x"] = area.Left + (area.Width - size.Width) / 2, ["y"] = area.Top + (area.Height - size.Height) / 2,
        });
        View = new PopoutWebView(this, app.Hub, app.Thumbnails, conversationId);
    }

    public string ConversationId { get; }

    public PopoutWebView View { get; }

    /// <summary>位置由呼叫端以 Bounds 指定（和 WinForms 的同名屬性；這裡建立時就有位置）</summary>
    public FormStartPosition StartPosition { get; set; }

    public override void Show()
    {
        base.Show();
        if (initialized)
            return;
        initialized = true;
        View.Initialize($"?mode=popout&conversation={Uri.EscapeDataString(ConversationId)}", app.IsDark);
    }

    public void ApplyTheme(bool dark)
    {
        MacNative.ms_window_theme(Id, dark ? 1 : 0);
        View.SetBackground(dark);
    }

    protected override void OnWebEvent(int kind, string? text) => View.OnWebEvent(kind, text);

    protected override void OnClosed()
    {
        View.Detach();
        app.OnPopoutClosed(this);
    }
}
