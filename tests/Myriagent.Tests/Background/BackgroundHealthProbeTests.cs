using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Myriagent.Background;
using Myriagent.Hub;
using Xunit.Abstractions;

namespace Myriagent.Tests.Background;

/// <summary>
/// 背景工作健檢的探針（BackgroundHealthProbe）：假的程序表與生命跡象驗流程（已結束的程序、連接埠算誰的），
/// 真的 Win32（NativeProcessVitals、NativeProcessSnapshot）只讀自己開的程序與自己監聽的連接埠
/// </summary>
public sealed class BackgroundHealthProbeTests(ITestOutputHelper output)
{
    private const string Conv = "conv1";
    private static readonly long T0 = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();

    private static long At(double seconds) => T0 + (long)(seconds * TimeSpan.TicksPerSecond);

    private sealed class FakeSnapshots(params ProcessRow[] rows) : IProcessSnapshotSource
    {
        public List<ProcessRow> Rows { get; } = [.. rows];

        public int Calls { get; private set; }

        public IReadOnlyList<ProcessRow> Snapshot()
        {
            Calls++;
            return Rows.ToList();
        }
    }

    private sealed class FakeVitals : IProcessVitals
    {
        public Dictionary<int, ulong?> Used { get; } = [];

        public Dictionary<int, IReadOnlyList<int>> Ports { get; } = [];

        public int PortReads { get; private set; }

        public ulong? Cycles(int pid, long createdAt) => Used.TryGetValue(pid, out var used) ? used : 1000UL;

        public IReadOnlyDictionary<int, IReadOnlyList<int>> ListeningPorts()
        {
            PortReads++;
            return Ports;
        }
    }

    private static ProcessRow Row(int pid, int parent, double at, string name, string? commandLine) => new(pid, parent, At(at), name, Conv, true, commandLine);

    [Fact]
    public void 對到程序_讀用量與連接埠_瀏覽器的連接埠不算()
    {
        var pwsh = Row(200, 100, 1, "pwsh.exe", "pwsh -Command \"node preview-server.mjs\"");
        var node = Row(201, 200, 2, "node.exe", "node preview-server.mjs");
        var chrome = Row(202, 201, 3, "chrome.exe", "chrome --remote-debugging-port=9222");
        var loose = Row(300, 999, 30, "ffmpeg.exe", "ffmpeg -i a b");
        var vitals = new FakeVitals { Used = { [200] = 5, [201] = 70_000_000 }, Ports = { [201] = [18736], [202] = [9222], [300] = [8080], [777] = [80] } };
        var probe = new BackgroundHealthProbe(new FakeSnapshots(pwsh, node, chrome, loose), vitals);

        var result = probe.Sample([new HealthTarget(Conv, 100, [new HealthWorkTarget("w1", "node preview-server.mjs", At(0), null, []), new HealthWorkTarget("agent", null, At(0), null, [])])]);

        var reading = result[Conv][0];
        reading.Id.Should().Be("w1");
        reading.Root.Should().Be(new HealthStamp(200, At(1)));
        reading.RootName.Should().Be("pwsh.exe");
        reading.Firm.Should().BeTrue();
        reading.Alive.Should().Equal(new HealthProcess(200, At(1), 5), new HealthProcess(201, At(2), 70_000_000), new HealthProcess(202, At(3), 1000));
        reading.Ports.Should().Equal([18736], "瀏覽器的除錯埠不算；歸不到的程序的也不算");
        reading.Loose.Should().Equal(new HealthProcess(300, At(30), 1000));
        result[Conv][1].Should().BeEquivalentTo(new HealthReading("agent", null, null, [], [], []));
        vitals.PortReads.Should().Be(1, "一次取樣只讀一次連接埠表");
    }

    [Fact]
    public void 上次對到的程序已經結束_還在程序表裡也當成不在()
    {
        var pwsh = Row(200, 100, 1, "pwsh.exe", "pwsh -Command \"node build.mjs --all\"");
        var node = Row(201, 200, 2, "node.exe", "node build.mjs --all");
        var vitals = new FakeVitals { Used = { [200] = null, [201] = null } };
        var probe = new BackgroundHealthProbe(new FakeSnapshots(pwsh, node), vitals);
        var before = new HealthWorkTarget("w1", "node build.mjs --all", At(0), new HealthStamp(200, At(1)), [new HealthStamp(200, At(1)), new HealthStamp(201, At(2))], Firm: true);

        var reading = probe.Sample([new HealthTarget(Conv, 100, [before])])[Conv][0];

        reading.Root.Should().Be(new HealthStamp(200, At(1)));
        reading.Alive.Should().BeEmpty();
        reading.Loose.Should().BeEmpty();
        reading.Firm.Should().BeTrue();
        vitals.PortReads.Should().Be(0, "沒有還在跑的程序：不讀連接埠表");
        BackgroundHealthRules.Advance(null, reading, DateTime.Now).State.Should().Be(BackgroundHealthState.Gone);
    }

    [Fact]
    public void 沒有要看的對話或讀不到程序表_回空的()
    {
        var snapshots = new FakeSnapshots();
        var probe = new BackgroundHealthProbe(snapshots, new FakeVitals());

        probe.Sample([]).Should().BeEmpty();
        snapshots.Calls.Should().Be(0);
        probe.Sample([new HealthTarget(Conv, 100, [new HealthWorkTarget("w1", "node x.mjs --y", At(0), null, [])])]).Should().BeEmpty("讀不到程序表：中樞照舊、不動狀態");
    }

    [Fact]
    public void Native_自己的程序讀得到用量_建立時間對不上或已經結束的是null()
    {
        var vitals = new NativeProcessVitals();
        using var self = Process.GetCurrentProcess();
        long created = self.StartTime.ToFileTimeUtc();

        var used = vitals.Cycles(self.Id, created);
        used.Should().NotBeNull();
        used!.Value.Should().BeGreaterThan(0UL);
        vitals.Cycles(self.Id, created + 12345).Should().BeNull("PID 一樣、建立時間不同：不是同一個程序");

        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0") { UseShellExecute = false, CreateNoWindow = true })!;
        long childCreated = child.StartTime.ToFileTimeUtc();
        child.WaitForExit(30_000).Should().BeTrue();
        vitals.Cycles(child.Id, childCreated).Should().BeNull("已經結束（測試還握著它的 handle，程序表裡還在）");
    }

    [Fact]
    public void Native_監聽的連接埠算在自己的PID上_IPv4與IPv6()
    {
        var v4 = new TcpListener(IPAddress.Loopback, 0);
        var v6 = Socket.OSSupportsIPv6 ? new TcpListener(IPAddress.IPv6Loopback, 0) : null;
        v4.Start();
        v6?.Start();
        try
        {
            var ports = new NativeProcessVitals().ListeningPorts();

            ports.Should().ContainKey(Environment.ProcessId);
            var mine = ports[Environment.ProcessId];
            mine.Should().Contain(((IPEndPoint)v4.LocalEndpoint).Port);
            if (v6 != null)
                mine.Should().Contain(((IPEndPoint)v6.LocalEndpoint).Port);
        }
        finally
        {
            v4.Stop();
            v6?.Stop();
        }
    }

    [Fact]
    public async Task Native_真的程序_以指令對到殼層與它開出的程式_結束後讀成不在了()
    {
        var marker = Guid.NewGuid().ToString("N");
        var info = new ProcessStartInfo("cmd.exe", "/c ping.exe -n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true };
        info.Environment[BackgroundProgramRules.MarkerVariable] = marker;
        using var shell = Process.Start(info)!;
        var probe = BackgroundHealthProbe.CreateDefault();
        var work = new HealthWorkTarget("w1", "ping.exe -n 60 127.0.0.1", DateTime.UtcNow.ToFileTimeUtc(), null, []);
        try
        {
            HealthReading? reading = null;
            var waited = Stopwatch.StartNew();
            while (waited.Elapsed < TimeSpan.FromSeconds(30))
            {
                reading = probe.Sample([new HealthTarget(marker, Environment.ProcessId, [work])]).GetValueOrDefault(marker)?[0];
                if (reading is { Alive.Count: >= 2 })
                    break;
                await Task.Delay(200);
            }

            reading.Should().NotBeNull();
            reading!.Root!.Value.Pid.Should().Be(shell.Id, "ping 往上走到最外層的殼層");
            reading.RootName.Should().BeEquivalentTo("cmd.exe");
            reading.Firm.Should().BeTrue();
            reading.Alive.Count.Should().BeGreaterThanOrEqualTo(2, "殼層與 ping");
            reading.Ports.Should().BeEmpty();
            var health = BackgroundHealthRules.Advance(null, reading, DateTime.Now);
            health.State.Should().Be(BackgroundHealthState.Active);

            shell.Kill(entireProcessTree: true);
            shell.WaitForExit(30_000).Should().BeTrue();
            var again = new HealthWorkTarget("w1", work.Command, work.StartedAt, health.Root, health.Members, health.Firm);
            HealthReading? after = null;
            waited.Restart();
            while (waited.Elapsed < TimeSpan.FromSeconds(30))
            {
                after = probe.Sample([new HealthTarget(marker, Environment.ProcessId, [again])])[marker][0];
                if (after.Alive.Count == 0 && after.Loose.Count == 0)
                    break;
                await Task.Delay(200);
            }
            after!.Alive.Should().BeEmpty();
            BackgroundHealthRules.Advance(health, after, DateTime.Now).State.Should().Be(BackgroundHealthState.Gone);
        }
        finally
        {
            try
            {
                if (!shell.HasExited)
                    shell.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>
    /// 診斷用（平常不跑）：對這台真的對話取樣一次，印出對到的程序、用量與連接埠。
    /// <c>MYRIAGENT_BGHEALTH_REAL=對話id|CLI的PID|指令</c>（指令可以有好幾個，以 || 分開）。唯讀
    /// </summary>
    [Fact]
    public void 診斷_對真的對話取樣()
    {
        var spec = Environment.GetEnvironmentVariable("MYRIAGENT_BGHEALTH_REAL");
        if (string.IsNullOrWhiteSpace(spec))
            return;
        var parts = spec.Split('|', 3);
        var commands = parts[2].Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var probe = BackgroundHealthProbe.CreateDefault();
        var works = commands.Select((c, i) => new HealthWorkTarget("w" + i, c, DateTime.UtcNow.AddDays(-30).ToFileTimeUtc(), null, [])).ToList();
        var watch = Stopwatch.StartNew();
        var readings = probe.Sample([new HealthTarget(parts[0], int.Parse(parts[1]), works)]);
        output.WriteLine($"取樣 {watch.ElapsedMilliseconds} ms");
        foreach (var reading in readings.GetValueOrDefault(parts[0]) ?? [])
        {
            var health = BackgroundHealthRules.Advance(null, reading, DateTime.Now);
            output.WriteLine($"{reading.Id}: root={reading.Root?.Pid} {reading.RootName} firm={reading.Firm} alive=[{string.Join(", ", reading.Alive.Select(p => $"{p.Pid}:{p.Cycles}"))}] "
                + $"loose=[{string.Join(", ", reading.Loose.Select(p => p.Pid))}] ports=[{string.Join(", ", reading.Ports)}] → {health.State}");
        }
    }
}
