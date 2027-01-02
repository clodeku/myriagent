using System.Buffers.Binary;
using System.IO.Compression;
using Myriagent.Files;
using Myriagent.Media;
using Xunit;

namespace Myriagent.Mac.Tests;

/// <summary>送給別的裝置的圖（縮圖與螢幕尺寸版）：這台由 ImageIO 做，和 Windows 的 WebImages 同一套規則</summary>
public sealed class ImageTests : IDisposable
{
    private readonly TestFolder temp = new();

    public void Dispose() => temp.Dispose();

    /// <summary>像照片的圖：大塊平滑的變化加一點雜點（PNG 壓不小）；<paramref name="alpha"/> 是每個像素的透明度</summary>
    private static byte[] Photo(int width, int height, Func<int, int, byte>? alpha = null)
    {
        var random = new Random(7);
        var raw = new byte[height * (1 + width * 4)];
        for (int y = 0, i = 0; y < height; y++)
        {
            raw[i++] = 0;
            for (var x = 0; x < width; x++)
            {
                var noise = random.Next(24);
                raw[i++] = (byte)(x * 200 / width + noise);
                raw[i++] = (byte)(y * 200 / height + noise);
                raw[i++] = (byte)((x + y) * 200 / (width + height) + noise);
                raw[i++] = alpha?.Invoke(x, y) ?? 255;
            }
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 6;
        Chunk(png, "IHDR"u8, header);
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw);
        Chunk(png, "IDAT"u8, packed.ToArray());
        Chunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void Chunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        stream.Write(number);
        stream.Write(type);
        stream.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var part in (byte[])[.. type, .. data])
        {
            crc ^= part;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        stream.Write(number);
    }

    [Fact]
    public async Task 縮圖服務做的縮圖換得成JPEG()
    {
        var path = temp.File("photo.png");
        File.WriteAllBytes(path, Photo(2001, 1501));
        using var service = new ThumbnailService();
        var png = (await service.GetAsync(path, 320).WaitAsync(TimeSpan.FromSeconds(30)))!;
        var compact = WebImages.CompactThumb(png);
        TestContext.Current.TestOutputHelper?.WriteLine($"縮圖 {png.Length:N0} → {compact.Length:N0} 位元組");
        Assert.Equal("image/jpeg", MediaViewRules.ContentType(compact));
        Assert.True(compact.Length < png.Length / 2, $"{png.Length} → {compact.Length}");
    }

    [Fact]
    public void 四周一圈淡邊不算透明_中間透明的留PNG()
    {
        var edged = Photo(320, 240, (x, y) => x is 0 or 319 || y is 0 or 239 ? (byte)220 : (byte)255);
        Assert.Equal("image/jpeg", MediaViewRules.ContentType(WebImages.CompactThumb(edged)));
        var clear = Photo(320, 240, (x, y) => x is > 100 and < 200 ? (byte)0 : (byte)255);
        Assert.Equal("image/png", MediaViewRules.ContentType(WebImages.CompactThumb(clear)));
    }

    [Fact]
    public void 螢幕尺寸版的長邊最多1280而且比原檔小很多()
    {
        var original = Photo(2600, 1950);
        var path = temp.File("big.png");
        File.WriteAllBytes(path, original);
        using var stream = File.OpenRead(path);
        var view = WebImages.View(stream, path)!;
        TestContext.Current.TestOutputHelper?.WriteLine($"螢幕尺寸版 {original.Length:N0} → {view.Length:N0} 位元組");
        Assert.Equal("image/jpeg", MediaViewRules.ContentType(view));
        Assert.True(view.Length <= MediaViewRules.MaxBytes && view.Length < original.Length / 3, $"{original.Length} → {view.Length}");
        var shown = temp.File("view.jpg");
        File.WriteAllBytes(shown, view);
        Assert.Equal((1280, 960), Size(shown));
    }

    private static (int Width, int Height) Size(string path)
        => Myriagent.UI.MacNative.ms_image_info(path, out var width, out var height, out _) != 0 ? (width, height) : default;
}
