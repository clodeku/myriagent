using System.Runtime.InteropServices;
using Myriagent.RemoteDesk;

namespace Myriagent.UI;

/// <summary>被別台遠端桌面看著時，主螢幕上方的提示列（不出現在傳出去的畫面）</summary>
internal sealed unsafe class RemoteDeskBanner : IDeskIndicator
{
    private static Action? disconnect;

    public static IDeskIndicator ShowFor(string text, Action onDisconnect)
    {
        disconnect = onDisconnect;
        MacNative.ms_desk_banner(text, &OnDisconnect, null);
        return new RemoteDeskBanner();
    }

    [UnmanagedCallersOnly]
    private static void OnDisconnect(void* context) => disconnect?.Invoke();

    public void Dispose()
    {
        disconnect = null;
        if (MacNative.ms_is_main_thread() != 0)
            MacNative.ms_desk_banner(null, null, null);
        else
            MacShell.Post(_ => MacNative.ms_desk_banner(null, null, null), null);
    }
}
