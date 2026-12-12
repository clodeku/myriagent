using Newtonsoft.Json.Linq;

namespace Myriagent.Agents;

/// <summary>
/// 只存 app-server 確認的主對話設定；切換推理強度到下一輪生效前，不拿選單覆蓋。
/// 快照建立後不修改。只有查詢面板的本機視窗會拿到路徑，不把原始通知或指示內容帶出去。
/// </summary>
internal sealed record CodexRuntimeSnapshot(string Version, JObject Data)
{
    private static string? Text(JToken? token) => token is JValue { Value: string s } ? s : null;
    private static CodexRuntimeSnapshot Create(JObject data) => new(Guid.NewGuid().ToString("N"), data);

    public static CodexRuntimeSnapshot FromThread(JObject? response)
        => Create(Settings(response ?? new JObject(), null));

    private static JObject Settings(JObject source, JObject? previous)
    {
        var result = previous?.DeepClone() as JObject ?? new JObject();
        foreach (var key in new[] { "model", "modelProvider", "serviceTier", "cwd", "approvalsReviewer", "summary" })
            if (source.ContainsKey(key)) result[key] = Text(source[key]);
        if (source.ContainsKey("effort") || source.ContainsKey("reasoningEffort"))
            result["effort"] = Text(source["effort"] ?? source["reasoningEffort"]);
        if (source["approvalPolicy"] is { } policy)
            result["approvalPolicy"] = policy is JObject ? "custom" : Text(policy);
        if ((source["sandboxPolicy"] ?? source["sandbox"]) is { } sandbox)
            result["sandbox"] = sandbox is JObject obj ? Text(obj["type"]) : Text(sandbox);
        if (source["collaborationMode"] is JObject mode) result["mode"] = Text(mode["mode"]);
        if (source["instructionSources"] is JArray sources)
            result["instructionSources"] = new JArray(sources.Select(Text).Where(s => !string.IsNullOrWhiteSpace(s)));
        return result;
    }

    public CodexRuntimeSnapshot Update(string method, JObject parameters)
    {
        if (method == "thread/settings/updated" && parameters["threadSettings"] is JObject settings)
            return Create(Settings(settings, Data));
        if (method == "turn/started" && Data.ContainsKey("reroute"))
        {
            var next = (JObject)Data.DeepClone();
            next.Remove("reroute");
            return Create(next);
        }
        if (method == "model/rerouted" && Text(parameters["toModel"]) is { Length: > 0 } target)
        {
            var next = (JObject)Data.DeepClone();
            next["reroute"] = new JObject
            {
                ["from"] = Text(parameters["fromModel"]), ["to"] = target, ["reason"] = Text(parameters["reason"]),
            };
            return Create(next);
        }
        return this;
    }
}

internal sealed partial class CodexAgentSession
{
    private CodexRuntimeSnapshot? runtime;

    public CodexRuntimeSnapshot? CodexRuntime
    {
        get { lock (gate) return process == null || threadId == null ? null : runtime; }
    }

    private void ObserveRuntime(AgentProcess source, string method, JObject parameters)
    {
        if (method is not ("thread/settings/updated" or "model/rerouted" or "turn/started")) return;
        lock (gate)
        {
            if (runtime == null || threadId == null || !ReferenceEquals(process, source)
                || CodexAppServerRules.StringOf(parameters["threadId"]) != threadId) return;
            if (method == "model/rerouted" && CodexAppServerRules.StringOf(parameters["turnId"]) is { } id && id != turnId)
                return;
            var updated = runtime.Update(method, parameters);
            if (ReferenceEquals(updated, runtime)) return;
            runtime = updated;
        }
        Raise(new AgentCodexRuntimeChangedEvent());
    }
}
