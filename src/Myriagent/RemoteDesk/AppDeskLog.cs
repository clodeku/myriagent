using Myriagent.Core;

namespace Myriagent.RemoteDesk;

/// <summary>遠端桌面工作階段的記錄寫進 app 的記錄檔（<see cref="Log"/>）</summary>
internal sealed class AppDeskLog : IDeskLog
{
    public static readonly AppDeskLog Instance = new();

    public void Warn(string message) => Log.Warn(message);

    public void Error(string message, Exception ex) => Log.Error(message, ex);
}
