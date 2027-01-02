using System.Text;
using Myriagent.Hub;
using Myriagent.Remote;
using Myriagent.RemoteExec;
using Myriagent.Sync;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// myriagent-remote 的 push、pull 傳很多個檔（2027-01-02 起分組、同時進行；以前一個存好才傳下一個，200 個 20 KB 的檔要六分多鐘）：
/// 假的同步當那台電腦——收 devicePut、以電腦狀態回報存好，給 deviceTree／deviceFetchMany
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubCliFilesTests
{
    private static readonly string OwnDevice = "d_" + new string('A', 26);

    private static readonly string OtherDevice = "d_" + new string('B', 26);

    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly RemoteExecDirectory Directory1 = new(true, true, OwnDevice,
    [
        new RemoteExecDevice(OwnDevice, "這台", null, Self: true, Online: true, Revoked: false, SupportsExec: true, "Control", true),
        new RemoteExecDevice(OtherDevice, "那台", null, Self: false, Online: true, Revoked: false, SupportsExec: true, "Control", true),
    ]);

    private static RemoteExecPipeRequest Request(string op, string to, params string[] paths) => new(op, "c", "t", "那台", null, null, null, null) { Paths = paths, To = to };

    /// <summary>記同時進行的最多幾個</summary>
    private sealed class Gauge
    {
        private int now;

        public int Max { get; private set; }

        public IDisposable Enter()
        {
            lock (this)
                Max = Math.Max(Max, ++now);
            return new Exit(this);
        }

        private sealed class Exit(Gauge owner) : IDisposable
        {
            public void Dispose()
            {
                lock (owner)
                    owner.now--;
            }
        }
    }

    private sealed class SlowUploader : IPeerUploader
    {
        public Gauge Active { get; } = new();

        public List<string> Paths { get; } = [];

        public async Task<PeerUploadResult> UploadAsync(string uploadId, string path, CancellationToken ct)
        {
            using var active = Active.Enter();
            lock (Paths)
                Paths.Add(path);
            await Task.Delay(5, ct);
            return new PeerUploadResult(201, $$"""{"uploadId":"{{uploadId}}","sha256":"{{Sha}}","size":{{new FileInfo(path).Length}}}""");
        }
    }

    /// <summary>那台電腦：devicePut 收下之後慢慢存好、以電腦狀態回報（最多列 <see cref="DeviceStatsRules.MaxXfers"/> 筆，同真的）</summary>
    private sealed class OtherPc(HubHarness h) : IPeerCommandSink
    {
        private readonly DeviceXferBoard board = new(measure: _ => 0);

        private long seq;

        private int saving;

        /// <summary>收下、還沒存好的檔最多同時幾個</summary>
        public int MaxSaving { get; private set; }

        public string? DeviceId => OwnDevice;

        public List<JObject> Puts { get; } = [];

        /// <summary>不收的原因（null＝收）</summary>
        public Func<JObject, string?> Refuse { get; set; } = _ => null;

        public void SubmitPeerCommand(string commandId, JObject cmd)
        {
            var name = cmd.Value<string>("cmd");
            if (name != RemoteCommandCatalog.DevicePut)
            {
                foreach (var reply in Replies(cmd))
                    Reply(commandId, reply);
                return;
            }

            lock (Puts)
                Puts.Add(cmd);
            var uploads = ((JArray)cmd["uploads"]!).OfType<JObject>().ToList();
            if (Refuse(cmd) is { } why)
            {
                Reply(commandId, new JObject { ["type"] = "commandResult", ["state"] = "rejected", ["code"] = "conflict", ["message"] = why });
                return;
            }

            lock (Puts)
                MaxSaving = Math.Max(MaxSaving, saving += uploads.Count);
            foreach (var u in uploads)
                board.Queue(u.Value<string>("uploadId")!, u.Value<string>("name")!, u.Value<long>("size"), "part");
            Reply(commandId, new JObject { ["type"] = "commandResult", ["state"] = "done" });
            _ = Task.Run(async () =>
            {
                foreach (var u in uploads)
                {
                    await Task.Delay(5);
                    board.Saved(u.Value<string>("uploadId")!, u.Value<string>("name")!);
                    lock (Puts)
                        saving--;
                    Publish();
                }
            });
        }

        public List<JObject> TreeFiles { get; } = [];

        private IEnumerable<JObject> Replies(JObject cmd)
        {
            var rid = cmd.Value<string>("requestId");
            switch (cmd.Value<string>("cmd"))
            {
                case RemoteCommandCatalog.DeviceFetch:
                    yield return new JObject { ["type"] = "fileRef", ["requestId"] = rid, ["conversationId"] = null, ["url"] = null, ["name"] = null, ["size"] = 0, ["error"] = "不是檔案" };
                    break;
                case RemoteCommandCatalog.DeviceTree:
                    yield return new JObject { ["type"] = "fileTree", ["requestId"] = rid, ["root"] = @"D:\\相簿", ["name"] = "相簿", ["files"] = new JArray(TreeFiles), ["truncated"] = false };
                    break;
                case RemoteCommandCatalog.DeviceFetchMany:
                    var n = 0;
                    yield return new JObject
                    {
                        ["type"] = "fileRefs", ["requestId"] = rid,
                        ["refs"] = new JArray(JArray.Parse(cmd.Value<string>("pathsJson")!).Select(p => new JObject
                        {
                            ["path"] = (string)p!, ["name"] = ((string)p!).Split('\\')[^1], ["size"] = 3,
                            ["url"] = "/f/" + OtherDevice + "-" + "0123456789ABCDEFGHJKMNPQ" + (n / 10) + (n++ % 10),
                        })),
                    };
                    break;
            }
        }

        private void Reply(string commandId, JObject message) => h.Ui.Post(() => h.Hub.OnPeerReply(commandId, message));

        private void Publish()
        {
            var stats = new DeviceStats(1, 1, 2, [], 0, 0, Cores: 1) { Xfers = board.Snapshot() };
            var n = Interlocked.Increment(ref seq);
            h.Ui.Post(() => h.Hub.OnRemoteStats([new DeviceStatsEntry(OtherDevice, n, 0, stats)], null));
        }
    }

    private static (OtherPc Pc, SlowUploader Uploader) Pair(HubHarness h)
    {
        var pc = new OtherPc(h);
        var uploader = new SlowUploader();
        h.Hub.PeerUploaderForTest = uploader;
        h.Ui.Invoke(() =>
        {
            h.Hub.AttachPeerSink(pc);
            h.Hub.PeerLive = true;
        });
        return (pc, uploader);
    }

    private static string[] WriteMany(TempDirectory temp, string folder, int count)
        => Enumerable.Range(0, count).Select(i => temp.WriteFile(Path.Combine(folder, $"f{i:00}.txt"), new string('x', i + 1))).ToArray();

    [Fact]
    public async Task push很多小檔_分組同時傳_結果照檔案的順序_那台的清單不會擠掉還沒確認的()
    {
        using var h = new HubHarness();
        using var temp = new TempDirectory("cli-push");
        var (pc, uploader) = Pair(h);
        WriteMany(temp, "相簿", 70);
        var said = new List<string>();

        var result = await h.Hub.HandleFilesCli("c", Request(RemoteExecPipeRules.OpPush, @"D:\\收件", Path.Combine(temp.Root, "相簿")), Directory1, s =>
        {
            lock (said)
                said.Add(s);
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        result.Value<bool>("ok").Should().BeTrue(result.ToString());
        var items = ((JArray)result["items"]!).OfType<JObject>().ToList();
        items.Select(i => i.Value<string>("saved")).Should().Equal(Enumerable.Range(0, 70).Select(i => $@"D:\\收件\相簿\f{i:00}.txt"));
        items.Should().OnlyContain(i => i.Value<string>("error") == null);
        pc.Puts[0]["uploads"]!.Count().Should().Be(1, "先一個，看那台收不收");
        pc.Puts.Skip(1).Sum(p => p["uploads"]!.Count()).Should().Be(69);
        pc.Puts.Should().HaveCount(1 + 9, "其餘 8 個一組");
        pc.Puts.Should().OnlyContain(p => p.Value<string>("subfolder") == "相簿");
        uploader.Active.Max.Should().BeInRange(2, CliFileRules.PushUploads);
        said.Should().HaveCountLessThan(8, "進度不必每個檔一行");
    }

    [Fact]
    public async Task 兩個對話同時push到同一台_合計還沒確認的也列得下()
    {
        using var h = new HubHarness();
        using var temp = new TempDirectory("cli-push");
        var (pc, _) = Pair(h);
        WriteMany(temp, "a", 60);
        WriteMany(temp, "b", 60);

        var results = await Task.WhenAll(new[] { "a", "b" }.Select(folder => h.Hub.HandleFilesCli("c",
            Request(RemoteExecPipeRules.OpPush, @"D:\\收件", Path.Combine(temp.Root, folder)), Directory1, _ => { }, CancellationToken.None))).WaitAsync(TimeSpan.FromSeconds(60));

        results.Should().OnlyContain(r => r.Value<bool>("ok"), "存好了的不會還沒看到就被擠掉");
        results.Should().OnlyContain(r => r["items"]!.Count() == 60);
        pc.MaxSaving.Should().BeInRange(CliFileRules.PushGroupFiles, CliFileRules.PushUnconfirmedGroups * CliFileRules.PushGroupFiles);
    }

    [Fact]
    public async Task push_那台不收_只試兩個就停_其餘不上傳()
    {
        using var h = new HubHarness();
        using var temp = new TempDirectory("cli-push");
        var (pc, uploader) = Pair(h);
        pc.Refuse = _ => "這個資料夾不存在或讀不到";
        WriteMany(temp, "相簿", 30);

        var result = await h.Hub.HandleFilesCli("c", Request(RemoteExecPipeRules.OpPush, @"D:\\沒有", Path.Combine(temp.Root, "相簿")), Directory1, _ => { }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60));

        result.Value<bool>("ok").Should().BeFalse();
        uploader.Paths.Should().HaveCount(2);
        pc.Puts.Should().HaveCount(2);
        var items = ((JArray)result["items"]!).OfType<JObject>().ToList();
        items.Should().HaveCount(3);
        items[2].Value<string>("source").Should().Contain("其餘 28 個檔");
        items[2].Value<string>("error").Should().Contain("沒有傳").And.Contain("這個資料夾不存在或讀不到");
    }

    [Fact]
    public async Task push_途中被拒的那一組照實回報_其他的照傳()
    {
        using var h = new HubHarness();
        using var temp = new TempDirectory("cli-push");
        var (pc, _) = Pair(h);
        WriteMany(temp, "a", 3);
        WriteMany(temp, "b", 1);
        WriteMany(temp, "c", 3);
        pc.Refuse = cmd => cmd.Value<string>("subfolder")!.EndsWith("\\b", StringComparison.Ordinal) ? "不能存進這個資料夾" : null;

        var result = await h.Hub.HandleFilesCli("c", Request(RemoteExecPipeRules.OpPush, @"D:\\收件", temp.Root), Directory1, _ => { }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60));

        var items = ((JArray)result["items"]!).OfType<JObject>().ToList();
        items.Should().HaveCount(7);
        items.Where(i => i.Value<string>("error") != null).Should().ContainSingle().Which.Value<string>("error").Should().Be("不能存進這個資料夾");
        items.Count(i => i.Value<string>("saved") != null).Should().Be(6);
    }

    /// <summary>每個檔慢慢寫的下載來源：記同時幾個</summary>
    private sealed class SlowFiles : IPeerFileSource
    {
        public Gauge Active { get; } = new();

        public Task<PeerFile?> FetchFileAsync(string key, CancellationToken ct) => Task.FromResult<PeerFile?>(null);

        public async Task<PeerDownload?> DownloadAsync(string key, Stream target, Action<long, long>? progress, CancellationToken ct, PeerDownloadCursor? cursor = null)
        {
            using var active = Active.Enter();
            await Task.Delay(20, ct);
            await target.WriteAsync(Encoding.UTF8.GetBytes(key[^2..] + "!"), ct);
            return new PeerDownload(null, 3);
        }
    }

    [Fact]
    public async Task pull整個資料夾_幾個同時下載_結果照清單的順序()
    {
        using var h = new HubHarness();
        using var temp = new TempDirectory("cli-pull");
        var (pc, _) = Pair(h);
        var files = new SlowFiles();
        h.Hub.PeerFileSourceForTest = files;
        for (var i = 0; i < 40; i++)
            pc.TreeFiles.Add(new JObject { ["path"] = (i % 2 == 0 ? "" : "子\\") + $"f{i:00}.txt", ["size"] = 3 });

        var result = await h.Hub.HandleFilesCli("c", Request(RemoteExecPipeRules.OpPull, temp.Root, @"D:\\相簿"), Directory1, _ => { }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60));

        result.Value<bool>("ok").Should().BeTrue(result.ToString());
        var items = ((JArray)result["items"]!).OfType<JObject>().ToList();
        items.Select(i => i.Value<string>("source")!.Split('\\')[^1]).Should().Equal(Enumerable.Range(0, 40).Select(i => $"f{i:00}.txt"));
        for (var i = 0; i < 40; i++)
            File.ReadAllText(Path.Combine(temp.Root, "相簿", i % 2 == 0 ? "" : "子", $"f{i:00}.txt")).Should().Be($"{i:00}!", "沒有寫到別的檔");
        files.Active.Max.Should().BeInRange(2, CliFileRules.PullDownloads);
    }
}
