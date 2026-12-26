using Myriagent.Remote;
using Myriagent.Security;

namespace Myriagent.RemoteDesk;

// 遠端桌面被看的一方的畫面與輸入的介面（docs/sync-protocol.md 14.16）：桌面（DXGI／GDI／鎖定畫面支援）與伺服器（MyriagentHub 那台，
// 經鎖定畫面支援的伺服器模式，2026-12-03）各自實作，工作階段（DeskSession）共用。實作要碰 Win32 的都留在各自的組件

/// <summary>一個螢幕（實際像素）</summary>
internal sealed record DeskScreenInfo(string Name, DeskRect Bounds, bool Primary);

/// <summary>擷取的結果</summary>
internal enum DeskCapture
{
    /// <summary>寫進了緩衝</summary>
    Ok,

    /// <summary>畫面和上一次一樣（DXGI 告訴我們沒有變化；緩衝沒動）</summary>
    Unchanged,

    /// <summary>擷取不到（UAC 等系統管理員確認畫面的安全桌面、顯示卡重設中）</summary>
    Failed,

    /// <summary>
    /// 這台鎖定中（<see cref="DeskSystem"/>）：鎖定畫面以一般權限看不到也操作不了。和 <see cref="Failed"/> 分開是因為判斷的來源不同——
    /// 鎖定時輸入桌面的名稱不一定會變（2026-11-12 實測 Windows 11 26300：照樣是 Default，DXGI 一張都不給、GDI 給全黑或鎖定前的畫面）
    /// </summary>
    Locked,

    /// <summary>擷取的方式換了（DXGI 改成 GDI、重建桌面複製）：重新問 <see cref="IDeskScreen.OutputSize"/> 再擷取一次</summary>
    Retry,

    /// <summary>那台的作業系統還沒允許 app 擷取畫面（Mac 的「螢幕錄製」）：要那台的人去設定裡允許</summary>
    NotAllowed,
}

/// <summary>滑鼠游標：位置是虛擬桌面的像素；<see cref="ShapeId"/> 變了才需要新的圖</summary>
internal sealed record DeskCursorState(int X, int Y, bool Visible, long ShapeId);

/// <summary>游標的圖（PNG）與熱點（像素）</summary>
internal sealed record DeskCursorImage(byte[] Png, int Width, int Height, int HotX, int HotY);

/// <summary>
/// 遠端桌面被看的電腦的畫面與輸入（<see cref="DxgiDeskScreen"/> 是真的；測試以假的換掉，不碰真的螢幕與滑鼠鍵盤）。
/// <see cref="OutputSize"/>、<see cref="Capture"/>、<see cref="Cursor"/>、<see cref="CursorImage"/> 只在擷取執行緒呼叫，
/// <see cref="Inject"/> 與 <see cref="ReleaseAll"/> 可能在別的執行緒
/// </summary>
internal interface IDeskScreen : IDisposable
{
    /// <summary>目前的螢幕（主螢幕不一定在第一個）</summary>
    IReadOnlyList<DeskScreenInfo> Screens();

    /// <summary>整個虛擬桌面的範圍</summary>
    DeskRect VirtualBounds();

    /// <summary>這個螢幕要傳送的大小（擷取的方式決定：GPU 縮小只能減半，<paramref name="maxWidth"/> 是看的一方要求的寬度上限）</summary>
    (int W, int H) OutputSize(DeskRect bounds, int? maxWidth);

    /// <summary>
    /// 把 <paramref name="bounds"/> 的畫面（不含游標）縮成 <see cref="OutputSize"/> 的大小，以 BGRA、由上而下寫進 <paramref name="bgra"/>
    /// （長度 width×height×4）。<paramref name="force"/>：就算沒有變化也要寫（整個畫面重送時）
    /// </summary>
    DeskCapture Capture(DeskRect bounds, int width, int height, byte[] bgra, bool force);

    /// <summary>目前的游標</summary>
    DeskCursorState? Cursor();

    /// <summary>目前游標的圖（形狀變了才呼叫）；拿不到回 null</summary>
    DeskCursorImage? CursorImage();

    /// <summary>注入輸入（座標是相對於 <paramref name="screen"/> 的比例）</summary>
    void Inject(IReadOnlyList<DeskInputEvent> events, DeskRect screen, DeskRect virtualScreen);

    /// <summary>放開還按著的按鍵與滑鼠鍵（工作階段結束時）</summary>
    void ReleaseAll();

    /// <summary>擷取執行緒要結束了（在擷取執行緒呼叫）：放開擷取期間「螢幕不要關」的要求</summary>
    void CaptureEnded();
}

/// <summary>畫面來源現在只能看、不能操作（<see cref="DeskSession"/> 把說明告訴看的一方）</summary>
internal interface IDeskViewOnly
{
    /// <summary>給看的一方的說明；可以操作時是 null</summary>
    string? ViewOnlyNote { get; }
}

/// <summary>
/// 安全桌面的輸入（計畫第 3 階段 3b、切片 4）：畫面是安全桌面時，輸入不由 app 注入（一般權限送不進去），而是看的一方以**服務的金鑰**加密、
/// app 原樣轉給服務的幫手。app 沒有那把金鑰：造不出也改不了輸入——所以同一個使用者的其他程式（包括被改掉的 app）不能經它按 UAC
/// </summary>
internal interface IDeskSecureInput
{
    /// <summary>中樞在開始被看時給：這個工作階段的 deskOpen 信封（伺服器簽的原樣；沒有就只能看）</summary>
    void OfferEnvelope(string sessionId, CommandEnvelope? envelope);

    /// <summary>現在的畫面是安全桌面（幫手擷取的）：app 不注入輸入</summary>
    bool SecureActive { get; }

    /// <summary>服務這個工作階段的公鑰（幫手驗過信封之後才有）：告訴看的一方，它才能把安全桌面的輸入加密給服務</summary>
    string? ServicePublicKey { get; }

    /// <summary>轉一包以服務的金鑰加密的輸入（任何執行緒，不等）</summary>
    void SubmitSecureInput(long n, string ct);
}

/// <summary>這台的鎖定畫面支援，用來決定擷取不到時怎麼說明（<see cref="DeskScreenRules.StatusText"/>）</summary>
internal enum DeskServiceState
{
    /// <summary>不知道（畫面來源不經鎖定畫面支援）：照原本的說法</summary>
    Unknown,

    /// <summary>沒裝：告訴看的一方怎麼裝</summary>
    NotInstalled,

    /// <summary>裝了但連不上、或幫手也擷取不到</summary>
    Unavailable,
}

/// <summary>畫面來源知道這台的鎖定畫面支援的狀態（<see cref="SecureDeskScreen"/>）</summary>
internal interface IDeskServiceStateSource
{
    DeskServiceState ServiceState { get; }
}

/// <summary>遠端桌面擷取的判斷（純函式）</summary>
internal static class DeskScreenRules
{
    /// <summary>DXGI 建立後連續幾次（每次等 0.5 秒）沒有第一張畫面就叫醒螢幕</summary>
    public const int WakeAfterMisses = 1;

    /// <summary>連續幾次沒有第一張畫面就改用 GDI（叫醒之後再給兩次機會：螢幕醒來 DWM 才開始出畫面）</summary>
    public const int FallBackAfterMisses = 3;

    /// <summary>擷取一直要重來（<see cref="DeskCapture.Retry"/>）連續幾次之後告訴看的一方（每次約 0.5 秒）</summary>
    public const int RetryStatusAfter = 6;

    /// <summary>
    /// 擷取不到的期間多久重送一次說明：這段期間沒有影格也沒有確認，伺服器 <see cref="Myriagent.Remote.DeskRules.IdleForget"/> 沒有封包就忘掉工作階段
    /// </summary>
    public const int StatusRepeatMs = 60_000;

    /// <summary>鎖定：系統回報鎖定，而且登入畫面的程序在（<paramref name="logonUiRunning"/> 只在系統回報鎖定時才問：列程序比較貴）</summary>
    public static bool Locked(bool flagsSayLocked, Func<bool> logonUiRunning) => flagsSayLocked && logonUiRunning();

    /// <summary>沒有第一張畫面的第 <paramref name="misses"/> 次要做什麼</summary>
    public static (bool Wake, bool FallBack) OnNoFirstFrame(int misses)
        => (misses == WakeAfterMisses, misses >= FallBackAfterMisses);

    /// <summary>
    /// 擷取不到時給看的一方的說明；可以擷取（或只是正在重來、還沒到 <see cref="RetryStatusAfter"/>）回 null。
    /// <paramref name="service"/> 是這台的鎖定畫面支援（2026-11-17 使用者要從遠端解鎖：以前只說「看不到也操作不了」，沒說裝了服務就可以）
    /// </summary>
    public static string? StatusText(DeskCapture captured, int retries, DeskServiceState service = DeskServiceState.Unknown) => captured switch
    {
        DeskCapture.Locked => service switch
        {
            DeskServiceState.NotInstalled => LockedNoServiceText,
            DeskServiceState.Unavailable => LockedServiceDownText,
            _ => LockedText,
        },
        DeskCapture.Failed => service switch
        {
            DeskServiceState.NotInstalled => SecureDesktopNoServiceText,
            DeskServiceState.Unavailable => SecureDesktopServiceDownText,
            _ => SecureDesktopText,
        },
        DeskCapture.Retry when retries >= RetryStatusAfter => RetryText,
        DeskCapture.NotAllowed => NotAllowedText,
        _ => null,
    };

    /// <summary>怎麼裝鎖定畫面支援（給看的一方；設定頁的那一區在「多電腦同步」）</summary>
    public const string InstallHint = "要能從遠端看鎖定畫面、輸入 PIN 或密碼解鎖：在那台電腦解除鎖定後，到「設定」→「多電腦同步」→「遠端桌面的鎖定畫面支援」按「安裝…」，"
        + "並在那台同意 Windows 的系統管理員確認（每台只要做一次）";

    public const string NotAllowedText = "那台 Mac 還沒有允許這個 app 錄製螢幕，所以看不到畫面。請在那台到「系統設定」→「隱私權與安全性」→「螢幕與系統錄音」打開它（允許之後系統會要求重新開啟這個 app）";

    public const string LockedNoServiceText = "那台電腦目前鎖定中，而且還沒安裝「鎖定畫面支援」，所以遠端看不到也操作不了鎖定畫面。" + InstallHint + "。現在要有人在那台解除鎖定，解除之後這裡會自動恢復";

    public const string LockedServiceDownText = "那台電腦目前鎖定中。那台裝了「鎖定畫面支援」，但這次連不上它（正在重試）；一直這樣的話，請在那台解除鎖定後到「設定」→「多電腦同步」→「遠端桌面的鎖定畫面支援」看狀態，必要時重新安裝";

    public const string SecureDesktopNoServiceText = "那台目前是系統管理員的確認畫面（或其他受保護的畫面），那台還沒安裝「鎖定畫面支援」，遠端看不到也操作不了。" + InstallHint + "。那台的人處理之後這裡就會恢復";

    public const string SecureDesktopServiceDownText = "那台目前是系統管理員的確認畫面（或其他受保護的畫面）。那台裝了「鎖定畫面支援」，但這次連不上它（正在重試）；那台的人處理之後這裡也會恢復";

    public const string LockedText = "那台電腦目前鎖定中：鎖定畫面遠端看不到也操作不了。要有人在那台電腦前解除鎖定，解除之後這裡會自動恢復";

    public const string SecureDesktopText = "那台目前是系統管理員的確認畫面（或其他受保護的畫面），遠端看不到也操作不了；那台的人處理之後就會恢復";

    public const string RetryText = "那台暫時擷取不到畫面（螢幕可能關著或顯示卡正在重設），正在重試";
}

/// <summary>一個變動的區塊（像素座標與 JPEG）</summary>
internal sealed record DeskTile(DeskRect Rect, byte[] Jpeg);

/// <summary>把緩衝裡的一塊壓成 JPEG（桌面與伺服器各以 GDI+ 實作；Protocol 不能參考 System.Drawing）</summary>
internal interface IDeskJpeg
{
    /// <summary><paramref name="bgra"/> 是寬 <paramref name="width"/> 的 BGRA、由上而下；壓 <paramref name="rect"/> 那一塊</summary>
    byte[] Encode(byte[] bgra, int width, DeskRect rect, int quality);
}

/// <summary>工作階段的記錄（桌面寫 app 的記錄檔，伺服器寫 ILogger）</summary>
internal interface IDeskLog
{
    void Warn(string message);

    void Error(string message, Exception ex);
}

/// <summary>什麼都不記的記錄（測試）</summary>
internal sealed class NullDeskLog : IDeskLog
{
    public static readonly NullDeskLog Instance = new();

    public void Warn(string message)
    {
    }

    public void Error(string message, Exception ex)
    {
    }
}
