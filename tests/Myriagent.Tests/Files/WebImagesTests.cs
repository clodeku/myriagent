using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using Myriagent.Files;
using Myriagent.Media;
using Myriagent.Tests.TestSupport;
using Xunit.Abstractions;

namespace Myriagent.Tests.Files;

/// <summary>送給別的裝置的縮圖與對話欄的螢幕尺寸版（<see cref="WebImages"/>）</summary>
public sealed class WebImagesTests(ITestOutputHelper output)
{
    [Fact]
    public void 縮圖是照片類的換成JPEG_有透明的與本來就小的留PNG()
    {
        var photo = Png(Photo(320, 240));
        var compact = WebImages.CompactThumb(photo);
        MediaViewRules.ContentType(compact).Should().Be("image/jpeg");
        compact.Length.Should().BeLessThan(photo.Length / 2);
        Size(compact).Should().Be(new Size(320, 240));

        using var clear = Photo(320, 240);
        clear.SetPixel(5, 5, Color.FromArgb(0, 0, 0, 0));
        var transparent = Png(clear);
        WebImages.CompactThumb(transparent).Should().BeSameAs(transparent, "透明的換成 JPEG 會變黑底");

        using var flat = new Bitmap(320, 180);
        using (var g = Graphics.FromImage(flat))
            g.Clear(Color.SteelBlue);
        var small = Png(flat);
        WebImages.CompactThumb(small).Should().BeSameAs(small);
        WebImages.CompactThumb([1, 2, 3]).Should().Equal(1, 2, 3);
        var broken = photo[..(photo.Length / 2)];
        WebImages.CompactThumb(broken).Should().NotBeNull("解不開的照原樣送");
    }

    /// <summary>真的縮圖服務做出來的：不透明的照片四周不能變成半透明（以前會，於是每一張都被當成有透明、留成很大的 PNG）</summary>
    [Fact]
    public async Task 縮圖服務做的縮圖_照片換得成JPEG_四周是不透明的()
    {
        using var files = new TempDirectory("webthumb");
        var path = files.Combine("photo.png");
        File.WriteAllBytes(path, Png(Photo(2001, 1501)));
        using var service = new ThumbnailService();

        var png = (await service.GetAsync(path, 320).WaitAsync(TimeSpan.FromSeconds(30)))!;
        using (var thumb = Load(png))
        {
            for (var x = 0; x < thumb.Width; x++)
                thumb.GetPixel(x, 0).A.Should().BeGreaterThan(250);
            for (var y = 0; y < thumb.Height; y++)
                thumb.GetPixel(thumb.Width - 1, y).A.Should().BeGreaterThan(250);
        }

        var compact = WebImages.CompactThumb(png);
        output.WriteLine($"縮圖 {png.Length:N0} → {compact.Length:N0} 位元組");
        MediaViewRules.ContentType(compact).Should().Be("image/jpeg");

        // 系統產生的縮圖自己帶著一圈淡邊時也換得成
        using var edged = Load(png);
        for (var x = 0; x < edged.Width; x++)
            edged.SetPixel(x, 0, Color.FromArgb(220, edged.GetPixel(x, 0)));
        MediaViewRules.ContentType(WebImages.CompactThumb(Png(edged))).Should().Be("image/jpeg");
    }

    [Theory]
    [InlineData(2600, 1950, 1280, 960)]
    [InlineData(1500, 3000, 640, 1280)]
    [InlineData(1100, 900, 1100, 900)]
    public void 螢幕尺寸版的長邊最多1280而且比原檔小很多(int width, int height, int expectedWidth, int expectedHeight)
    {
        var original = Png(Photo(width, height));
        var view = View(original)!;
        MediaViewRules.ContentType(view).Should().Be("image/jpeg");
        Size(view).Should().Be(new Size(expectedWidth, expectedHeight));
        ((long)view.Length).Should().BeLessThan(MediaViewRules.MaxBytes).And.BeLessThan(original.Length / 3);
    }

    [Fact]
    public void 照片依EXIF轉正_邊緣不會變成半透明()
    {
        using var photo = Photo(1600, 1200);
        photo.SetPixel(0, 0, Color.Red);
        using (var g = Graphics.FromImage(photo))
            g.FillRectangle(Brushes.Red, 0, 0, 400, 300);   // 左上角紅色
        var orientation = (PropertyItem)RuntimeHelpers.GetUninitializedObject(typeof(PropertyItem));
        (orientation.Id, orientation.Type, orientation.Len, orientation.Value) = (0x0112, (short)3, 2, BitConverter.GetBytes((ushort)6));
        photo.SetPropertyItem(orientation);
        var jpeg = Save(photo, ImageFormat.Jpeg);
        jpeg.Length.Should().BeGreaterThan((int)MediaViewRules.SmallOriginalBytes);

        using var turned = Load(View(jpeg)!);
        turned.Size.Should().Be(new Size(960, 1280), "原圖是橫的、標了要轉 90 度");
        var corner = turned.GetPixel(turned.Width - 20, 20);
        corner.R.Should().BeGreaterThan(200, "左上角轉 90 度之後在右上角");
        corner.G.Should().BeLessThan(60);

        // 有透明判斷的門檻：全不透明的圖縮小之後四周也要是不透明的，否則每張都會被當成透明、留成很大的 PNG
        MediaViewRules.ContentType(View(Png(Photo(3001, 1999)))!).Should().Be("image/jpeg");
    }

    [Fact]
    public void 不必縮的給原檔_不能縮的回null()
    {
        using var flat = new Bitmap(900, 500);
        using (var g = Graphics.FromImage(flat))
            g.Clear(Color.White);
        var small = Png(flat);
        View(small).Should().Equal(small, "本來就很小");

        View("GIF89a-------------"u8.ToArray()).Should().BeNull("動態圖給原檔");
        View([.. "RIFF"u8, 0, 0, 0, 0, .. "WEBPVP8 "u8]).Should().BeNull();
        View([]).Should().BeNull();
        var broken = Png(Photo(1600, 1200));
        View(broken[..(broken.Length / 3)]).Should().Match<byte[]?>(v => v == null || MediaViewRules.ContentType(v) != null, "損壞的不丟例外");
    }

    [Fact]
    public void 動態PNG看得出來()
    {
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        MediaViewRules.CanScale([.. signature, .. "IHDR....acTL....IDAT"u8]).Should().BeFalse();
        MediaViewRules.CanScale([.. signature, .. "IHDR....IDAT...acTL"u8]).Should().BeTrue("影像資料裡剛好有這四個字不算");
        MediaViewRules.CanScale([.. signature, .. "IHDR....IDAT"u8]).Should().BeTrue();
        MediaViewRules.CanScale([0xFF, 0xD8, 0xFF, 0xE0]).Should().BeTrue();
        MediaViewRules.CanScale("<svg"u8).Should().BeFalse();
        MediaViewRules.IsWorthwhile(79, 100).Should().BeTrue();
        MediaViewRules.IsWorthwhile(80, 100).Should().BeFalse();
        MediaViewRules.IsWorthwhile(MediaViewRules.MaxBytes + 1, long.MaxValue / 100).Should().BeFalse();
        MediaViewRules.IsWorthwhile(0, 100).Should().BeFalse();
    }

    /// <summary>真的圖：大小與耗時（唯讀）。<c>MYRIAGENT_VIEW_BENCH=&lt;資料夾&gt;</c>，<c>MYRIAGENT_VIEW_BENCH_OUT</c>＝把結果寫到這裡看</summary>
    [Fact]
    public void 量真的圖片()
    {
        if (Environment.GetEnvironmentVariable("MYRIAGENT_VIEW_BENCH") is not { Length: > 0 } folder || !Directory.Exists(folder))
            return;
        var target = Environment.GetEnvironmentVariable("MYRIAGENT_VIEW_BENCH_OUT");
        long before = 0, after = 0;
        var slowest = 0.0;
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
        {
            using var stream = File.OpenRead(file);
            var clock = Stopwatch.StartNew();
            var view = WebImages.View(stream, file);
            var ms = clock.Elapsed.TotalMilliseconds;
            slowest = Math.Max(slowest, ms);
            count++;
            before += stream.Length;
            after += view?.Length ?? stream.Length;
            output.WriteLine($"{Path.GetFileName(file),-40} {stream.Length / 1024,7} KB → {(view is null ? "原檔" : $"{view.Length / 1024} KB {MediaViewRules.ContentType(view)} {Size(view)}")}，{ms:0} ms");
            if (target is not null && view is not null)
                File.WriteAllBytes(Path.Combine(target, Path.GetFileNameWithoutExtension(file) + (MediaViewRules.ContentType(view) == "image/png" ? ".view.png" : ".view.jpg")), view);
        }
        output.WriteLine($"{count} 張：{before / 1024} KB → {after / 1024} KB（{100.0 * after / Math.Max(1, before):0}%），最慢 {slowest:0} ms");
    }

    private static byte[]? View(byte[] image)
    {
        using var stream = new MemoryStream(image, writable: false);
        return WebImages.View(stream, "x");
    }

    /// <summary>像照片的圖（漸層加雜訊；固定的亂數種子）</summary>
    private static Bitmap Photo(int width, int height)
    {
        using var noise = new Bitmap(width / 4 + 1, height / 4 + 1);
        var random = new Random(7);
        for (var y = 0; y < noise.Height; y++)
        for (var x = 0; x < noise.Width; x++)
            noise.SetPixel(x, y, Color.FromArgb(60 + random.Next(60) + x * 100 / noise.Width, 60 + random.Next(60), 60 + random.Next(60) + y * 100 / noise.Height));
        var bitmap = new Bitmap(width, height);
        using var g = Graphics.FromImage(bitmap);
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        g.DrawImage(noise, new Rectangle(0, 0, width, height), 0, 0, noise.Width, noise.Height, GraphicsUnit.Pixel, attributes);
        return bitmap;
    }

    private static byte[] Png(Bitmap bitmap) => Save(bitmap, ImageFormat.Png);

    private static byte[] Save(Bitmap bitmap, ImageFormat format)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, format);
        return stream.ToArray();
    }

    private static Bitmap Load(byte[] image) => new(new MemoryStream(image));

    private static Size Size(byte[] image)
    {
        using var bitmap = Load(image);
        return bitmap.Size;
    }
}
