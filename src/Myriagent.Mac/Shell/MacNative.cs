using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;

namespace Myriagent.UI;

/// <summary>原生外殼 libmacshell.dylib 的介面（說明見 Native/MacShell.h；函式與列舉要和它一致）</summary>
internal static unsafe partial class MacNative
{
    private const string Lib = "macshell";

    public const int Ready = 1, Reopen = 2, QuitRequested = 3, SessionEnd = 4, ThemeChanged = 5, ActiveChanged = 6, Wake = 7, ScreenUnseen = 8, Menu = 9,
        TrayOpening = 10, NotificationClick = 11, WindowClose = 20, WindowClosed = 21, WindowState = 22, WindowFrame = 23, WebMessage = 30, WebLoaded = 31,
        WebTitle = 32, WebNavigate = 33, WebCrashed = 34;

    [Flags]
    public enum State
    {
        None = 0,
        Visible = 1,
        Miniaturized = 2,
        Zoomed = 4,
        Key = 8,
        FullScreen = 16,
    }

    [LibraryImport(Lib)] public static partial void ms_free(void* memory);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void ms_init(string appName, string scheme, delegate* unmanaged<int, long, byte*, long, int> onEvent,
        delegate* unmanaged<long, long, byte*, byte*, void> onScheme, delegate* unmanaged<long, void> onCancel);

    [LibraryImport(Lib)] public static partial void ms_run(int accessory);
    [LibraryImport(Lib)] public static partial void ms_stop();
    [LibraryImport(Lib)] public static partial void ms_post(delegate* unmanaged<void*, void> fn, void* context);
    [LibraryImport(Lib)] public static partial int ms_is_main_thread();
    [LibraryImport(Lib)] public static partial int ms_is_dark();
    [LibraryImport(Lib)] public static partial int ms_app_active();
    [LibraryImport(Lib)] public static partial void ms_activate();
    [LibraryImport(Lib)] public static partial double ms_idle_seconds();
    [LibraryImport(Lib)] public static partial void ms_cursor(out double x, out double y);
    [LibraryImport(Lib)] public static partial byte* ms_screens();
    [LibraryImport(Lib)] public static partial int ms_escape_down();
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_dock_badge(string text);
    [LibraryImport(Lib)] public static partial void ms_dock_bounce(int critical);
    [LibraryImport(Lib)] public static partial void ms_lock_screen();
    [LibraryImport(Lib)] public static partial int ms_screen_unseen();

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_window_create(long id, string options);
    [LibraryImport(Lib)] public static partial void ms_window_show(long id, int activate);
    [LibraryImport(Lib)] public static partial void ms_window_hide(long id);
    [LibraryImport(Lib)] public static partial void ms_window_close(long id);
    [LibraryImport(Lib)] public static partial void ms_window_minimize(long id);
    [LibraryImport(Lib)] public static partial void ms_window_restore(long id);
    [LibraryImport(Lib)] public static partial void ms_window_zoom(long id, int zoomed);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_window_title(long id, string title);
    [LibraryImport(Lib)] public static partial void ms_window_theme(long id, int dark);
    [LibraryImport(Lib)] public static partial void ms_window_border(long id, int rgb);
    [LibraryImport(Lib)] public static partial void ms_window_top(long id, int on);
    [LibraryImport(Lib)] public static partial void ms_window_set_frame(long id, double x, double y, double w, double h);
    [LibraryImport(Lib)] public static partial int ms_window_get(long id, out double x, out double y, out double w, out double h);
    [LibraryImport(Lib)] public static partial long ms_window_at(double x, double y);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_web_load(long id, string url);
    [LibraryImport(Lib)] public static partial void ms_web_reload(long id);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_web_post(long id, string json);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void ms_web_eval(long id, string script, delegate* unmanaged<void*, byte*, void> done, void* context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void ms_web_snapshot(long id, string path, delegate* unmanaged<void*, byte*, void> done, void* context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void ms_scheme_reply(long requestId, int status, string? headers, byte* data, long length, int finished);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_tray_set(string tooltip, int badge);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_tray_set_menu(string items);
    [LibraryImport(Lib)] public static partial void ms_tray_remove();

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int ms_alert(string options);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial byte* ms_file_dialog(string options);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int ms_copy_text(string text);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int ms_copy_file(string path);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int ms_open(string pathOrUrl);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_reveal(string path);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int ms_open_terminal(string commandFile);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_notify(string id, string title, string body);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void ms_speak(string text, double rate, double semitones, delegate* unmanaged<void*, void> started, delegate* unmanaged<void*, void> finished, void* context);
    [LibraryImport(Lib)] public static partial void ms_speak_stop();

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial byte* ms_thumbnail(string path, int size, out long length);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int ms_image_info(string path, out int width, out int height, out int orientation);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int ms_image_convert(string path, string? target, int maxEdge, double quality);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial byte* ms_image_web(string? path, byte* data, long dataLength, int maxEdge, long maxPixels, int keepPng, double quality, out long length);
    [LibraryImport(Lib)] public static partial byte* ms_jpeg(byte* bgra, int stride, int x, int y, int w, int h, double quality, out long length);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int ms_fd_open(string path, out int missing);
    [LibraryImport(Lib)] public static partial int ms_fd_path(int fd, byte* buffer);
    [LibraryImport(Lib)] public static partial int ms_fd_stat(int fd, out int directory, out long links, out long size, out double modified, out ulong device, out ulong inode);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int ms_volume_kind(string path);

    [LibraryImport(Lib)] public static partial int ms_audio_get(out double volume, out int muted);
    [LibraryImport(Lib)] public static partial int ms_audio_set(double volume, int muted);
    [LibraryImport(Lib)] public static partial byte* ms_gpus();

    [LibraryImport(Lib)] public static partial int ms_desk_permissions(int request);
    [LibraryImport(Lib)] public static partial byte* ms_desk_screens();
    [LibraryImport(Lib)] public static partial int ms_desk_start(uint displayId, int width, int height);
    [LibraryImport(Lib)] public static partial void ms_desk_stop();
    [LibraryImport(Lib)] public static partial int ms_desk_frame(byte* bgra, int width, int height, int force);
    [LibraryImport(Lib)] public static partial int ms_desk_cursor(out double x, out double y, out long shape);
    [LibraryImport(Lib)] public static partial byte* ms_desk_cursor_image(out double hotX, out double hotY, out int width, out int height, out long length);
    [LibraryImport(Lib)] public static partial void ms_desk_mouse(int kind, double x, double y, int button, int clicks, double dx, double dy);
    [LibraryImport(Lib)] public static partial void ms_desk_key(ushort keyCode, int down, ulong flags);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_desk_text(string utf8);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void ms_desk_banner(string? text, delegate* unmanaged<void*, void> disconnect, void* context);
    [LibraryImport(Lib)] public static partial void ms_desk_wake();
    [LibraryImport(Lib)] public static partial void ms_desk_keep_awake(int on);

    /// <summary>原生層配置的 UTF-8 字串：讀成字串並釋放</summary>
    public static string? TakeString(byte* text)
    {
        if (text == null)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8((IntPtr)text);
        }
        finally
        {
            ms_free(text);
        }
    }

    public static byte[]? TakeBytes(byte* data, long length)
    {
        if (data == null)
            return null;
        try
        {
            return new ReadOnlySpan<byte>(data, checked((int)length)).ToArray();
        }
        finally
        {
            ms_free(data);
        }
    }

    public static JArray TakeArray(byte* text) => TakeString(text) is { } json && JToken.Parse(json) is JArray array ? array : new JArray();

    /// <summary>要一個物件當回呼的參數：回傳的指標交給原生層，回呼裡以 <see cref="Take{T}"/> 取回（只能取一次）</summary>
    public static void* Pin(object value) => (void*)GCHandle.ToIntPtr(GCHandle.Alloc(value));

    public static T Take<T>(void* context)
    {
        var handle = GCHandle.FromIntPtr((IntPtr)context);
        var value = (T)handle.Target!;
        handle.Free();
        return value;
    }
}
