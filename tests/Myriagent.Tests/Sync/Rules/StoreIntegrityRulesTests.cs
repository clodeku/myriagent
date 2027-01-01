using Myriagent.Sync;

namespace Myriagent.Tests.Sync.Rules;

public sealed class StoreIntegrityRulesTests
{
    private const long Day = 86_400_000;

    [Theory]
    [InlineData(4096, false, true)]
    [InlineData(64L << 20, false, true)]
    [InlineData((64L << 20) + 1, false, false)]
    [InlineData(2500L << 20, false, false)]
    [InlineData(2500L << 20, true, true)]
    public void 開啟時只整個檢查小的檔與懷疑損毀的檔(long bytes, bool suspected, bool expected)
        => StoreIntegrityRules.CheckOnOpen(bytes, suspected).Should().Be(expected);

    [Fact]
    public void 背景檢查_開啟時沒檢查_從沒檢查過或滿一週才做()
    {
        const long now = 100 * Day;

        StoreIntegrityRules.BackgroundDue(checkedOnOpen: true, null, now).Should().BeFalse("開啟時檢查過了");
        StoreIntegrityRules.BackgroundDue(checkedOnOpen: false, null, now).Should().BeTrue();
        StoreIntegrityRules.BackgroundDue(checkedOnOpen: false, now - 7 * Day + 1, now).Should().BeFalse();
        StoreIntegrityRules.BackgroundDue(checkedOnOpen: false, now - 7 * Day, now).Should().BeTrue();
        StoreIntegrityRules.BackgroundDue(checkedOnOpen: false, now + Day, now).Should().BeTrue("時鐘往回調過：記的時間不可信");
    }
}
