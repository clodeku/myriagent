using Myriagent.Sync;
using MyriagentHub.Realtime;
using MyriagentHub.Sync;
using MyriagentHub.Tests.TestSupport;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Newtonsoft.Json.Linq;

namespace MyriagentHub.Tests.Realtime;

/// <summary>
/// 已讀（sync-protocol 14.23，read1）：裝置看過的轉給其他電腦（送來的那條不送回去）、之後才連上的補一份；沒協商出 read1、內容不合格回 invalid；
/// 記憶體裡的紀錄（較早的不要、太舊的丟掉）；瀏覽器的指令解析
/// </summary>
public sealed class ConversationReadTests
{
    private static readonly string A = new('a', 32);

    private static readonly string B = new('b', 32);

    [Fact]
    public async Task 端到端_在一台看過_其他電腦收到_之後才連上的補一份()
    {
        await using var host = await HubTestHost.StartAsync();
        using var a = await TestDevice.AddAsync(host, "電腦甲");
        using var b = await TestDevice.AddAsync(host, "電腦乙");
        await using var ca = await DeviceHubClient.ConnectAsync(host, a.Token);
        var observed = DeviceHubClient.ObservedSpki(host);
        (await ca.HandshakeAsync(a, observed, features: [DeviceFeatureRules.Read1])).Hello.Features.Should().Contain(DeviceFeatureRules.Read1);
        await ca.Connection.InvokeAsync(DeviceHubMethods.ConversationReadPublish, new ConversationReadPublish(A, 1_500));

        await using var cb = await DeviceHubClient.ConnectAsync(host, b.Token);
        await cb.HandshakeAsync(b, observed, features: [DeviceFeatureRules.Read1]);
        var first = await cb.WaitForAsync<ConversationReadUpdate>(timeoutMs: 20_000);
        first.Reads.Should().ContainSingle().Which.ConversationId.Should().Be(A);
        first.Reads[0].AgeMs.Should().BeGreaterThanOrEqualTo(1_500);

        await ca.Connection.InvokeAsync(DeviceHubMethods.ConversationReadPublish, new ConversationReadPublish(B, 0));
        (await cb.WaitForAsync<ConversationReadUpdate>(u => u.Reads.Any(r => r.ConversationId == B), 20_000)).Reads.Should().ContainSingle();
    }

    [Fact]
    public async Task 沒協商出read1_或內容不合格_invalid()
    {
        await using var host = await HubTestHost.StartAsync();
        using var a = await TestDevice.AddAsync(host);
        using var b = await TestDevice.AddAsync(host);
        await using var ca = await DeviceHubClient.ConnectAsync(host, a.Token);
        await using var cb = await DeviceHubClient.ConnectAsync(host, b.Token);
        var observed = DeviceHubClient.ObservedSpki(host);
        await ca.HandshakeAsync(a, observed, features: []);
        await cb.HandshakeAsync(b, observed, features: [DeviceFeatureRules.Read1]);

        await FluentActions.Invoking(() => ca.Connection.InvokeAsync(DeviceHubMethods.ConversationReadPublish, new ConversationReadPublish(A, 0)))
            .Should().ThrowAsync<HubException>().WithMessage("*invalid*", "沒協商出 read1");
        await FluentActions.Invoking(() => cb.Connection.InvokeAsync(DeviceHubMethods.ConversationReadPublish, new ConversationReadPublish("x", 0)))
            .Should().ThrowAsync<HubException>().WithMessage("*invalid*");
        await FluentActions.Invoking(() => cb.Connection.InvokeAsync(DeviceHubMethods.ConversationReadPublish, new ConversationReadPublish(A, -1)))
            .Should().ThrowAsync<HubException>().WithMessage("*invalid*");
    }

    [Fact]
    public void 紀錄_較早的不要_太舊的丟掉_送出的是多久以前()
    {
        var time = new FakeTimestampProvider(DateTimeOffset.UtcNow);
        var marks = new ConversationReadMarks(time);
        var seen = new List<(string Id, long Age, string? Origin)>();
        marks.Changed += (v, origin) => seen.Add((v.ConversationId, v.AgeMs, origin));

        marks.Publish(A, 0, "d:1");
        marks.Publish(A, 5_000, "d:2");
        marks.Publish(B, ConversationReadRules.MaxAgeMs + 1, null);
        seen.Should().Equal((A, 0L, "d:1"));

        time.Advance(TimeSpan.FromMinutes(1));
        marks.Snapshot().Should().Equal(new ConversationReadView(A, 60_000));
        time.Advance(TimeSpan.FromDays(1));
        marks.Snapshot().Should().BeEmpty();

        for (var i = 0; i < ConversationReadRules.MaxReads + 5; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(1));
            marks.Publish(i.ToString("x32"), 0, null);
        }
        marks.Snapshot().Should().HaveCount(ConversationReadRules.MaxReads).And.NotContain(v => v.ConversationId == 0.ToString("x32"), "丟最早的");
    }

    [Fact]
    public void 瀏覽器的conversationRead_解析()
    {
        static CmdParse Parse(object cmd) => MessageGuard.ParseCmd(new JObject { ["commandId"] = "01J9Q0000000000000000000AA", ["cmd"] = JObject.FromObject(cmd) });

        Parse(new { cmd = "conversationRead", conversationId = A }).Command.Should().BeOfType<ConversationReadCommand>().Which.ConversationId.Should().Be(A);
        Parse(new { cmd = "conversationRead", conversationId = "dXYZ" }).Error.Should().Be(BrowserErrorCodes.Invalid);
        Parse(new { cmd = "conversationRead" }).Error.Should().Be(BrowserErrorCodes.Invalid);
        BrowserCommandRules.Classify("conversationRead").Should().Be(BrowserCommandClass.Server);
        BrowserCommandRules.SilentCommands.Should().Contain("conversationRead", "網頁自己送的，被拒不跳 toast");
    }
}
