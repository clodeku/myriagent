// 共用的視窗程式碼（AppController、AppUpdateCoordinator、Program…）用到的 WinForms 型別，在 Mac 上以原生外殼實作同名的最小版本：
// 只有真的用到的成員，語意照 WinForms。這樣兩個平台編譯同一份程式，不必到處 #if。
using System.Drawing;
using Myriagent.Core;
using Myriagent.UI;
using Newtonsoft.Json.Linq;

namespace System.Windows.Forms;

internal enum FormWindowState
{
    Normal,
    Minimized,
    Maximized,
}

internal enum CloseReason
{
    None,
    WindowsShutDown,
    MdiFormClosing,
    UserClosing,
    TaskManagerClosing,
    FormOwnerClosing,
    ApplicationExitCall,
}

internal enum DialogResult
{
    None,
    OK,
    Cancel,
    Yes = 6,
    No = 7,
}

internal enum MessageBoxButtons
{
    OK,
    OKCancel,
    YesNo = 4,
}

internal enum MessageBoxIcon
{
    None,
    Error = 16,
    Question = 32,
    Warning = 48,
    Information = 64,
}

internal enum MessageBoxDefaultButton
{
    Button1,
}

[Flags]
internal enum MessageBoxOptions
{
    None,
    DefaultDesktopOnly,
}

internal enum UnhandledExceptionMode
{
    CatchException,
}

internal static class MessageBox
{
    public static DialogResult Show(Form? owner, string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon) => Show(text, caption, buttons, icon);

    public static DialogResult Show(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon, MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1,
        MessageBoxOptions options = MessageBoxOptions.None)
    {
        var (labels, results) = buttons switch
        {
            MessageBoxButtons.YesNo => (new[] { "是", "否" }, new[] { DialogResult.Yes, DialogResult.No }),
            MessageBoxButtons.OKCancel => (new[] { "確定", "取消" }, new[] { DialogResult.OK, DialogResult.Cancel }),
            _ => (new[] { "好" }, new[] { DialogResult.OK }),
        };
        // 警示框的標題放第一段，其餘放說明
        var split = text.IndexOf("\n\n", StringComparison.Ordinal);
        var picked = MacNative.ms_alert(new JObject
        {
            ["title"] = caption,
            ["message"] = split > 0 ? text[..split] : text,
            ["detail"] = split > 0 ? text[(split + 2)..] : string.Empty,
            ["buttons"] = new JArray(labels),
            ["style"] = icon switch { MessageBoxIcon.Error => "critical", MessageBoxIcon.Information or MessageBoxIcon.None => "info", _ => "warning" },
        }.ToString());
        return picked >= 0 && picked < results.Length ? results[picked] : results[^1];
    }
}

internal sealed class Screen(Rectangle workingArea)
{
    public Rectangle WorkingArea { get; } = workingArea;

    public static unsafe Screen[] AllScreens
    {
        get
        {
            var list = MacNative.TakeArray(MacNative.ms_screens()).OfType<JObject>()
                .Select(o => new Screen(new Rectangle((int)o.Value<double>("x"), (int)o.Value<double>("y"), (int)o.Value<double>("w"), (int)o.Value<double>("h")))).ToArray();
            return list.Length > 0 ? list : [new Screen(new Rectangle(0, 0, 1440, 900))];
        }
    }

    public static Screen PrimaryScreen => AllScreens[0];

    public static Screen FromPoint(Point point) => AllScreens.FirstOrDefault(s => s.WorkingArea.Contains(point)) ?? PrimaryScreen;
}

internal static class Cursor
{
    public static Point Position
    {
        get
        {
            MacNative.ms_cursor(out var x, out var y);
            return new Point((int)x, (int)y);
        }
    }
}

/// <summary>UI 執行緒的計時器（Tick 一定在 UI 執行緒）</summary>
internal sealed class Timer : IDisposable
{
    private readonly SynchronizationContext ui = SynchronizationContext.Current ?? throw new InvalidOperationException("計時器要在 UI 執行緒建立");
    private Threading.Timer? timer;
    private int interval = 100;
    private int generation;
    private int waiting;

    public event EventHandler? Tick;

    public bool Enabled => timer != null;

    public int Interval
    {
        get => interval;
        set
        {
            interval = Math.Max(1, value);
            if (timer != null)
            {
                Stop();
                Start();
            }
        }
    }

    public void Start()
    {
        if (timer != null)
            return;
        var mine = ++generation;
        timer = new Threading.Timer(_ =>
        {
            // 上一次的還沒輪到就不再排（和 WM_TIMER 一樣不堆積）：主執行緒停了一下之後才不會連著補跑幾十次
            if (Interlocked.Exchange(ref waiting, 1) == 1)
                return;
            ui.Post(_ =>
            {
                Volatile.Write(ref waiting, 0);
                // 停掉之後才輪到的不算
                if (mine == generation && timer != null)
                    Tick?.Invoke(this, EventArgs.Empty);
            }, null);
        }, null, interval, interval);
    }

    public void Stop()
    {
        generation++;
        timer?.Dispose();
        timer = null;
    }

    public void Dispose() => Stop();
}

/// <summary>視窗的共同部分（MainForm、PopoutForm 繼承）</summary>
internal abstract class Form
{
    private MacNative.State state;
    private Rectangle bounds;

    protected Form()
    {
        Id = MacShell.Register(this);
    }

    /// <summary>原生視窗的代號（也當成 Handle）</summary>
    public long Id { get; }

    public IntPtr Handle => (IntPtr)Id;

    public bool IsHandleCreated { get; private set; }

    public bool IsDisposed { get; private set; }

    /// <summary>點就是點：螢幕縮放由系統處理，所以一律當成 100%</summary>
    public int DeviceDpi => 96;

    public event EventHandler? FormClosed;

    /// <summary>網頁要資源時由視窗的 AgentWebView 處理</summary>
    public Action<MacResourceRequest>? WebResource { get; set; }

    public static Form? ActiveForm => MacShell.All.FirstOrDefault(f => !f.IsDisposed && f.state.HasFlag(MacNative.State.Key));

    /// <summary>看得到或縮到 Dock（和 WinForms 一樣：最小化的視窗也算 Visible，藏起來的才不算）</summary>
    public bool Visible => !IsDisposed && (state & (MacNative.State.Visible | MacNative.State.Miniaturized)) != 0;

    public FormWindowState WindowState
    {
        get => state.HasFlag(MacNative.State.Miniaturized) ? FormWindowState.Minimized
            : (state & (MacNative.State.Zoomed | MacNative.State.FullScreen)) != 0 ? FormWindowState.Maximized : FormWindowState.Normal;
        set
        {
            if (value == FormWindowState.Minimized)
                MacNative.ms_window_minimize(Id);
            else if (value == FormWindowState.Maximized)
                MacNative.ms_window_zoom(Id, 1);
            else
                MacNative.ms_window_restore(Id);
            Refresh();
        }
    }

    public Rectangle Bounds
    {
        get
        {
            Refresh();
            return bounds;
        }
        set
        {
            bounds = value;
            if (IsHandleCreated)
                MacNative.ms_window_set_frame(Id, value.X, value.Y, value.Width, value.Height);
        }
    }

    public Rectangle RestoreBounds => bounds;

    private bool topMost;

    /// <summary>浮在其他視窗上面（別的 app 在前面時也看得到）</summary>
    public bool TopMost
    {
        get => topMost;
        set
        {
            topMost = value;
            if (IsHandleCreated && !IsDisposed)
                MacNative.ms_window_top(Id, value ? 1 : 0);
        }
    }

    public string Text
    {
        set => MacNative.ms_window_title(Id, value);
    }

    /// <summary>建立原生視窗（還沒顯示）</summary>
    protected void CreateNative(JObject options)
    {
        MacNative.ms_window_create(Id, options.ToString(Newtonsoft.Json.Formatting.None));
        IsHandleCreated = true;
        // 開出來就是最大化的：還原後的大小是存著的那一份，不是現在的外框（不然再結束一次，原本的大小就沒了）
        if (options["x"] != null)
            bounds = new Rectangle(options.Value<int>("x"), options.Value<int>("y"), options.Value<int>("w"), options.Value<int>("h"));
        Refresh();
    }

    private void Refresh()
    {
        if (!IsHandleCreated || IsDisposed)
            return;
        var flags = MacNative.ms_window_get(Id, out var x, out var y, out var w, out var h);
        if (flags < 0)
            return;
        state = (MacNative.State)flags;
        if ((state & (MacNative.State.Zoomed | MacNative.State.FullScreen)) == 0 || bounds.IsEmpty)
            bounds = new Rectangle((int)Math.Round(x), (int)Math.Round(y), (int)Math.Round(w), (int)Math.Round(h));
    }

    public virtual void Show() => ShowCore(activate: true);

    protected void ShowCore(bool activate)
    {
        if (IsDisposed)
            return;
        MacNative.ms_window_show(Id, activate ? 1 : 0);
        Refresh();
    }

    public void Hide()
    {
        if (IsDisposed)
            return;
        MacNative.ms_window_hide(Id);
        Refresh();
    }

    public void Activate()
    {
        if (!IsDisposed && Visible)
            ShowCore(activate: true);
    }

    /// <summary>由 app 關掉視窗（同 WinForms 的 Close：先經 <see cref="OnCloseRequested"/>，原因是 None）</summary>
    public void Close()
    {
        if (!IsDisposed)
            OnCloseRequested(CloseReason.None);
    }

    /// <summary>真的關掉</summary>
    protected void CloseNative()
    {
        if (!IsDisposed)
            MacNative.ms_window_close(Id);
    }

    public void BeginInvoke(Action action) => MacShell.Post(_ => action(), null);

    /// <summary>使用者按了關閉鈕，或 app 自己要關：由視窗決定藏起來還是關掉</summary>
    protected virtual void OnCloseRequested(CloseReason reason) => CloseNative();

    protected virtual void OnClosed()
    {
    }

    protected virtual void OnStateChanged()
    {
    }

    protected virtual void OnWebEvent(int kind, string? text)
    {
    }

    internal void OnNativeEvent(int kind, string? text, long value)
    {
        switch (kind)
        {
            case MacNative.WindowClose:
                OnCloseRequested(CloseReason.UserClosing);
                break;
            case MacNative.WindowClosed:
                IsDisposed = true;
                OnClosed();
                FormClosed?.Invoke(this, EventArgs.Empty);
                break;
            case MacNative.WindowState:
                state = (MacNative.State)value;
                OnStateChanged();
                break;
            case MacNative.WindowFrame:
                Refresh();
                break;
            default:
                OnWebEvent(kind, text);
                break;
        }
    }
}

internal static class Application
{
    public static event EventHandler<ThreadExceptionEventArgs>? ThreadException
    {
        // 主執行緒的例外在 MacShell 的分派接住並記錄，不會到這裡
        add { }
        remove { }
    }

    public static void SetUnhandledExceptionMode(UnhandledExceptionMode mode)
    {
    }

    /// <summary>進入主迴圈，直到 AppController.ExitThread</summary>
    public static void Run(AppController app) => MacNative.ms_run(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MYRIAGENT_AGENT_PROBE")) ? 0 : 1);
}

internal static class ApplicationConfiguration
{
    public static void Initialize() => MacShell.Initialize();
}

internal enum FormStartPosition
{
    Manual,
    CenterScreen,
}
