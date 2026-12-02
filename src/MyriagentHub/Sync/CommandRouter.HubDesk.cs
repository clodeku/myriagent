using Myriagent.Remote;
using Myriagent.Sync;
using MyriagentHub.Audit;
using MyriagentHub.Realtime;
using Newtonsoft.Json.Linq;

namespace MyriagentHub.Sync;

// 伺服器那台的遠端桌面（2026-12-03；docs/plans/2026-12-03-hub-remote-desk.md）：deskOpen 的 deviceId 是 DeskServiceRules.HubDeviceId 時，
// 被看的就是這個伺服器程序自己（Desk/HubDesk.cs）——不選連線、不簽信封、不寫列，照樣檢查層級與驗證時間（同一般的 deskOpen 是層級 2）、
// 每台（含伺服器）同時一個工作階段；協作人不能開。準備好之後在 DeskRelays 登記成「這個程序裡的被看的一方」、回 done、開始送影格，寫一筆稽核
internal sealed partial class CommandRouter
{
    private async Task<CmdResult> HubDeskOpenAsync(RouteState route, JObject projected, CancellationToken cancellationToken)
    {
        var origin = route.Origin;
        var name = route.Spec.Name;
        var commandId = route.CommandId!;
        route.TargetDeviceId = DeskServiceRules.HubDeviceId;
        // 多人協作：協作人只能對話與核准（閘道已擋，這裡再擋一次）
        if (origin is BrowserCommandOrigin { Connection.IsCollaborator: true })
            return CmdError(route, BrowserErrorCodes.Invalid);
        if (!RemoteCommandShapeRules.IsString(projected["requestId"], out var sessionId))
            return CmdError(route, BrowserErrorCodes.Invalid);

        // 4. 層級、發起者、驗證時間（同 IssueAsync）
        var tier = RemoteTierRules.Evaluate(name, projected, RemoteTierFacts.Unknown, RemoteSide.Server);
        route.Tier = tier;
        var issuer = await issuers.ResolveAsync(origin, cancellationToken);
        route.Issuer = issuer;
        if (!RemoteAuthRules.IsFresh(tier.Tier, issuer.Auth.UvAt, time.GetUtcNow().ToUnixTimeMilliseconds()))
            return await RejectAsync(route, new RouteRejection(RemoteResultCodes.StepUpRequired, CmdError: false), cancellationToken);
        // 桌面看的：這條連線要收得到 DeskDown
        if (origin is DeviceCommandOrigin && (registry.Get(origin.ConnectionId) is not { } deskConnection || !deskConnection.Allows(DeviceHubMethods.DeskDown)))
            return await RejectAsync(route, new RouteRejection(RemoteResultCodes.Unsupported, CmdError: false, RemoteExecServerRules.DeskOriginTooOldMessage), cancellationToken);
        if (deskRelays.CheckOpen(sessionId, DeskServiceRules.HubDeviceId) is { } problem)
            return await RejectAsync(route, new RouteRejection(RemoteResultCodes.Conflict, CmdError: false, problem), cancellationToken);

        var viewerKey = RemoteCommandShapeRules.IsString(projected[DeskSealRules.ViewerKeyField], out var key) ? key : null;
        var label = string.IsNullOrWhiteSpace(issuer.Issuer.Label) ? "擁有者" : issuer.Issuer.Label;
        var opened = await hubDesk.OpenAsync(sessionId, label, viewerKey, deskRelays.FromLocal, () => deskRelays.Forget(sessionId), cancellationToken);
        if (opened.Target is not { } target)
            return await RejectAsync(route, new RouteRejection(RemoteResultCodes.Unsupported, CmdError: false, opened.Problem), cancellationToken);
        // 準備的這段期間別人先開了：結束剛準備好的（還沒開始，送 close 讓它收尾）
        if (deskRelays.CheckOpen(sessionId, DeskServiceRules.HubDeviceId) is { } late)
        {
            target.Deliver(new DeskPacket(sessionId, DeskRules.Close, 0, DeskRules.EndBody("conflict", late)));
            return await RejectAsync(route, new RouteRejection(RemoteResultCodes.Conflict, CmdError: false, late), cancellationToken);
        }

        deskRelays.RegisterLocal(sessionId, origin, target);
        counters.Issued();
        replies.Send(origin, commandId, new ClientOutboxMessage(CommandMessageRules.CommandResultType,
            CommandMessageRules.CommandResultJson(commandId, RemoteResultStates.Done, null, null, null)));
        counters.Done();
        target.Start();
        _ = audit.WriteAsync(AuditEntryOf(route, AuditOutcomes.Ok, null, null, CommandMaskRules.Mask(projected, route.Spec)));
        return new CmdResult(true, commandId);
    }
}
