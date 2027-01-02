using Myriagent.Hub;
using Myriagent.Tests.TestSupport;

namespace Myriagent.Tests.Hub;

/// <summary>代理經 myriagent-remote 在電腦之間傳檔案的規則（CliFileRules；2026-11-15）</summary>
public sealed class CliFileRulesTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void 展開本機路徑_資料夾連子資料夾_子資料夾以資料夾名稱開頭()
    {
        using var temp = new TempDirectory("cli-files");
        var file = temp.WriteFile("報表.txt", "x");
        temp.WriteFile(Path.Combine("相簿", "a.txt"), "a");
        temp.WriteFile(Path.Combine("相簿", "2024", "b.txt"), "bb");

        var (files, problem) = CliFileRules.ExpandLocal([file, Path.Combine(temp.Root, "相簿")]);

        problem.Should().BeNull();
        files!.Select(f => (f.Name, f.Subfolder, f.Size)).Should().BeEquivalentTo(
        [
            ("報表.txt", string.Empty, 1L),
            ("a.txt", "相簿", 1L),
            ("b.txt", "相簿\\2024", 2L),
        ]);
    }

    [Fact]
    public void push_那台以同一個原因連續拒絕_停下_原因不同或中間有成功的不停()
    {
        // 2026-12-03 實機：174 個檔傳到那台不存在的資料夾，每個都先整個上傳到伺服器、再被拒一次
        static CliFileOutcome Refused(string source, string error) => new(source, null, error, Refused: true);
        const string Missing = "這個資料夾不存在或讀不到";

        CliFileRules.PushStopReason([]).Should().BeNull();
        CliFileRules.PushStopReason([Refused("a", Missing)]).Should().BeNull("只有一個：還不知道是不是每個檔都這樣");
        CliFileRules.PushStopReason([Refused("a", Missing), Refused("b", Missing)]).Should().Be(Missing);
        CliFileRules.PushStopReason([new CliFileOutcome("a", "saved", null), Refused("b", Missing), Refused("c", Missing)]).Should().Be(Missing);

        CliFileRules.PushStopReason([Refused("a", Missing), new CliFileOutcome("b", "saved", null)]).Should().BeNull("最後一個成功了");
        CliFileRules.PushStopReason([Refused("a", "空間不夠（要 3 GB）"), Refused("b", "空間不夠（要 1 MB）")]).Should().BeNull("原因是各個檔自己的");
        // 上傳到伺服器就失敗、那台存檔失敗的不算被拒（原因可能只是暫時的）
        CliFileRules.PushStopReason([new CliFileOutcome("a", null, "上傳到伺服器失敗（503）"), new CliFileOutcome("b", null, "上傳到伺服器失敗（503）")]).Should().BeNull();
    }

    [Fact]
    public void push分組_同一個子資料夾連續的一組_有檔數與大小的上限()
    {
        static CliPushFile File(string sub, long size = 1000) => new(@"C:\x", "x", sub, size);

        CliFileRules.PushGroups([], 0).Should().BeEmpty();
        CliFileRules.PushGroups([File("a"), File("a"), File("a")], 1).Should().Equal((1, 2));
        CliFileRules.PushGroups([File("a"), File("a"), File("b"), File("a")], 0).Should().Equal((0, 2), (2, 1), (3, 1));
        CliFileRules.PushGroups([.. Enumerable.Repeat(File("a"), 20)], 0).Should().Equal((0, 8), (8, 8), (16, 4));
        CliFileRules.PushGroups([File("a", CliFileRules.PushGroupBytes), File("a"), File("a", CliFileRules.PushGroupBytes - 1000), File("a", 1)], 0)
            .Should().Equal((0, 1), (1, 2), (3, 1));
        (CliFileRules.PushGroupFiles * CliFileRules.PushUnconfirmedGroups).Should().BeLessThan(Myriagent.Sync.DeviceStatsRules.MaxXfers - 4,
            "那台只列最近這麼多筆：擠掉還沒看到的就不知道結果了");
        CliFileRules.PushGroupFiles.Should().BeLessThanOrEqualTo(DeviceTransferRules.MaxPutFiles);
    }

    [Fact]
    public void 展開本機路徑_不合格的說明原因()
    {
        using var temp = new TempDirectory("cli-files");
        CliFileRules.ExpandLocal(["relative.txt"]).Problem.Should().Contain("完整路徑");
        CliFileRules.ExpandLocal([@"\\server\share\a.txt"]).Problem.Should().Contain("完整路徑");
        CliFileRules.ExpandLocal([Path.Combine(temp.Root, "沒有.txt")]).Problem.Should().Contain("找不到");
        Directory.CreateDirectory(Path.Combine(temp.Root, "空的"));
        CliFileRules.ExpandLocal([Path.Combine(temp.Root, "空的")]).Problem.Should().Contain("沒有要傳的檔");
    }

    [Fact]
    public void 上傳結果轉成devicePut的一筆()
    {
        var (entry, problem) = CliFileRules.UploadEntry(201, $$"""{"uploadId":"U1","sha256":"{{Sha}}","size":12}""", "U1", "報表.txt");
        problem.Should().BeNull();
        entry!.ToString(Newtonsoft.Json.Formatting.None).Should().Be($$"""{"uploadId":"U1","name":"報表.txt","size":12,"sha256":"{{Sha}}"}""");

        CliFileRules.UploadEntry(201, $$"""{"uploadId":"U2","sha256":"{{Sha}}","size":12}""", "U1", "x").Problem.Should().Contain("回應不對");
        CliFileRules.UploadEntry(201, "不是 JSON", "U1", "x").Problem.Should().Contain("回應不對");
        CliFileRules.UploadEntry(0, null, "U1", "x").Problem.Should().Contain("沒有連上");
        CliFileRules.UploadEntry(507, null, "U1", "x").Problem.Should().Contain("磁碟空間");
    }

    [Theory]
    [InlineData("a.jpg", "相簿")]
    [InlineData("2024\\b.jpg", "相簿\\2024")]
    [InlineData("2024/12/c.jpg", "相簿\\2024\\12")]
    public void 資料夾下載的子資料夾(string relative, string expected) => CliFileRules.PullSubfolder("相簿", relative).Should().Be(expected);
}
