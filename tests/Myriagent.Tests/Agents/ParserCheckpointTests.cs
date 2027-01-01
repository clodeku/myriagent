using System.Collections;
using System.Reflection;
using System.Text;
using Myriagent.Agents;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Agents;

/// <summary>
/// 一輪中途的檢查點（2027-01-01）：一輪跑十幾個小時、輸出超過主機留存的上限時，會話把檢查點往前移，連同解析器一輪之內的狀態一起記。
/// 還原的解析器要和沒有中斷過的完全一樣——這裡以反射看每一個欄位，新增欄位卻沒有放進檢查點的會在這裡變紅
/// </summary>
public sealed class ParserCheckpointTests
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static T RoundTrip<T>(T value) => JObject.Parse(JObject.FromObject(value!).ToString(Formatting.None)).ToObject<T>()!;

    [Fact]
    public void Claude_解析器的每一個欄位都進一輪中途的檢查點()
    {
        var parser = new ClaudeStreamParser();
        FillFields(parser);

        var restored = ClaudeStreamParser.FromCheckpoint(RoundTrip(parser.ExportCheckpoint(midTurn: true)));

        DumpFields(restored).Should().Be(DumpFields(parser), "新增的欄位要加進 ClaudeParserCheckpoint（跨輪）或 ClaudeParserTurnCheckpoint（一輪之內）");
    }

    [Fact]
    public void Codex_解析器的每一個欄位都進一輪中途的檢查點()
    {
        var parser = new CodexEventParser();
        FillFields(parser);

        var restored = CodexEventParser.FromCheckpoint(RoundTrip(parser.ExportCheckpoint(midTurn: true)));

        DumpFields(restored).Should().Be(DumpFields(parser), "新增的欄位要加進 CodexParserCheckpoint 或 CodexParserTurnCheckpoint");
    }

    [Fact]
    public void 一輪結束的檢查點不帶一輪之內的狀態()
    {
        new ClaudeStreamParser().ExportCheckpoint().Turn.Should().BeNull("上一版讀得懂、照舊重播");
        new CodexEventParser().ExportCheckpoint().Turn.Should().BeNull();
    }

    [Fact]
    public void Claude_在每一行之後換成還原的解析器_事件和沒有中斷過的一模一樣()
    {
        var lines = ClaudeTranscript();
        var whole = new ClaudeStreamParser();
        var expected = lines.Select(line => Describe(whole.Parse(line).Events)).ToList();
        expected.Should().Contain(e => e.Contains("AgentTextCompletedEvent")).And.Contain(e => e.Contains("AgentToolCompletedEvent")).And.Contain(e => e.Contains("AgentTokenUsageEvent"));

        for (int cut = 1; cut < lines.Count; cut++)
        {
            var before = new ClaudeStreamParser();
            foreach (var line in lines.Take(cut))
                before.Parse(line);
            var after = ClaudeStreamParser.FromCheckpoint(RoundTrip(before.ExportCheckpoint(midTurn: true)));

            lines.Skip(cut).Select(line => Describe(after.Parse(line).Events)).Should().Equal(expected.Skip(cut), $"在第 {cut} 行之後換的");
            DumpFields(after).Should().Be(DumpFields(whole), $"在第 {cut} 行之後換的");
        }
    }

    [Fact]
    public void Codex_在每一行之後換成還原的解析器_事件和沒有中斷過的一模一樣()
    {
        var lines = CodexTranscript();
        var whole = new CodexEventParser();
        var expected = lines.Select(line => Describe(whole.Parse(line, "main").Events)).ToList();
        expected.Should().Contain(e => e.Contains("codex-child:sub:2"), "子代理的第二張卡");

        for (int cut = 1; cut < lines.Count; cut++)
        {
            var before = new CodexEventParser();
            foreach (var line in lines.Take(cut))
                before.Parse(line, "main");
            var after = CodexEventParser.FromCheckpoint(RoundTrip(before.ExportCheckpoint(midTurn: true)));

            lines.Skip(cut).Select(line => Describe(after.Parse(line, "main").Events)).Should().Equal(expected.Skip(cut), $"在第 {cut} 行之後換的");
        }
    }

    [Fact]
    public void Codex_改檔項目做完就拿掉_差異不整個程序期間都留著()
    {
        var parser = new CodexEventParser();
        parser.Parse(Codex("item/started", new JObject { ["threadId"] = "main", ["item"] = FileChange("fc", "inProgress") }), "main");
        parser.Parse(Codex("item/started", new JObject { ["threadId"] = "sub", ["item"] = FileChange("fs", "inProgress") }), "main");
        parser.GetFileChange("fc").Path.Should().Be(@"C:\w\a.txt", "核准卡在改檔開始之後、做完之前要顯示差異");
        parser.GetFileChange("fs").Path.Should().Be(@"C:\w\a.txt");

        parser.Parse(Codex("item/completed", new JObject { ["threadId"] = "main", ["item"] = FileChange("fc", "completed") }), "main")
            .Events.OfType<AgentToolCompletedEvent>().Should().ContainSingle();
        parser.Parse(Codex("item/completed", new JObject { ["threadId"] = "sub", ["item"] = FileChange("fs", "completed") }), "main");

        parser.ExportCheckpoint(midTurn: true).Turn!.FileChanges.Should().BeEmpty();
    }

    // ── 腳本 ──

    private static List<string> ClaudeTranscript()
    {
        static string J(object value) => JsonConvert.SerializeObject(value);
        static string Event(object ev) => J(new { type = "stream_event", @event = ev, parent_tool_use_id = (string?)null });
        static object Usage(int input, int output) => new { input_tokens = input, output_tokens = output, cache_read_input_tokens = 5, cache_creation_input_tokens = 7 };
        return new List<string>
        {
            J(new { type = "system", subtype = "init", session_id = "s1", model = "claude-x", tools = new[] { "Bash" } }),
            Event(new { type = "message_start", message = new { id = "m1", model = "claude-x", usage = Usage(100, 1) } }),
            Event(new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "" } }),
            Event(new { type = "content_block_delta", index = 0, delta = new { type = "thinking_delta", thinking = "想一下" } }),
            Event(new { type = "content_block_stop", index = 0 }),
            Event(new { type = "content_block_start", index = 1, content_block = new { type = "text", text = "" } }),
            Event(new { type = "content_block_delta", index = 1, delta = new { type = "text_delta", text = "前半，" } }),
            Event(new { type = "content_block_delta", index = 1, delta = new { type = "text_delta", text = "後半" } }),
            Event(new { type = "content_block_stop", index = 1 }),
            J(new { type = "assistant", uuid = "u1", parent_tool_use_id = (string?)null, message = new { id = "m1", role = "assistant", model = "claude-x", content = new object[] { new { type = "text", text = "前半，後半" } } } }),
            Event(new { type = "content_block_start", index = 2, content_block = new { type = "tool_use", id = "t1", name = "Bash", input = new { } } }),
            Event(new { type = "content_block_delta", index = 2, delta = new { type = "input_json_delta", partial_json = "{\"command\":\"npm run build\"}" } }),
            Event(new { type = "content_block_stop", index = 2 }),
            J(new { type = "assistant", uuid = "u2", parent_tool_use_id = (string?)null, message = new { id = "m1", role = "assistant", model = "claude-x", content = new object[] { new { type = "tool_use", id = "t1", name = "Bash", input = new { command = "npm run build" } } } } }),
            Event(new { type = "message_delta", delta = new { stop_reason = "tool_use" }, usage = Usage(100, 40) }),
            Event(new { type = "message_stop" }),
            J(new { type = "system", subtype = "task_started", task_id = "bg1", tool_use_id = "t1", task_type = "local_bash", is_backgrounded = false, description = "建置" }),
            J(new { type = "system", subtype = "api_retry", attempt = 1, max_retries = 10, retry_delay_ms = 500, error_status = 529, error = "overloaded" }),
            J(new { type = "user", parent_tool_use_id = (string?)null, message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "t1", content = "built ok", is_error = false } } } }),
            Event(new { type = "message_start", message = new { id = "m2", model = "claude-x", usage = Usage(200, 1) } }),
            J(new { type = "assistant", uuid = "u3", parent_tool_use_id = (string?)null, message = new { id = "m2", role = "assistant", model = "claude-x", content = new object[] { new { type = "tool_use", id = "a1", name = "Agent", input = new { description = "查資料", prompt = "去查", subagent_type = "Explore" } }, new { type = "tool_use", id = "td1", name = "TaskCreate", input = new { subject = "第一步", activeForm = "做第一步" } }, new { type = "tool_use", id = "w1", name = "Write", input = new { file_path = @"C:\w\b.md", content = "x" } } } } }),
            J(new { type = "assistant", uuid = "s1", parent_tool_use_id = "a1", message = new { id = "sm1", role = "assistant", model = "claude-y", content = new object[] { new { type = "tool_use", id = "st1", name = "Bash", input = new { command = "ls" } } } } }),
            J(new { type = "system", subtype = "task_started", task_id = "sub-bg", tool_use_id = "st1", task_type = "local_bash", is_backgrounded = true, description = "ls" }),
            J(new { type = "user", parent_tool_use_id = "a1", message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "st1", content = "a b c", is_error = false } } } }),
            J(new { type = "system", subtype = "permission_denied", tool_use_id = "w1", tool_name = "Write", message = "不行" }),
            J(new { type = "user", parent_tool_use_id = (string?)null, message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "td1", content = "Task #1 created successfully: 第一步", is_error = false } } } }),
            J(new { type = "user", parent_tool_use_id = (string?)null, message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "w1", content = "File created", is_error = false }, new { type = "tool_result", tool_use_id = "a1", content = "查好了", is_error = false } } } }),
            J(new { type = "rate_limit_event", rate_limit_info = new { status = "rejected", rateLimitType = "five_hour", resetsAt = 1798790400 } }),
            Event(new { type = "message_start", message = new { id = "m3", model = "claude-x", usage = Usage(300, 1) } }),
            Event(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } }),
            Event(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "做完了" } }),
            Event(new { type = "content_block_stop", index = 0 }),
            J(new { type = "assistant", uuid = "u4", parent_tool_use_id = (string?)null, message = new { id = "m3", role = "assistant", model = "claude-x", content = new object[] { new { type = "text", text = "做完了" } } } }),
            Event(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = Usage(300, 9) }),
            J(new { type = "result", subtype = "success", is_error = false, result = "做完了", duration_ms = 10, usage = Usage(600, 50), modelUsage = new Dictionary<string, object> { ["claude-x"] = new { inputTokens = 700, outputTokens = 60, cacheReadInputTokens = 15, cacheCreationInputTokens = 21, contextWindow = 200000 } } }),
        };
    }

    private static string Codex(string method, JObject parameters) => new JObject { ["method"] = method, ["params"] = parameters }.ToString(Formatting.None);

    private static JObject FileChange(string id, string status) => new()
    {
        ["type"] = "fileChange",
        ["id"] = id,
        ["status"] = status,
        ["changes"] = new JArray { new JObject { ["path"] = @"C:\w\a.txt", ["diff"] = "@@ -1 +1 @@\n-a\n+b\n", ["kind"] = new JObject { ["type"] = "update" } } },
    };

    private static List<string> CodexTranscript()
    {
        static JObject Of(string thread, params (string, JToken)[] more)
        {
            var o = new JObject { ["threadId"] = thread };
            foreach (var (key, value) in more)
                o[key] = value;
            return o;
        }
        static JObject Tokens(int input, int output) => new() { ["last"] = Count(input, output), ["total"] = Count(input * 2, output * 2) };
        static JObject Count(int input, int output) => new() { ["inputTokens"] = input, ["outputTokens"] = output, ["cachedInputTokens"] = 1, ["totalTokens"] = input + output };
        static JObject Message(string id, string text) => new() { ["type"] = "agentMessage", ["id"] = id, ["text"] = text };
        static JObject Child(string kind) => new() { ["type"] = "subAgentActivity", ["id"] = "sa-" + kind, ["kind"] = kind, ["agentThreadId"] = "sub", ["agentPath"] = "helper", ["model"] = "gpt-sub" };
        return new List<string>
        {
            Codex("turn/started", Of("main", ("turn", new JObject { ["id"] = "turn-1" }))),
            Codex("item/started", Of("main", ("item", FileChange("fc", "inProgress")))),
            Codex("item/completed", Of("main", ("item", FileChange("fc", "completed")))),
            Codex("item/started", Of("main", ("item", Child("started")))),
            Codex("turn/started", Of("sub", ("turn", new JObject { ["id"] = "sub-1" }))),
            Codex("item/agentMessage/delta", Of("sub", ("itemId", "sm1"), ("delta", "子代理說話"))),
            Codex("item/completed", Of("sub", ("item", Message("sm1", "子代理說話")))),
            Codex("thread/tokenUsage/updated", Of("sub", ("tokenUsage", Tokens(30, 3)))),
            Codex("turn/completed", Of("sub", ("turn", new JObject { ["id"] = "sub-1", ["status"] = "completed" }))),
            Codex("thread/tokenUsage/updated", Of("main", ("tokenUsage", Tokens(100, 10)))),
            Codex("error", Of("main", ("willRetry", true), ("error", new JObject { ["message"] = "reconnecting" }))),
            Codex("item/started", Of("main", ("item", Child("interacted")))),
            Codex("item/agentMessage/delta", Of("main", ("itemId", "m1"), ("delta", "前半"))),
            Codex("error", Of("main", ("willRetry", true), ("error", new JObject { ["message"] = "reconnecting" }))),
            Codex("thread/tokenUsage/updated", Of("main", ("tokenUsage", Tokens(150, 20)))),
            Codex("item/agentMessage/delta", Of("main", ("itemId", "m1"), ("delta", "後半"))),
            Codex("item/completed", Of("main", ("item", Message("m1", "前半後半")))),
            Codex("error", Of("main", ("willRetry", false), ("error", new JObject { ["message"] = "壞了" }))),
            Codex("turn/completed", Of("main", ("turn", new JObject { ["id"] = "turn-1", ["status"] = "failed" }))),
        };
    }

    private static string Describe(IEnumerable<AgentEvent> events)
        => string.Join("\n", events.Select(e => e.GetType().Name + " " + JsonConvert.SerializeObject(e)));

    // ── 反射：把每個欄位填成不是預設值的東西、把每個欄位寫成文字 ──

    private static void FillFields(object target)
    {
        foreach (var field in target.GetType().GetFields(Fields))
        {
            if (typeof(IDictionary).IsAssignableFrom(field.FieldType) || IsSet(field.FieldType) || typeof(ICollection).IsAssignableFrom(field.FieldType))
            {
                var collection = field.GetValue(target) ?? Activator.CreateInstance(field.FieldType)!;
                AddOne(collection, field.FieldType);
                if (field.GetValue(target) == null)
                    field.SetValue(target, collection);
            }
            else
            {
                field.SetValue(target, Make(field.FieldType));
            }
        }
    }

    private static bool IsSet(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>);

    /// <summary>都用同一個鍵：成對的集合與佇列（最近的工具呼叫…）才會一致</summary>
    private static void AddOne(object collection, Type type)
    {
        var arguments = type.GetGenericArguments();
        if (collection is IDictionary dictionary)
            dictionary[Make(arguments[0])!] = Make(arguments[1]);
        else
            (type.GetMethod("Add", arguments) ?? type.GetMethod("Enqueue", arguments))!.Invoke(collection, new[] { Make(arguments[0]) });
    }

    private static object? Make(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string))
            return "k1";
        if (type == typeof(bool))
            return true;
        if (type == typeof(int))
            return 7;
        if (type == typeof(long))
            return 7L;
        if (type == typeof(double))
            return 1.5;
        if (type == typeof(long[]))
            return new long[] { 1, 2, 3, 4 };
        if (type == typeof(DateTimeOffset))
            return DateTimeOffset.FromUnixTimeMilliseconds(1_798_790_400_000);
        if (type == typeof(JObject))
            return new JObject { ["type"] = "fileChange" };
        if (type == typeof(StringBuilder))
            return new StringBuilder("text");
        if (type.IsEnum)
            return Enum.GetValues(type).GetValue(Enum.GetValues(type).Length - 1);
        if (type.GetConstructor(Type.EmptyTypes) is { } plain)
        {
            var made = plain.Invoke(null);
            if (made is ICollection or IEnumerable)
                return made;
            foreach (var field in type.GetFields(Fields))
            {
                if (field.GetValue(made) is StringBuilder text)
                    text.Append("text");
                else if (field.GetValue(made) is { } inner && inner is IEnumerable and not string)
                    AddOne(inner, field.FieldType);
                else
                    // 做完的子代理不帶過程：填成還沒做完的
                    field.SetValue(made, field.Name == "Completed" ? false : Make(field.FieldType));
            }
            return made;
        }
        var constructor = type.GetConstructors(Fields).Where(c => c.GetParameters() is not [{ } only] || only.ParameterType != type).OrderByDescending(c => c.GetParameters().Length).First();
        return constructor.Invoke(constructor.GetParameters().Select(p => Make(p.ParameterType)).ToArray());
    }

    private static string DumpFields(object target)
        => string.Join("\n", target.GetType().GetFields(Fields).OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => $"{f.Name} = {Dump(f.GetValue(target))}"));

    private static string Dump(object? value) => value switch
    {
        null => "null",
        string text => JsonConvert.ToString(text),
        StringBuilder text => JsonConvert.ToString(text.ToString()),
        DateTimeOffset time => time.ToUnixTimeMilliseconds().ToString(),
        JToken token => token.ToString(Formatting.None),
        // 有順序的待辦照順序比，其他的字典與集合不看順序
        IDictionary map => "{" + string.Join(", ", Sorted(map.Keys.Cast<object>().Select(k => $"{k}: {Dump(map[k])}"), !map.GetType().Name.StartsWith("OrderedDictionary", StringComparison.Ordinal))) + "}",
        IEnumerable list => "[" + string.Join(", ", Sorted(list.Cast<object?>().Select(Dump), IsSet(list.GetType()))) + "]",
        _ when value.GetType().IsPrimitive || value.GetType().IsEnum => value.ToString()!,
        _ => "(" + string.Join(", ", value.GetType().GetFields(Fields).Select(f => $"{f.Name}={Dump(f.GetValue(value))}")) + ")",
    };

    private static IEnumerable<string> Sorted(IEnumerable<string> values, bool sort) => sort ? values.OrderBy(v => v, StringComparer.Ordinal) : values;
}
