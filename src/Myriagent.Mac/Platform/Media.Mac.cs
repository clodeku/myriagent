using Myriagent.Agents;
using Myriagent.Media;
using Myriagent.RemoteDesk;
using Myriagent.Remote;
using Myriagent.Speech;
using Myriagent.UI;
using Myriagent.Hub;
using Newtonsoft.Json.Linq;
using System.Runtime.InteropServices;

namespace Myriagent.Files
{
    internal sealed partial class ThumbnailService
    {
        private static unsafe byte[]? Render(string path, int size) => MacNative.TakeBytes(MacNative.ms_thumbnail(path, size, out var length), length);
    }

    internal static partial class WebImages
    {
        private static unsafe byte[]? Recode(byte[] image, int keepPng, int quality)
        {
            fixed (byte* data = image)
                return MacNative.TakeBytes(MacNative.ms_image_web(null, data, image.Length, 0, MediaViewRules.MaxPixels, keepPng, quality / 100.0, out var length), length);
        }

        private static unsafe byte[]? Scale(Stream stream, string path, int maxSide, int keepPng, int quality)
            => MacNative.TakeBytes(MacNative.ms_image_web(path, null, 0, maxSide, MediaViewRules.MaxPixels, keepPng, quality / 100.0, out var length), length);
    }
}

namespace Myriagent.Agents
{
    internal static partial class AgentAttachmentProcessor
    {
        /// <summary>給模型看的圖（規則同 Windows：太大、格式不收、要轉正的另存 JPEG；其他原圖直接給）。解碼用系統的 ImageIO，WebP、HEIC 都讀得了</summary>
        private static void PrepareImage(AgentAttachment attachment, string modelImageDirectory)
        {
            string? contentType = null;
            try
            {
                using (var stream = File.OpenRead(attachment.StoredPath))
                    contentType = DetectContentType(stream);
                if (MacNative.ms_image_info(attachment.StoredPath, out var width, out var height, out var orientation) == 0)
                    throw new InvalidDataException("讀不了這張圖");
                if (orientation <= 1 && !AgentAttachmentRules.NeedsModelCopy(attachment.StoredPath, contentType, attachment.SizeBytes, width, height))
                {
                    // 原圖直接給模型前先完整解碼一次：資料損毀的圖送出去 API 會拒絕整輪
                    if (MacNative.ms_image_convert(attachment.StoredPath, null, 0, 0) == 0)
                        throw new InvalidDataException("圖片資料不完整");
                    attachment.ModelImagePaths = [attachment.StoredPath];
                    return;
                }
                Directory.CreateDirectory(modelImageDirectory);
                var target = Path.Combine(modelImageDirectory, $"{attachment.Id}.jpg");
                if (MacNative.ms_image_convert(attachment.StoredPath, target, AgentAttachmentRules.ModelImageMaxEdge, 0.85) == 0)
                    throw new InvalidDataException("縮圖失敗");
                attachment.ModelImagePaths = [target];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentAttachmentProcessor] 圖片處理失敗 {attachment.StoredPath}：{ex.Message}");
                attachment.ModelImagePaths = AgentAttachmentRules.CanSendUndecoded(contentType, attachment.SizeBytes) ? UseUndecodedImage(attachment, modelImageDirectory) : [];
            }
        }
    }
}

namespace Myriagent.Speech
{
    /// <summary>語音通知：系統內建的語音（AVSpeechSynthesizer，優先臺灣中文裡品質最好的那個）</summary>
    internal sealed unsafe class SapiSpeechEngine : ISpeechEngine
    {
        private sealed class Utterance(Action onStart)
        {
            public readonly Action OnStart = onStart;
            public readonly ManualResetEventSlim Done = new();
        }

        private static Utterance? current;

        public static SapiSpeechEngine Create(string? waveFile = null) => new();

        public void Speak(string text, VoiceTuning tuning, Func<bool> shouldStop, Action onStart)
        {
            var utterance = new Utterance(onStart);
            current = utterance;
            MacShell.Post(_ => MacNative.ms_speak(text, tuning.Speed, tuning.PitchSemitones, &Started, &Finished, null), null);
            // 念完、或呼叫端要停：停下後等系統回報結束（最多 1 秒）
            while (!utterance.Done.Wait(100))
            {
                if (!shouldStop())
                    continue;
                MacShell.Post(_ => MacNative.ms_speak_stop(), null);
                utterance.Done.Wait(1000);
                return;
            }
        }

        [UnmanagedCallersOnly]
        private static void Started(void* context) => current?.OnStart();

        [UnmanagedCallersOnly]
        private static void Finished(void* context) => current?.Done.Set();

        public void Dispose()
        {
        }
    }
}

namespace Myriagent.RemoteDesk
{
    /// <summary>畫面區塊壓成 JPEG（Windows 的對應在 DeskFrameEncoder.cs）</summary>
    internal sealed class DeskFrameEncoder : IDeskJpeg
    {
        public static readonly DeskFrameEncoder Instance = new();

        public unsafe byte[] Encode(byte[] bgra, int width, DeskRect rect, int quality)
        {
            fixed (byte* data = bgra)
                return MacNative.TakeBytes(MacNative.ms_jpeg(data, width * 4, rect.X, rect.Y, rect.W, rect.H, quality / 100.0, out var length), length) ?? [];
        }
    }

    /// <summary>
    /// 被別台遠端桌面看時的畫面與輸入：ScreenCaptureKit 擷取（沒有變化就不送）、CGEvent 注入。要使用者在「系統設定 → 隱私權與安全性」允許
    /// 「螢幕錄製」與「輔助使用」；只給了前者時可以看、不能操作。鎖定畫面一律擷取不到（回鎖定的說明）
    /// </summary>
    internal sealed class MacDeskScreen : IDeskScreen, IDeskViewOnly
    {
        private readonly object gate = new();
        private readonly HashSet<int> buttons = new();
        private readonly HashSet<int> keys = new();
        private (DeskRect Bounds, int W, int H)? active;
        private long lastDown;
        private int clicks;
        private (int X, int Y) lastDownAt;
        private int permissions = -1;
        private long permissionsAt;

        /// <summary>第一次問的時候請系統跳出詢問；還有沒允許的就每 3 秒重看一次——使用者在連線中允許了「輔助使用」，不必重新連線就能操作</summary>
        private int Permissions
        {
            get
            {
                var now = Environment.TickCount64;
                if (permissions < 0 || (permissions != 3 && now - permissionsAt > 3000))
                {
                    permissions = MacNative.ms_desk_permissions(permissions < 0 ? 1 : 0);
                    permissionsAt = now;
                }
                return permissions;
            }
        }

        public string? ViewOnlyNote => (Permissions & 2) == 0 ? "這台 Mac 還沒有允許「輔助使用」，目前只能看、不能操作（系統設定 → 隱私權與安全性 → 輔助使用）" : null;

        private static unsafe List<(uint Id, DeskScreenInfo Info)> Displays()
            => MacNative.TakeArray(MacNative.ms_desk_screens()).OfType<JObject>().Select(o => (o.Value<uint>("id"), new DeskScreenInfo(o.Value<string>("name") ?? "螢幕",
                new DeskRect((int)o.Value<double>("x"), (int)o.Value<double>("y"), (int)o.Value<double>("w"), (int)o.Value<double>("h")), o.Value<bool>("primary")))).ToList();

        public IReadOnlyList<DeskScreenInfo> Screens() => Displays().Select(d => d.Info).ToList();

        public DeskRect VirtualBounds()
        {
            var all = Screens();
            if (all.Count == 0)
                return new DeskRect(0, 0, 1, 1);
            int x = all.Min(s => s.Bounds.X), y = all.Min(s => s.Bounds.Y);
            return new DeskRect(x, y, all.Max(s => s.Bounds.Right) - x, all.Max(s => s.Bounds.Bottom) - y);
        }

        // 螢幕座標是點（Retina 是實際像素的一半）：照兩倍的像素送，看的一方選了較小的寬度就照它
        public (int W, int H) OutputSize(DeskRect bounds, int? maxWidth) => DeskRules.SendSize(bounds.W * 2, bounds.H * 2, maxWidth);

        public unsafe DeskCapture Capture(DeskRect bounds, int width, int height, byte[] bgra, bool force)
        {
            if (MacNative.ms_screen_unseen() != 0)
            {
                MacNative.ms_desk_wake();
                if (MacNative.ms_screen_unseen() != 0)
                    return DeskCapture.Locked;
            }
            if ((Permissions & 1) == 0)
                return DeskCapture.NotAllowed;
            // 看的期間螢幕自己關掉的話，畫面就停在關掉之前的那一張（也叫不醒：看的一方不一定會動滑鼠）
            MacNative.ms_desk_keep_awake(1);
            if (active != (bounds, width, height))
            {
                var display = Displays().FirstOrDefault(d => d.Info.Bounds == bounds);
                active = null;
                if (MacNative.ms_desk_start(display.Id, width, height) == 0)
                    return DeskCapture.Failed;
                active = (bounds, width, height);
                force = true;
            }
            fixed (byte* data = bgra)
            {
                // 剛開始的第一張要等系統送來
                for (var i = 0; i < 40; i++)
                {
                    switch (MacNative.ms_desk_frame(data, width, height, force ? 1 : 0))
                    {
                        case 1:
                            return DeskCapture.Ok;
                        case 0 when !force:
                            return DeskCapture.Unchanged;
                        case < 0:
                            active = null;
                            return DeskCapture.Failed;
                    }
                    Thread.Sleep(50);
                }
            }
            return DeskCapture.Failed;
        }

        public DeskCursorState? Cursor()
        {
            var visible = MacNative.ms_desk_cursor(out var x, out var y, out var shape) != 0;
            return new DeskCursorState((int)x, (int)y, visible, shape);
        }

        public unsafe DeskCursorImage? CursorImage()
            => MacNative.TakeBytes(MacNative.ms_desk_cursor_image(out var hotX, out var hotY, out var w, out var h, out var length), length) is { } png
                ? new DeskCursorImage(png, w, h, (int)hotX, (int)hotY) : null;

        public void Inject(IReadOnlyList<DeskInputEvent> events, DeskRect screen, DeskRect virtualScreen)
        {
            if ((Permissions & 2) == 0)
                return;
            lock (gate)
            {
                foreach (var e in events)
                {
                    double x = screen.X + Math.Clamp(e.X, 0, 1) * (screen.W - 1), y = screen.Y + Math.Clamp(e.Y, 0, 1) * (screen.H - 1);
                    switch (e.Type)
                    {
                        case "mm":
                            MacNative.ms_desk_mouse(0, x, y, buttons.Count > 0 ? buttons.First() : -1, 0, 0, 0);
                            break;
                        case "md":
                            // 連按次數要自己算：系統只看事件帶的數字決定是不是連按兩下
                            var now = Environment.TickCount64;
                            clicks = now - lastDown < 500 && Math.Abs(lastDownAt.X - (int)x) < 5 && Math.Abs(lastDownAt.Y - (int)y) < 5 ? clicks + 1 : 1;
                            lastDown = now;
                            lastDownAt = ((int)x, (int)y);
                            buttons.Add(e.Button);
                            MacNative.ms_desk_mouse(1, x, y, e.Button, clicks, 0, 0);
                            break;
                        case "mu":
                            buttons.Remove(e.Button);
                            MacNative.ms_desk_mouse(2, x, y, e.Button, clicks, 0, 0);
                            break;
                        case "wh":
                            // Windows 的一格是 120；Mac 以像素捲
                            MacNative.ms_desk_mouse(3, x, y, 0, 0, -e.Dx / 2.0, e.Dy / 2.0);
                            break;
                        case "kd":
                        case "ku":
                            if (MacKeyRules.KeyCode(e.Key) is { } code)
                            {
                                if (e.Type == "kd")
                                    keys.Add(e.Key);
                                else
                                    keys.Remove(e.Key);
                                MacNative.ms_desk_key(code, e.Type == "kd" ? 1 : 0, MacKeyRules.Flags(keys));
                            }
                            break;
                        case "tx" when !string.IsNullOrEmpty(e.Text):
                            MacNative.ms_desk_text(e.Text);
                            break;
                    }
                }
            }
        }

        public void ReleaseAll()
        {
            lock (gate)
            {
                foreach (var key in keys.ToList())
                {
                    keys.Remove(key);
                    if (MacKeyRules.KeyCode(key) is { } code)
                        MacNative.ms_desk_key(code, 0, MacKeyRules.Flags(keys));
                }
                foreach (var button in buttons)
                    MacNative.ms_desk_mouse(2, lastDownAt.X, lastDownAt.Y, button, 1, 0, 0);
                buttons.Clear();
            }
        }

        public void CaptureEnded()
        {
            active = null;
            MacNative.ms_desk_keep_awake(0);
            MacNative.ms_desk_stop();
        }

        public void Dispose() => CaptureEnded();
    }

    /// <summary>
    /// 看的一方送的是 Windows 的虛擬鍵碼：換成 Mac 的鍵碼。Ctrl 換成 Command（Windows 使用者按 Ctrl+C 要的是複製），Windows 鍵換成 Control
    /// </summary>
    internal static class MacKeyRules
    {
        private const ulong Shift = 1 << 17, Control = 1 << 18, Option = 1 << 19, Command = 1 << 20;

        private static readonly Dictionary<int, ushort> Codes = new()
        {
            ['A'] = 0, ['S'] = 1, ['D'] = 2, ['F'] = 3, ['H'] = 4, ['G'] = 5, ['Z'] = 6, ['X'] = 7, ['C'] = 8, ['V'] = 9, ['B'] = 11, ['Q'] = 12, ['W'] = 13, ['E'] = 14,
            ['R'] = 15, ['Y'] = 16, ['T'] = 17, ['O'] = 31, ['U'] = 32, ['I'] = 34, ['P'] = 35, ['L'] = 37, ['J'] = 38, ['K'] = 40, ['N'] = 45, ['M'] = 46,
            ['1'] = 18, ['2'] = 19, ['3'] = 20, ['4'] = 21, ['6'] = 22, ['5'] = 23, ['9'] = 25, ['7'] = 26, ['8'] = 28, ['0'] = 29,
            [0xBB] = 24, [0xBD] = 27, [0xDD] = 30, [0xDB] = 33, [0xDE] = 39, [0xBA] = 41, [0xDC] = 42, [0xBC] = 43, [0xBF] = 44, [0xBE] = 47, [0xC0] = 50,
            [0x0D] = 36, [0x09] = 48, [0x20] = 49, [0x08] = 51, [0x1B] = 53, [0x2E] = 117, [0x24] = 115, [0x23] = 119, [0x21] = 116, [0x22] = 121,
            [0x25] = 123, [0x27] = 124, [0x28] = 125, [0x26] = 126, [0x14] = 57,
            [0x70] = 122, [0x71] = 120, [0x72] = 99, [0x73] = 118, [0x74] = 96, [0x75] = 97, [0x76] = 98, [0x77] = 100, [0x78] = 101, [0x79] = 109, [0x7A] = 103, [0x7B] = 111,
            [0x10] = 56, [0xA0] = 56, [0xA1] = 60, [0x11] = 55, [0xA2] = 55, [0xA3] = 54, [0x12] = 58, [0xA4] = 58, [0xA5] = 61, [0x5B] = 59, [0x5C] = 62,
            [0x60] = 82, [0x61] = 83, [0x62] = 84, [0x63] = 85, [0x64] = 86, [0x65] = 87, [0x66] = 88, [0x67] = 89, [0x68] = 91, [0x69] = 92,
            [0x6A] = 67, [0x6B] = 69, [0x6D] = 78, [0x6E] = 65, [0x6F] = 75,
        };

        public static ushort? KeyCode(int virtualKey) => Codes.TryGetValue(virtualKey, out var code) ? code : null;

        /// <summary>目前按著的修飾鍵（事件要自己帶，系統不會替注入的事件補）</summary>
        public static ulong Flags(IReadOnlyCollection<int> down)
        {
            ulong flags = 0;
            foreach (var key in down)
            {
                flags |= key switch
                {
                    0x10 or 0xA0 or 0xA1 => Shift,
                    0x11 or 0xA2 or 0xA3 => Command,
                    0x12 or 0xA4 or 0xA5 => Option,
                    0x5B or 0x5C => Control,
                    _ => 0,
                };
            }
            return flags;
        }
    }
}
