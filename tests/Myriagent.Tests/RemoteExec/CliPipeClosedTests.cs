using System.IO.Pipes;
using System.Text;

namespace Myriagent.Tests.RemoteExec;

/// <summary>
/// myriagent-remote、myriagent-schedule 連上 app 的管道之後、送出要求之前 app 關掉了管道（換版交棒的那一秒；以前 myriagent-remote 會以未處理的
/// IOException「Pipe is broken」當掉）：要說明沒有送出、以那支工具的「沒有送出」結束，不當掉。這裡以真的具名管道重現
/// </summary>
public sealed class CliPipeClosedTests
{
    /// <summary>每一步的上限：卡住時測試失敗，不會讓整批測試停在這裡</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("myriagent-remote")]
    [InlineData("myriagent-schedule")]
    public async Task 送出之前app關掉管道_說明沒有送出_不當掉(string tool)
    {
        var name = "myriagent-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            var accepted = server.WaitForConnectionAsync();
            await client.ConnectAsync((int)Limit.TotalMilliseconds);
            await accepted.WaitAsync(Limit);
            var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            var stderr = new StringWriter();
            Func<string, bool> send = tool == "myriagent-remote"
                ? request => global::MyriagentRemote.Program.TrySendRequest(writer, request, stderr)
                : request => global::MyriagentSchedule.Program.TrySendRequest(writer, request, stderr);

            // 連線好好的：送得出去，app 那端讀得到（先開始讀：寫入可能要等對方讀走）
            using var reader = new StreamReader(server, new UTF8Encoding(false), false, leaveOpen: true);
            var read = reader.ReadLineAsync();
            (await Task.Run(() => send("{\"op\":\"list\"}")).WaitAsync(Limit)).Should().BeTrue();
            (await read.WaitAsync(Limit)).Should().Be("{\"op\":\"list\"}");
            stderr.ToString().Should().BeEmpty();

            // app 結束：管道的另一端關掉
            server.Dispose();
            (await Task.Run(() => send("{\"op\":\"list\"}")).WaitAsync(Limit)).Should().BeFalse();
            stderr.ToString().Should().StartWith(tool + "：沒有送出");
        }
        finally
        {
            server.Dispose();
        }
    }
}
