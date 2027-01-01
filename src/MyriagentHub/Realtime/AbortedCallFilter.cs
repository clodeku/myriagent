using Microsoft.AspNetCore.SignalR;

namespace MyriagentHub.Realtime;

/// <summary>
/// 呼叫做到一半、對方已經斷線（電腦睡眠、換版、網路斷掉）而取消的：沒有人在等結果，不算錯誤。沒有接住的話 SignalR 會記成一筆 Error
/// （Failed to invoke hub method），看起來像伺服器壞掉。連線還在時的取消照樣丟出去
/// </summary>
internal sealed class AbortedCallFilter : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        try
        {
            return await next(invocationContext);
        }
        catch (OperationCanceledException) when (invocationContext.Context.ConnectionAborted.IsCancellationRequested)
        {
            return null;
        }
    }
}
