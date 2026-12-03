using MyriagentHub.Media;

namespace MyriagentHub.Tests.Media;

/// <summary>blob 的磁碟下限（設計 3.4:633：可用空間下限 40 GB；2026-12-03 拿掉配額）</summary>
public class BlobQuotaRulesTests
{
    private const long GB = 1L << 30;

    [Fact]
    public void Level_只看可用空間()
    {
        BlobQuotaRules.Level(41 * GB, 40 * GB).Should().Be(BlobQuotaLevel.Ok);
        BlobQuotaRules.Level(40 * GB, 40 * GB).Should().Be(BlobQuotaLevel.Ok, "等於下限還可以");
        BlobQuotaRules.Level(40 * GB - 1, 40 * GB).Should().Be(BlobQuotaLevel.Refuse);
        BlobQuotaRules.Level(-1, 40 * GB).Should().Be(BlobQuotaLevel.Refuse, "量不到當成不足");
        Enum.GetNames<BlobQuotaLevel>().Should().Equal("Ok", "Refuse");
    }

    [Fact]
    public void Admits_存了之後不低於下限()
    {
        BlobQuotaRules.Admits(GB, 41 * GB, 40 * GB).Should().BeTrue("剛好剩 40 GB");
        BlobQuotaRules.Admits(GB + 1, 41 * GB, 40 * GB).Should().BeFalse();
        BlobQuotaRules.Admits(0, 40 * GB, 40 * GB).Should().BeTrue();
        BlobQuotaRules.Admits(0, 40 * GB - 1, 40 * GB).Should().BeFalse("已經低於下限時連 0 位元組的也不收");
        BlobQuotaRules.Admits(0, -1, 40 * GB).Should().BeFalse("量不到可用空間時不寫");
        BlobQuotaRules.Admits(long.MaxValue, long.MaxValue, 1).Should().BeFalse("不溢位");
    }

    [Fact]
    public void Admits_負的大小丟例外()
        => FluentActions.Invoking(() => BlobQuotaRules.Admits(-1, 100, 1)).Should().Throw<ArgumentOutOfRangeException>();
}
