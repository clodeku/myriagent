using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Myriagent.Sync;
using Myriagent.Update;

namespace Myriagent.Tests.Update;

/// <summary>公開發佈（GitHub Releases）的更新來源：最新版看轉到哪裡、下載只跟著走得過去的轉址、續傳、和自己的伺服器一起看時取比較新的</summary>
public sealed class PublicReleaseSourceTests
{
    private const string Repo = "owner/app";
    private const string New = "0.2.170-1a2b3c4";

    [Theory]
    [InlineData("clodeku/myriagent", true)]
    [InlineData("a/b.c_d-e", true)]
    [InlineData("a", false)]
    [InlineData("a/b/c", false)]
    [InlineData("a/b ", false)]
    [InlineData("a/b\n", false)]
    [InlineData("-a/b", false)]
    [InlineData("https://github.com/a/b", false)]
    [InlineData(null, false)]
    public void 專案名稱的格式(string? text, bool ok) => PublicReleaseRules.IsRepository(text).Should().Be(ok);

    [Theory]
    [InlineData("https://github.com/owner/app/releases/tag/v0.2.170-1a2b3c4", New)]
    [InlineData("/owner/app/releases/tag/v0.2.170-1a2b3c4", New)]
    [InlineData("https://github.com/owner/app/releases", null)]                          // 還沒有任何發佈
    [InlineData("https://github.com/owner/app/releases/tag/v0.2.170", null)]              // 不是我們的標籤
    [InlineData("https://github.com/other/app/releases/tag/v0.2.170-1a2b3c4", null)]
    [InlineData("https://evil.example/owner/app/releases/tag/v0.2.170-1a2b3c4", null)]
    public void 最新版看轉到哪裡(string location, string? expected)
        => PublicReleaseRules.ReleaseOf(new Uri(location, UriKind.RelativeOrAbsolute), PublicReleaseFeed.GitHub, Repo).Should().Be(expected);

    [Theory]
    [InlineData("https://release-assets.githubusercontent.com/x?sig=1", true)]
    [InlineData("https://github.com/owner/app/releases/download/v1/x", true)]
    [InlineData("http://release-assets.githubusercontent.com/x", false)]
    [InlineData("https://githubusercontent.com.evil.example/x", false)]
    [InlineData("http://github.com/x", false)]
    [InlineData("file:///etc/passwd", false)]
    public void 下載只跟著走得過去的轉址(string target, bool ok) => PublicReleaseRules.CanFollow(new Uri(target), PublicReleaseFeed.GitHub).Should().Be(ok);

    [Fact]
    public async Task 查最新版與讀清單()
    {
        var web = new FakeWeb();
        web.Redirect("/owner/app/releases/latest", $"https://github.com/owner/app/releases/tag/v{New}");
        web.Asset(New, "myriagent-0.2.170-1a2b3c4.manifest.json", "清單"u8.ToArray());
        web.Asset(New, "myriagent-0.2.170-1a2b3c4.manifest.sig", "{}"u8.ToArray());
        web.Asset(New, "myriagenthub-0.2.170-1a2b3c4-osx-arm64.manifest.json", "hub"u8.ToArray());
        web.Asset(New, "myriagenthub-0.2.170-1a2b3c4-osx-arm64.manifest.sig", "{}"u8.ToArray());
        var feed = web.Feed();

        (await feed.GetLatestReleaseAsync(default)).Should().Be(New);
        var desktop = await feed.GetPackageAsync(New, ReleaseProduct.Desktop, null, default);
        Encoding.UTF8.GetString(desktop!.ManifestBytes).Should().Be("清單");
        Encoding.UTF8.GetString((await feed.GetPackageAsync(New, ReleaseProduct.Hub, ReleasePlatforms.Mac, default))!.ManifestBytes).Should().Be("hub");
        (await feed.GetPackageAsync(New, ReleaseProduct.Desktop, ReleasePlatforms.Mac, default)).Should().BeNull("那一版沒有這個平台的套件");
        web.Requests.Should().OnlyContain(r => r.Headers.UserAgent.ToString() == "Myriagent-Updater/1.0" && !r.Headers.Contains("Cookie") && r.Headers.Authorization == null);
    }

    [Fact]
    public async Task 還沒有任何發佈_忙線_連不上()
    {
        var web = new FakeWeb();
        web.Redirect("/owner/app/releases/latest", "https://github.com/owner/app/releases");
        (await web.Feed().GetLatestReleaseAsync(default)).Should().BeNull();

        web = new FakeWeb();
        web.On("/owner/app/releases/latest", _ =>
        {
            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
            return busy;
        });
        (await web.Feed().Invoking(f => f.GetLatestReleaseAsync(default)).Should().ThrowAsync<PublicReleaseUnavailableException>()).Which.RetryAfter.Should().Be(TimeSpan.FromSeconds(90));

        web = new FakeWeb();
        web.On("/owner/app/releases/latest", _ => throw new HttpRequestException("DNS"));
        await web.Feed().Invoking(f => f.GetLatestReleaseAsync(default)).Should().ThrowAsync<PublicReleaseUnavailableException>().WithMessage("*DNS*");
    }

    [Fact]
    public async Task 下載_續傳_已經完整_接不上_太大的清單()
    {
        var zip = Enumerable.Range(0, 200_000).Select(i => (byte)i).ToArray();
        var web = new FakeWeb();
        web.Asset(New, "myriagent-0.2.170-1a2b3c4.zip", zip);
        web.Asset(New, "myriagent-0.2.170-1a2b3c4.manifest.json", new byte[ReleaseManifestRules.MaxManifestBytes + 1]);
        var file = Path.Combine(Path.GetTempPath(), "myriagent-public-" + Guid.NewGuid().ToString("N"));
        try
        {
            long last = 0;
            var progress = new SyncProgress(v => last = v);
            await web.Feed().DownloadZipAsync(New, ReleaseProduct.Desktop, null, file, progress, default);
            (await File.ReadAllBytesAsync(file)).Should().Equal(zip);
            last.Should().Be(zip.Length);

            await File.WriteAllBytesAsync(file, zip[..70_000]);
            web.Requests.Clear();
            await web.Feed().DownloadZipAsync(New, ReleaseProduct.Desktop, null, file, progress, default);
            (await File.ReadAllBytesAsync(file)).Should().Equal(zip);
            web.Requests.Should().OnlyContain(r => r.Headers.Range!.ToString() == "bytes=70000-", "轉址之後照樣帶著續傳的位置");

            last = 0;
            await web.Feed().DownloadZipAsync(New, ReleaseProduct.Desktop, null, file, progress, default);
            last.Should().Be(zip.Length, "上次已經下載完整：不重抓");

            await File.WriteAllBytesAsync(file, new byte[zip.Length + 5]);
            await web.Feed().Invoking(f => f.DownloadZipAsync(New, ReleaseProduct.Desktop, null, file, null, default)).Should().ThrowAsync<InvalidDataException>();
        }
        finally
        {
            File.Delete(file);
        }
        await web.Feed().Invoking(f => f.GetPackageAsync(New, ReleaseProduct.Desktop, null, default)).Should().ThrowAsync<InvalidDataException>("不把過大的內容讀進記憶體");
    }

    [Fact]
    public async Task 被轉到不認得的主機就不下載()
    {
        var web = new FakeWeb();
        web.Redirect($"/owner/app/releases/download/v{New}/myriagent-{New}.manifest.json", "https://evil.example/x");
        await web.Feed().Invoking(f => f.GetPackageAsync(New, ReleaseProduct.Desktop, null, default)).Should().ThrowAsync<PublicReleaseUnavailableException>().WithMessage("*evil.example*");
    }

    [Fact]
    public async Task 兩個來源取比較新的_下載向提供的那一個要()
    {
        var hub = new FakeSource("hub") { Offer = Offer("0.2.150-aaaaaaa") };
        var web = new FakeSource("web") { Offer = Offer(New) };
        var combined = new CombinedReleaseSource(hub, web);
        var offer = await combined.GetLatestAsync(default);
        offer!.Release.Should().Be(New);
        await combined.DownloadZipAsync(offer, "x", "y", null, default);
        (hub.Downloads, web.Downloads).Should().Be((0, 1));

        hub.Offer = Offer("0.2.180-bbbbbbb");
        offer = await combined.GetLatestAsync(default);
        offer!.Release.Should().Be("0.2.180-bbbbbbb");
        await combined.DownloadZipAsync(offer, "x", "y", null, default);
        hub.Downloads.Should().Be(1);
    }

    [Fact]
    public async Task 一個來源拿不到不影響另一個_全部拿不到才算失敗()
    {
        var offline = new ReleaseSourceUnavailableException("沒有連上伺服器", offline: true);
        var hub = new FakeSource("hub") { Error = offline };
        var web = new FakeSource("web") { Offer = Offer(New) };
        (await new CombinedReleaseSource(hub, web).GetLatestAsync(default))!.Release.Should().Be(New);

        web.Offer = null;
        (await new CombinedReleaseSource(hub, web).GetLatestAsync(default)).Should().BeNull("GitHub 有回答：沒有新版，不是失敗");

        web.Error = new ReleaseSourceUnavailableException("GitHub 回 HTTP 503", TimeSpan.FromMinutes(5));
        (await new CombinedReleaseSource(hub, web).Invoking(s => s.GetLatestAsync(default)).Should().ThrowAsync<ReleaseSourceUnavailableException>())
            .Which.RetryAfter.Should().Be(TimeSpan.FromMinutes(5), "真的出錯的原因優先於「還沒連上」");
        web.Error = offline;
        (await new CombinedReleaseSource(hub, web).Invoking(s => s.GetLatestAsync(default)).Should().ThrowAsync<ReleaseSourceUnavailableException>()).Which.Offline.Should().BeTrue();
    }

    [Fact]
    public void 一般建置沒有公開發佈的來源_有的話不必配對也自動更新()
    {
        PublicReleaseSource.Repository.Should().BeNull("自己從原始碼建的不能被換成別人發佈的版本");
        PublicReleaseSource.Create().Should().BeNull();
        PublicReleaseSource.ParseRepository("x y").Should().BeNull();
        InstallLayoutRules.Evaluate(true, true, true, paired: false, hasTestSource: false, e2e: false, hasPublicSource: true).Should().Be(UpdateBlockReason.None);
        InstallLayoutRules.Evaluate(true, true, false, paired: false, hasTestSource: false, e2e: false, hasPublicSource: true).Should().Be(UpdateBlockReason.Disabled);
        InstallLayoutRules.Evaluate(false, true, true, paired: false, hasTestSource: false, e2e: false, hasPublicSource: true).Should().Be(UpdateBlockReason.NotManaged);
    }

    private static ReleaseOffer Offer(string release) => new(release, [1], "{}");

    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private sealed class FakeSource(string name) : IAppReleaseSource
    {
        public ReleaseOffer? Offer;
        public Exception? Error;
        public int Downloads;

        public string Name => name;

        public Task<ReleaseOffer?> GetLatestAsync(CancellationToken ct) => Error is null ? Task.FromResult(Offer) : Task.FromException<ReleaseOffer?>(Error);

        public Task DownloadZipAsync(ReleaseOffer offer, string zipName, string destination, IProgress<long>? progress, CancellationToken ct)
        {
            Downloads++;
            return Task.CompletedTask;
        }
    }

    /// <summary>假的 GitHub：發佈的檔案先轉到放檔案的主機，那裡支援 Range</summary>
    private sealed class FakeWeb : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> routes = new(StringComparer.Ordinal);

        public List<HttpRequestMessage> Requests { get; } = [];

        public PublicReleaseFeed Feed()
        {
            var client = new HttpClient(this, disposeHandler: false);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Myriagent-Updater/1.0");
            return new PublicReleaseFeed(client, Repo);
        }

        public void On(string path, Func<HttpRequestMessage, HttpResponseMessage> reply) => routes[path] = reply;

        public void Redirect(string path, string location) => On(path, _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return response;
        });

        public void Asset(string release, string name, byte[] content)
        {
            Redirect($"/owner/app/releases/download/v{release}/{name}", $"https://release-assets.githubusercontent.com/{name}?sig=1");
            On("/" + name, request =>
            {
                var from = request.Headers.Range?.Ranges.Single().From ?? 0;
                if (from >= content.Length && from > 0)
                {
                    var refused = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
                    refused.Content.Headers.ContentRange = new ContentRangeHeaderValue(content.Length);
                    return refused;
                }
                var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new ByteArrayContent(content[(int)from..]) };
                if (from > 0)
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, content.Length - 1, content.Length);
                return response;
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(routes.TryGetValue(request.RequestUri!.AbsolutePath, out var reply) ? reply(request) : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
