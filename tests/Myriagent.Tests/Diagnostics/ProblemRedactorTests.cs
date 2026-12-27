using Myriagent.Diagnostics;

namespace Myriagent.Tests.Diagnostics;

/// <summary>使用問題記錄寫下之前的遮蔽：使用者自己的東西一律換掉，看得出哪裡壞的留著</summary>
public sealed class ProblemRedactorTests
{
    private static readonly ProblemRedactor Redactor = new(
    [
        (@"C:\Users\Amy\AppData\Local\Myriagent", ProblemRedactor.DataMark),
        (@"C:\Users\Amy\AppData\Local\Programs\Myriagent", ProblemRedactor.ProgramMark),
        (@"C:\Users\Amy\AppData\Local\Temp\", ProblemRedactor.TempMark),
        (@"C:\Users\Amy", ProblemRedactor.HomeMark),
        ("/Users/amy", ProblemRedactor.HomeMark),
        (null, ProblemRedactor.DataMark),
    ], ["DESK-1", "Amy", "小", "claude"]);

    [Theory]
    [InlineData(@"寫不進 C:\Users\Amy\AppData\Local\Myriagent\conversations\0123456789abcdef0123456789abcdef\meta.json", "寫不進 <資料>/conversations/<id>/meta.json")]
    [InlineData(@"讀不到 C:\Users\Amy\AppData\Local\Myriagent\conversations\x1\attachments\薪資單 2026.pdf", "讀不到 <資料>/conversations/x1/attachments/….pdf")]
    [InlineData(@"找不到 C:\Users\Amy\AppData\Local\Programs\Myriagent\versions\0.2.1-abc1234\myriagent-remote.exe", "找不到 <程式>/versions/0.2.1-abc1234/myriagent-remote.exe")]
    [InlineData(@"C:\Users\Amy\Documents\客戶 名單.xlsx 打不開", "<家目錄>/….xlsx 打不開")]
    [InlineData(@"D:\案子\機密專案\src\a.cs(12) 錯了", "<路徑>/a.cs(12) 錯了")]
    [InlineData(@"\\nas\share\報表.docx 逾時", "<路徑>.docx 逾時")]
    [InlineData("/Users/amy/Projects/secret/readme.md 沒有權限", "<家目錄>/….md 沒有權限")]
    [InlineData("/Users/bob/x.png", "<路徑>.png")]
    [InlineData(@"C:\Users\Amy2\x.txt", "<路徑>.txt")]
    public void 路徑只留副檔名_app自己的檔留著(string text, string expected) => Redactor.Redact(text).Should().Be(expected);

    /// <summary>2026-12-28 的檢查：資料夾名稱有空白、括號、標點時，後半段會原樣留下來</summary>
    [Theory]
    [InlineData(@"Could not find file 'D:\客戶資料 2026\王小明 (機密).docx'.", "Could not find file '<路徑>.docx'.")]
    [InlineData(@"Access to the path 'C:\Users\Amy\我的 專案\祕密計畫' is denied.", "Access to the path '<家目錄>/…' is denied.")]
    [InlineData(@"Could not find file 'D:\Bob's stuff\list.txt'.", "Could not find file '<路徑>.txt'.")]
    [InlineData(@"C:\Program Files (x86)\祕密公司\工具, 第二版\run.exe 結束碼 1", "<路徑>.exe 結束碼 1")]
    [InlineData(@"讀 D:\案子、報價\甲公司（2026）\報價單.xlsx 失敗", "讀 <路徑>.xlsx 失敗")]
    [InlineData(@"D:\案子\v1.final 2026.xlsx 讀/寫失敗", "<路徑>.xlsx 讀/寫失敗")]
    [InlineData(@"從 C:\甲 案\x 搬到 D:\乙 案\y.txt 失敗", "從 <路徑> <路徑>.txt 失敗")]
    [InlineData(@"D:\甲公司\祕密 資料夾：沒有權限", "<路徑>：沒有權限")]
    [InlineData("/Users/bob/文件、資料 (1)/報價單.pdf 打不開", "<路徑>.pdf 打不開")]
    [InlineData(@"{""path"":""D:\\甲 公司 (1)\\乙.txt"",""ok"":false}", @"{""path"":""<路徑>.txt"",""ok"":false}")]
    [InlineData(@"寫不進 C:\Users\Amy\AppData\Local\Myriagent\cache 拒絕存取", "寫不進 <資料>/cache 拒絕存取")]
    [InlineData(@"C:\Users\Amy\AppData\Local\Myriagent 不在", "<資料> 不在")]
    [InlineData(@"C:\Users\Amy\AppData\Local\Myriagent\conversations\x1\secret-client\notes.json 壞了", "<資料>/conversations/x1/…/….json 壞了")]
    [InlineData(@"C:\Users\Amy\AppData\Local\Myriagent\conversations\x1\attachments\.kept\ab12\a.png", "<資料>/conversations/x1/attachments/.kept/…/….png")]
    [InlineData(@"C:\Users\Amy\AppData\Local\Myriagent\accounts\a1\claude\projects\D--secret-client\memory\note.json", "<資料>/accounts/a1/claude/projects/…/…/….json")]
    [InlineData(@"C:\Users\Amy\AppData\Local\Myriagent\schedules\import\secret-plan.json 不合格", "<資料>/schedules/import/….json 不合格")]
    public void 有空白與標點的路徑也整條換掉(string text, string expected)
    {
        Redactor.Redact(text).Should().Be(expected);
        Redactor.Redact(expected).Should().Be(expected, "匯出時會再遮蔽一次");
    }

    [Theory]
    [InlineData("對話「甲「乙」丙」存不了", "對話「…」存不了")]
    [InlineData("對話「很長的標題被截", "對話「…")]
    [InlineData("『報價』與「甲\n下一行", "『…』與「…\n下一行")]
    [InlineData("No such host is known. (hub.example.com:443)", "No such host is known. (<主機>:443)")]
    [InlineData("連 api.anthropic.com:443 逾時", "連 api.anthropic.com:443 逾時")]
    [InlineData("app.js:120 錯誤", "app.js:120 錯誤")]
    [InlineData("連 fe80::1c2d:3e4f 逾時，::1 可以，時間 12:34:56", "連 <IP> 逾時，::1 可以，時間 12:34:56")]
    public void 巢狀的引號_主機與IPv6換掉(string text, string expected) => Redactor.Redact(text).Should().Be(expected);

    [Theory]
    [InlineData("""{"user":"x","password":"my pass word"}""", "my pass")]
    [InlineData("password=hunter22 被拒", "hunter22")]
    [InlineData("Authorization: Basic YWJjOmRlZg==", "YWJjOmRlZg")]
    [InlineData("Bearer abc123 過期", "abc123")]
    [InlineData("api key: k-998877", "k-998877")]
    [InlineData("密碼：Abcd1234", "Abcd1234")]
    public void 短的密碼與權杖也不留(string text, string secret) => Redactor.Redact(text).Should().NotContain(secret);

    [Theory]
    [InlineData("連不上 https://hub.example.com/healthz?x=1", "連不上 <網址>")]
    [InlineData("下載 https://github.com/a/b/releases 失敗", "下載 https://github.com/… 失敗")]
    [InlineData("GET https://api.anthropic.com/api/oauth/usage 回 500", "GET https://api.anthropic.com/… 回 500")]
    [InlineData("https://github.com.evil.example/x", "<網址>")]
    [InlineData("帳戶 amy.lin+work@example.com.tw 登出了", "帳戶 <信箱> 登出了")]
    [InlineData("192.168.1.23 拒絕連線，127.0.0.1 可以", "<IP> 拒絕連線，127.0.0.1 可以")]
    [InlineData("工作 9f1c2d3e-0a1b-4c2d-8e3f-112233445566 失敗", "工作 <id> 失敗")]
    [InlineData("對話「年度預算討論」存不了", "對話「…」存不了")]
    [InlineData("DESK-1 離線，DESK-10 在線", "<名稱> 離線，DESK-10 在線")]
    [InlineData("claude 結束碼 1，小問題", "claude 結束碼 1，小問題")]
    public void 網址_信箱_IP_識別碼_名稱換掉(string text, string expected) => Redactor.Redact(text).Should().Be(expected);

    [Fact]
    public void 權杖不留()
    {
        foreach (var secret in new[] { "sk-ant-oat01-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789", "ghp_0123456789abcdefghijABCDEFGHIJ012345", "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.abcDEF123456" })
            Redactor.Redact("Authorization: Bearer " + secret + " 被拒").Should().NotContain(secret).And.Contain("被拒");
    }

    [Fact]
    public void 呼叫堆疊看得出是哪個檔案哪一行()
    {
        const string stack = "System.IO.IOException: 沒有空間\n   at Myriagent.Core.JsonFile.Write(String path) in /_/src/Myriagent/Core/JsonFile.cs:line 88\n   at X() in C:\\Users\\Amy\\repo\\secret-client\\src\\Foo.cs:line 7";
        var text = Redactor.Redact(stack);
        text.Should().Contain("Myriagent.Core.JsonFile.Write(String path)").And.Contain("JsonFile.cs:line 88").And.Contain("Foo.cs:line 7");
        text.Should().NotContain("secret-client").And.NotContain("Amy");
    }

    [Fact]
    public void 匯出時另外加上帳戶與對話標題()
    {
        var more = Redactor.WithNames(["工作用帳戶", null, " ", "Codex", "年度預算"]);
        more.Redact("工作用帳戶 的 Codex 在 年度預算 失敗").Should().Be("<名稱> 的 Codex 在 <名稱> 失敗");
        Redactor.Redact("工作用帳戶 失敗").Should().Be("工作用帳戶 失敗", "原本的那一份不變");
        Redactor.Redact(null).Should().BeEmpty();
    }

    [Fact]
    public void 很長的內容不會卡住()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Redactor.Redact(string.Concat(Enumerable.Repeat(@"C:\a b\c d\e f ", 800))).Should().NotContain(@"C:\a");
        Redactor.Redact(new string('a', 20000) + "@").Should().NotBeEmpty();
        Redactor.Redact(string.Concat(Enumerable.Repeat("/Users/x（、", 800))).Should().NotBeEmpty();
        Redactor.Redact(new string('/', 5000) + new string('「', 5000)).Should().NotBeEmpty();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
    }
}
