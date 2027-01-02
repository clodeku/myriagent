#if !MACOS
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
#endif
using Myriagent.Core;
using Myriagent.Media;

namespace Myriagent.Files;

/// <summary>
/// 送給別的裝置的圖（經伺服器，不是這台自己看的）：縮圖與對話欄的螢幕尺寸版，位元組盡量少（2027-01-02）。
/// 以前縮圖一律是 PNG，照片類的一張約 100 KB，同樣大小的 JPEG 約 18 KB；對話欄直接要原檔，一張平均 1.2 MB、顯示出來只有幾百像素寬。
/// 有透明的與 PNG 本來就很小的（介面截圖、圖表）留 PNG，其他用 JPEG，兩種都做出來時取小的。任何執行緒都可以呼叫
/// </summary>
internal static partial class WebImages
{
    /// <summary>縮圖的 PNG 不超過這麼多就不換成 JPEG</summary>
    private const int KeepThumbPng = 24 * 1024;

    private const int ThumbQuality = 85;

    /// <summary>螢幕尺寸版的 PNG 不超過這麼多就用 PNG（介面截圖的字比 JPEG 清楚）</summary>
    private const int KeepViewPng = 300 * 1024;

    private const int ViewQuality = 88;

    /// <summary>縮圖（<see cref="ThumbnailService"/> 的 PNG）換成比較小的那一種；換不了就照原樣</summary>
    public static byte[] CompactThumb(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (png.Length <= KeepThumbPng || MediaViewRules.ContentType(png) is null)
            return png;
        try
        {
            return Recode(png, KeepThumbPng, ThumbQuality) is { Length: > 0 } smaller && smaller.Length < png.Length ? smaller : png;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn($"縮圖換成 JPEG 失敗，照原樣送：{ex.Message}");
            return png;
        }
    }

    /// <summary>
    /// 對話欄的螢幕尺寸版：PNG 或 JPEG、不超過 <see cref="MediaViewRules.MaxBytes"/>；null＝做不出來或不值得而原檔又太大（呼叫端回 413，要的一方改要原檔）。
    /// <paramref name="stream"/> 是守門員開好的檔（不關它），<paramref name="path"/> 是同一個檔的最終路徑
    /// </summary>
    public static byte[]? View(Stream stream, string path)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var length = stream.Length;
        var head = new byte[(int)Math.Min(length, 64 * 1024)];
        stream.Position = 0;
        stream.ReadExactly(head);
        if (!MediaViewRules.CanScale(head))
            return null;
        byte[]? scaled = null;
        if (length > MediaViewRules.SmallOriginalBytes)
        {
            try
            {
                stream.Position = 0;
                scaled = Scale(stream, path, MediaViewRules.MaxSide, KeepViewPng, ViewQuality);
            }
            catch (Exception ex)
            {
                // 解不開、配不出點陣圖（GDI+ 都丟 ArgumentException、ExternalException、OutOfMemoryException）：給原檔，看得到多少由瀏覽器決定
                Log.Warn($"做不出螢幕尺寸版，改給原檔 {path}：{ex.Message}");
                return null;
            }

            if (scaled is null)
                return null;
        }

        if (scaled is not null && MediaViewRules.IsWorthwhile(scaled.LongLength, length))
            return scaled;
        if (length > MediaViewRules.MaxBytes)
            return null;
        var original = new byte[length];
        stream.Position = 0;
        stream.ReadExactly(original);
        return original;
    }

#if !MACOS
    private const int EdgePixels = 2;

    private static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static byte[]? Recode(byte[] image, int keepPng, int quality)
    {
        using var stream = new MemoryStream(image, writable: false);
        using var source = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
        using var bitmap = Draw(source, source.Width, source.Height);
        return Encode(bitmap, keepPng, quality);
    }

    private static byte[]? Scale(Stream stream, string path, int maxSide, int keepPng, int quality)
    {
        // useEmbeddedColorManagement：有色彩描述檔的（手機拍的、廣色域的）畫的時候換成 sRGB，輸出不必帶描述檔
        using var source = Image.FromStream(stream, useEmbeddedColorManagement: true, validateImageData: false);
        if ((long)source.Width * source.Height > MediaViewRules.MaxPixels || (source.Flags & (int)(ImageFlags.ColorSpaceCmyk | ImageFlags.ColorSpaceYcck)) != 0)
            return null;
        var (width, height) = Agents.AgentAttachmentRules.FitWithin(source.Width, source.Height, maxSide);
        using var bitmap = Draw(source, width, height);
        // 縮小之後才轉正（縮小前轉整張原圖要再配一份幾十 MB 的點陣圖）
        Agents.AgentAttachmentProcessor.ApplyExifOrientation(bitmap, Agents.AgentAttachmentProcessor.GetExifOrientation(source));
        // 本來就是 JPEG 的沒有透明、也不會比較適合 PNG：省掉一次 PNG 編碼
        return source.RawFormat.Equals(ImageFormat.Jpeg) ? EncodeJpeg(bitmap, quality) : Encode(bitmap, keepPng, quality);
    }

    private static Bitmap Draw(Image source, int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.CompositingMode = CompositingMode.SourceCopy;
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        // 邊緣取樣到圖外面時用鏡射的像素：不然四周一圈會變成半透明
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        graphics.DrawImage(source, new Rectangle(0, 0, width, height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
        return bitmap;
    }

    private static byte[] Encode(Bitmap bitmap, int keepPng, int quality)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        var png = stream.ToArray();
        if (png.Length <= keepPng || HasTransparency(bitmap))
            return png;
        var jpeg = EncodeJpeg(bitmap, quality);
        return jpeg.Length < png.Length ? jpeg : png;
    }

    private static byte[] EncodeJpeg(Bitmap bitmap, int quality)
    {
        using var stream = new MemoryStream();
        using var parameters = new EncoderParameters(1);
        using var parameter = new EncoderParameter(Encoder.Quality, (long)quality);
        parameters.Param[0] = parameter;
        bitmap.Save(stream, JpegCodec, parameters);
        return stream.ToArray();
    }

    /// <summary>
    /// 有看得出來的透明（縮放的誤差會讓不透明的變成 254、253，不算）。最外面 <see cref="EdgePixels"/> 圈不看：縮圖的來源（系統產生的、
    /// 之前存下來的）四周常有一圈淡淡的半透明，算進來的話每一張照片都會被當成有透明、留成很大的 PNG
    /// </summary>
    private static bool HasTransparency(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new int[bitmap.Width];
            // 很窄的圖沒有「裡面」：整張都看
            var edge = Math.Min(bitmap.Width, bitmap.Height) > EdgePixels * 4 ? EdgePixels : 0;
            for (var y = edge; y < bitmap.Height - edge; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                for (var x = edge; x < row.Length - edge; x++)
                {
                    if ((uint)row[x] >> 24 < 250)
                        return true;
                }
            }

            return false;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
#endif
}
