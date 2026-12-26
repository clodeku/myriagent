using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using MyriagentHub.Hosting;
using MyriagentHub.Ops;
using MyriagentHub.Realtime;
using MyriagentHub.Security;
using MyriagentHub.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace MyriagentHub.Tests.Security;

/// <summary>Mac 版 Hub 自己的部分：祕密檔的加密、登入金鑰的存放、隔離自檢的清單、負載讀值。純規則在 Windows 上也測</summary>
public sealed class MacHubTests
{
    private static readonly byte[] MachineA = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
    private static readonly byte[] MachineB = [.. Enumerable.Range(2, 16).Select(i => (byte)i)];

    [Fact]
    public void 祕密檔_同一台同一個用途才解得開()
    {
        var plain = "伺服器身分金鑰"u8.ToArray();
        var sealed1 = MachineBoundProtection.Protect(plain, "hub-identity", MachineA);
        MachineBoundProtection.Unprotect(sealed1, "hub-identity", MachineA).Should().Equal(plain);
        MachineBoundProtection.Protect(plain, "hub-identity", MachineA).Should().NotEqual(sealed1, "每次的 nonce 不同");
        Encoding.UTF8.GetString(sealed1).Should().NotContain("金鑰");

        var otherMachine = () => MachineBoundProtection.Unprotect(sealed1, "hub-identity", MachineB);
        otherMachine.Should().Throw<CryptographicException>("備份被拿到別台電腦");
        var otherPurpose = () => MachineBoundProtection.Unprotect(sealed1, "tls-pfx", MachineA);
        otherPurpose.Should().Throw<CryptographicException>();
        sealed1[^1] ^= 1;
        var tampered = () => MachineBoundProtection.Unprotect(sealed1, "hub-identity", MachineA);
        tampered.Should().Throw<CryptographicException>();
        var notOurs = () => MachineBoundProtection.Unprotect(new byte[8], "hub-identity", MachineA);
        notOurs.Should().Throw<CryptographicException>("格式不對也是同一種例外：呼叫端照「解不開」處理");
    }

    [Fact]
    public void 登入金鑰存成加密檔_壞掉的那一把略過()
    {
        var dir = TempDir.Create("myriagenthub-xmlrepo");
        try
        {
            var repository = new SecretXmlRepository(dir, NullLogger<SecretXmlRepository>.Instance);
            repository.GetAllElements().Should().BeEmpty();
            repository.StoreElement(new XElement("key", new XAttribute("id", "1"), "祕密"), "key-1");
            repository.StoreElement(new XElement("key", new XAttribute("id", "2")), "../跳出去");
            var files = Directory.GetFiles(dir);
            files.Should().HaveCount(2).And.OnlyContain(f => f.EndsWith(SecretXmlRepository.Extension), "名稱只留安全的字元，不會寫到別的資料夾");
            File.ReadAllText(files[0]).Should().NotContain("<key");
            repository.GetAllElements().Select(e => (string)e.Attribute("id")!).Should().BeEquivalentTo("1", "2");

            File.WriteAllBytes(Path.Combine(dir, "broken" + SecretXmlRepository.Extension), [1, 2, 3]);
            repository.GetAllElements().Should().HaveCount(2);
        }
        finally
        {
            TempDir.TryDelete(dir);
        }
    }

    [Fact]
    public void 隔離自檢的Mac清單()
    {
        var probes = IsolationRules.MacProbes("/usr/local/myriagenthub/releases/0.2.1-abcdef0", ["/data/db"]);
        probes.Where(p => p.Expectation == IsolationExpectation.MustNotWrite).Select(p => p.Path)
            .Should().Contain(["/", "/Library", "/Applications", "/usr/local/myriagenthub/releases/0.2.1-abcdef0"]);
        probes.Should().ContainSingle(p => p.Expectation == IsolationExpectation.MustNotRead && p.Path == "/etc/master.passwd");
        probes.Should().ContainSingle(p => p.Expectation == IsolationExpectation.MustWrite && p.Path == "/data/db");
        IsolationRules.MacProbes("/x", [], mustNotWrite: ["/only"]).Where(p => p.Expectation == IsolationExpectation.MustNotWrite)
            .Select(p => p.Path).Should().Equal("/only");
    }

    [MacFact]
    public void 真的Mac_祕密檔只有自己讀得到_負載與記憶體讀得到_系統磁碟區算寫不進去()
    {
        var dir = TempDir.Create("myriagenthub-mac");
        try
        {
            var file = Path.Combine(dir, "secrets", "a.dpapi");
            SecretFiles.WriteProtected(file, [1, 2, 3], "x");
            File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            SecretFiles.ReadProtected(file, "x").Should().Equal(1, 2, 3);
        }
        finally
        {
            TempDir.TryDelete(dir);
        }

        MacHostStats.ReadCpuTimes().Should().NotBeNull();
        var memory = MacHostStats.ReadMemory();
        memory!.Value.Total.Should().BeGreaterThan(1L << 30);
        memory.Value.Used.Should().BeInRange(1L << 28, memory.Value.Total);
        MacHostStats.ReadCpuName().Should().NotBeNullOrEmpty();
        new OpsMetrics(TimeProvider.System).Sample().PrivateBytes.Should().BeGreaterThan(1 << 20);
        IsolationSelfTest.Probe(new IsolationProbe("root", "/", IsolationExpectation.MustNotWrite)).Outcome.Should().Be(ProbeOutcome.Denied);
        HostInfo.DefaultDataDirectory.Should().Be("/Library/Application Support/MyriagentHub");
    }
}
