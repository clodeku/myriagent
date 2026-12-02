using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Myriagent.Remote;
using Myriagent.RemoteDesk;

namespace MyriagentHub.Desk;

/// <summary>
/// 伺服器那台的遠端桌面的 JPEG（GDI+，同桌面的 DeskFrameEncoder）：差異在 Protocol 的 <see cref="DeskFrameDiff"/>，這裡只把一塊壓成 JPEG。
/// 只在擷取執行緒用
/// </summary>
internal sealed class HubDeskJpeg : IDeskJpeg
{
    public static readonly HubDeskJpeg Instance = new();

    private static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public byte[] Encode(byte[] bgra, int width, DeskRect rect, int quality)
    {
        using var bitmap = new Bitmap(rect.W, rect.H, PixelFormat.Format32bppRgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, rect.W, rect.H), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            var stride = width * 4;
            for (var y = 0; y < rect.H; y++)
                Marshal.Copy(bgra, (rect.Y + y) * stride + rect.X * 4, data.Scan0 + y * data.Stride, rect.W * 4);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 10, 95));
        using var stream = new MemoryStream();
        bitmap.Save(stream, JpegCodec, parameters);
        return stream.ToArray();
    }
}
