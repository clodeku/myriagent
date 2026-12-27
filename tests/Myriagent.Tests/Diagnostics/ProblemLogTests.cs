using Myriagent.Core;
using Myriagent.Diagnostics;
using Myriagent.Tests.TestSupport;

namespace Myriagent.Tests.Diagnostics;

/// <summary>桌面的使用問題記錄（Core/ProblemLog.cs）與畫面停住的偵測：暫存資料夾、假時鐘</summary>
public sealed class ProblemLogTests : IDisposable
{
    private readonly TempDirectory temp = new("problem-log");
    private readonly ManualTimeProvider time = new();
    private readonly ProblemLog log;

    public ProblemLogTests() => log = New();

    public void Dispose()
    {
        log.Dispose();
        temp.Dispose();
    }

    private string Folder => Path.Combine(temp.Root, "problems");

    private ProblemLog New() => new(Folder, "0.2.1", new ProblemRedactor([(temp.Root, ProblemRedactor.DataMark)], ["AMY-PC"]), time);

    private string[] LinesOnDisk() => Directory.Exists(Folder) ? Directory.EnumerateFiles(Folder).Order().SelectMany(File.ReadAllLines).ToArray() : [];

    [Fact]
    public void 寫下之前先遮蔽_附上最近的操作()
    {
        for (var i = 0; i < 12; i++)
            log.Step("open");
        log.Step("send");
        log.Step("visible");
        log.Record(ProblemKinds.Error, $"AMY-PC 寫不進 {Path.Combine(temp.Root, "conversations", "薪資.docx")}", "堆疊 " + temp.Root);
        log.Flush();

        var entry = LinesOnDisk().Should().ContainSingle().Which;
        entry.Should().NotContain("AMY-PC").And.NotContain("薪資").And.NotContain(Path.GetFileName(temp.Root));
        var parsed = ProblemLogRules.Parse(entry)!;
        parsed.Message.Should().Be("<名稱> 寫不進 <資料>/conversations/….docx");
        parsed.Version.Should().Be("0.2.1");
        parsed.Steps.Should().HaveCount(ProblemLogRules.MaxSteps).And.EndWith(["open", "send"]);
        Directory.GetFiles(Folder).Should().ContainSingle(f => Path.GetFileName(f) == "2026-10.jsonl");
    }

    [Fact]
    public void 同一個問題半小時內只寫一行_次數不會少()
    {
        for (var i = 0; i < 5; i++)
        {
            log.Record(ProblemKinds.Warning, $"逾時 {i} 秒");
            log.Flush();
            time.Advance(TimeSpan.FromMinutes(1));
        }

        log.Read().Should().ContainSingle().Which.Count.Should().Be(5);
        time.Advance(ProblemLog.RepeatWindow);
        log.Record(ProblemKinds.Warning, "逾時 9 秒");
        log.Read().Should().ContainSingle().Which.Should().Match<ProblemGroup>(g => g.Count == 6 && g.Message == "逾時 9 秒");
        log.Record(ProblemKinds.Error, "逾時 9 秒");
        log.Read().Should().HaveCount(2, "種類不同是另一個問題");
    }

    [Fact]
    public void 一直出錯時檔案不會跟著長大()
    {
        for (var i = 0; i < 3000; i++)
            log.Record(ProblemKinds.Warning, $"讀不到第 {i} 個");
        log.Flush();
        LinesOnDisk().Length.Should().BeLessThan(20);
        log.Read().Should().ContainSingle().Which.Count.Should().BeGreaterThan(1);
    }

    [Fact]
    public void 關掉後不記_清除後是空的_重開讀得到()
    {
        log.Enabled = false;
        log.Record(ProblemKinds.Error, "不該記");
        log.Read().Should().BeEmpty();

        log.Enabled = true;
        log.Record(ProblemKinds.Error, "該記");
        log.Dispose();
        log.Record(ProblemKinds.Error, "結束之後");
        using (var again = New())
        {
            again.Read().Should().ContainSingle().Which.Message.Should().Be("該記");
            again.Clear().Should().BeTrue();
            again.Read().Should().BeEmpty();
            again.Record(ProblemKinds.Error, "該記");
            again.Read().Should().ContainSingle("清除之後同一個問題馬上又發生，照樣記").Which.Count.Should().Be(1);
        }
    }

    [Fact]
    public void 太舊的檔刪掉_太大的換一個檔()
    {
        Directory.CreateDirectory(Folder);
        var old = Path.Combine(Folder, "2026-05.jsonl");
        File.WriteAllText(old, "{}\n");
        File.SetLastWriteTime(old, time.GetLocalNow().DateTime.AddDays(-ProblemLog.RetentionDays - 1));
        var current = Path.Combine(Folder, "2026-10.jsonl");
        File.WriteAllText(current, ProblemLogRules.ToLine(new ProblemEntry(time.GetLocalNow(), "0.2.0", ProblemKinds.Error, "之前的")) + "\n" + new string('x', (int)ProblemLog.MaxFileBytes));

        log.Record(ProblemKinds.Error, "新的");
        log.Read().Select(g => g.Message).Should().BeEquivalentTo("新的", "之前的");
        File.Exists(old).Should().BeFalse();
        new FileInfo(current).Length.Should().BeLessThan(1000);
        File.Exists(Path.Combine(Folder, "2026-10.1.jsonl")).Should().BeTrue();
    }

    /// <summary>2026-12-28 檢查：寫的時候檔案剛好被別的程式開著，那幾筆以前就不見了，之後同一個問題也只累計次數、沒有細節</summary>
    [Fact]
    public void 寫不進去的留著_下次再寫()
    {
        log.Record(ProblemKinds.Error, "先有檔案");
        log.Flush();
        var file = Path.Combine(Folder, "2026-10.jsonl");
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            log.Record(ProblemKinds.Crash, "當掉了", "呼叫堆疊");
            log.Flush();
            log.Record(ProblemKinds.Crash, "當掉了", "呼叫堆疊");
            log.Flush();
        }

        LinesOnDisk().Should().ContainSingle();
        log.Read().Should().Contain(g => g.Kind == ProblemKinds.Crash && g.Detail == "呼叫堆疊" && g.Count == 2, "還沒寫進去的也看得到");
        log.Flush();
        LinesOnDisk().Count(l => l.Contains("呼叫堆疊")).Should().Be(1);

        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            log.Record(ProblemKinds.Error, "有人正在看");
            log.Flush();
            LinesOnDisk().Should().Contain(l => l.Contains("有人正在看"), "別的程式只是讀著時照樣寫得進去");
        }
    }

    [Fact]
    public void 過期的不列()
    {
        log.Record(ProblemKinds.Error, "很久以前");
        log.Flush();
        time.Advance(TimeSpan.FromDays(ProblemLog.RetentionDays - 1));
        log.Record(ProblemKinds.Error, "最近");
        log.Read().Should().HaveCount(2);
        time.Advance(TimeSpan.FromDays(2));
        log.Read().Should().ContainSingle().Which.Message.Should().Be("最近");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("{ 壞掉", true)]
    [InlineData("[]", true)]
    [InlineData("{\"ProblemLog\":true}", true)]
    [InlineData("{\"Theme\":\"Dark\"}", true)]
    [InlineData("{\"ProblemLog\":false}", false)]
    [InlineData("{\"ProblemLog\":\"no\"}", true)]
    public void 設定讀進來之前也照使用者關掉的設定(string? content, bool expected)
    {
        var file = Path.Combine(temp.Root, "settings.json");
        if (content != null)
            File.WriteAllText(file, content);
        ProblemLog.ReadEnabled(file).Should().Be(expected);
    }

    [Fact]
    public void 記錄檔的警告_錯誤_當掉_網頁各有種類()
    {
        List<(string Kind, string Message, string? Detail)> seen = [];
        var before = Log.Observer;
        Log.Observer = (kind, message, detail) =>
        {
            lock (seen)
                seen.Add((kind, message, detail));
        };
        try
        {
            Log.Info("一般訊息不算 問題測試");
            Log.Warn("警告 問題測試");
            Log.Error("存檔失敗 問題測試", new IOException("沒有空間"));
            Log.Crash("未處理的例外 問題測試", new InvalidOperationException("壞了"));
            Log.Web("網頁 問題測試", "細節");
        }
        finally
        {
            Log.Observer = before;
        }

        lock (seen)
            seen = seen.Where(s => s.Message.Contains("問題測試")).ToList();
        seen.Select(s => s.Kind).Should().Equal(ProblemKinds.Warning, ProblemKinds.Error, ProblemKinds.Crash, ProblemKinds.Web);
        seen[1].Message.Should().Be("存檔失敗 問題測試：IOException：沒有空間");
        seen[1].Detail.Should().Contain("System.IO.IOException");
    }

    [Fact]
    public void 畫面停住超過三秒才記()
    {
        Queue<Action> ui = new();
        using var watch = new UiStallWatch(ui.Enqueue, log, time);
        for (var i = 0; i < 40; i++)
        {
            time.Advance(UiStallWatch.Period);
            ui.Should().ContainSingle();
            ui.Dequeue()();
        }

        log.Read().Should().BeEmpty();

        // 停住期間最多一件在等
        time.Advance(UiStallWatch.Period);
        time.Advance(UiStallWatch.Period);
        time.Advance(UiStallWatch.Period);
        time.Advance(UiStallWatch.Period);
        ui.Should().HaveCount(1);
        ui.Dequeue()();
        log.Read().Should().ContainSingle().Which.Should().Match<ProblemGroup>(g => g.Kind == ProblemKinds.Slow && g.Message == "畫面停住 6 秒");

        // 正常的一次
        time.Advance(UiStallWatch.Period);
        ui.Dequeue()();
        log.Read().Should().ContainSingle();
    }

    /// <summary>虛擬機建立還原點、整台被暫停：計時器自己也晚到，不是畫面停住</summary>
    [Fact]
    public void 整台電腦停住的那一次不記()
    {
        Queue<Action> ui = new();
        using var watch = new UiStallWatch(ui.Enqueue, log, time);
        foreach (var seconds in new[] { 3.2, 4, 5, 8, 600 })
        {
            time.Advance(UiStallWatch.Period);
            // 這一件送出之後整台停住：恢復時計時器與畫面都晚到，誰先跑不一定
            time.Jump(TimeSpan.FromSeconds(seconds));
            var before = ui.Dequeue();
            if (seconds == 4)
                time.Advance(TimeSpan.Zero);
            before();
            time.Advance(UiStallWatch.Period);
            while (ui.TryDequeue(out var next))
                next();
        }

        log.Read().Should().BeEmpty();
        for (var i = 0; i < 3; i++)
            time.Advance(UiStallWatch.Period);
        ui.Dequeue()();
        log.Read().Should().ContainSingle("之後真的停住照樣記");
    }
}
