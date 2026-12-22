using Myriagent.Agents;
using Myriagent.Hub;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 對話項目清單的索引（ItemIndex）：結果一律和整份掃描相同——在尾端加、整個清單換掉不必通知；移除、重排之後 Reset、就地換掉一項用 Replace。
/// 測試組件啟動時打開了 <see cref="ItemIndex.Verify"/>（每次查詢都和整份掃描比對），所以中樞的整批測試也在驗它
/// </summary>
public sealed class ItemIndexTests
{
    private static AgentChatItem Item(string id, AgentItemKind kind = AgentItemKind.Assistant, AgentItemStatus status = AgentItemStatus.Done, bool asMessage = false)
        => new() { Id = id, Kind = kind, Status = status, AnswerAsMessage = asMessage };

    private static bool Awaits(List<AgentChatItem> items)
        => items.Any(i => i.Status == AgentItemStatus.Waiting && i.Kind is AgentItemKind.Question or AgentItemKind.Approval or AgentItemKind.PlanApproval);

    private static int Waiting(List<AgentChatItem> items) => items.Count(i => i.Status == AgentItemStatus.Waiting && !i.AnswerAsMessage);

    [Fact]
    public void 測試組件一律打開比對()
    {
        ItemIndex.Verify.Should().BeTrue("TestEnvironment 的模組初始化打開：中樞的測試每次查詢都和整份掃描比對");
    }

    [Fact]
    public void 依id找_尾端加的項目接著看得到_找不到回null()
    {
        var index = new ItemIndex();
        var items = new List<AgentChatItem> { Item("a"), Item("b") };
        index.Find(items, "b").Should().BeSameAs(items[1]);
        index.Find(items, "x").Should().BeNull();
        index.Find(items, null).Should().BeNull();
        index.IndexOf(items, "a").Should().Be(0);

        items.Add(Item("c"));
        index.Find(items, "c").Should().BeSameAs(items[2]);
        index.IndexOf(items, "c").Should().Be(2);
        index.Find(new List<AgentChatItem>(), "a").Should().BeNull("換了一個清單：整份重來");
    }

    [Fact]
    public void 同一個id有兩個_單筆取前面那個_一批的每個都回()
    {
        var index = new ItemIndex();
        var items = new List<AgentChatItem> { Item("a"), Item("b"), Item("a"), Item("c") };
        index.Find(items, "a").Should().BeSameAs(items[0]);
        index.FindAll(items, new HashSet<string> { "c", "a" }).Should().Equal(items[0], items[2], items[3]);
    }

    [Fact]
    public void 一批id_照清單的順序_不在的略過()
    {
        var index = new ItemIndex();
        var items = Enumerable.Range(0, 50).Select(i => Item("i" + i)).ToList();
        index.FindAll(items, new HashSet<string> { "i40", "i3", "nope", "i17" }).Should().Equal(items[3], items[17], items[40]);
        index.FindAll(items, new HashSet<string>()).Should().BeEmpty();
    }

    [Fact]
    public void 等回應的卡片_加入_回答_改回可作答都跟著變()
    {
        var index = new ItemIndex();
        var items = new List<AgentChatItem> { Item("u", AgentItemKind.User), Item("t", AgentItemKind.Tool, AgentItemStatus.Running) };
        index.AwaitsUser(items).Should().BeFalse();
        index.WaitingCount(items).Should().Be(0);

        var question = Item("q", AgentItemKind.Question, AgentItemStatus.Waiting);
        items.Add(question);
        index.AwaitsUser(items).Should().BeTrue();
        index.WaitingCount(items).Should().Be(1);

        question.Status = AgentItemStatus.Done;
        index.AwaitsUser(items).Should().BeFalse();
        index.WaitingCount(items).Should().Be(0);

        // 回答被取消：同一張卡片改回等待中（卡片一直在候選裡，不必通知索引）
        question.Status = AgentItemStatus.Waiting;
        index.AwaitsUser(items).Should().BeTrue();

        // 改以下一則訊息回答的計畫確認：算等你回應，但不算等待中的項目數
        question.Status = AgentItemStatus.Done;
        items.Add(Item("p", AgentItemKind.PlanApproval, AgentItemStatus.Waiting, asMessage: true));
        index.AwaitsUser(items).Should().BeTrue();
        index.WaitingCount(items).Should().Be(0);
    }

    [Fact]
    public void 載入時就是等待中的其他種類也算進等待中的項目數()
    {
        var index = new ItemIndex();
        var items = new List<AgentChatItem> { Item("n", AgentItemKind.Notice, AgentItemStatus.Waiting), Item("a") };
        index.WaitingCount(items).Should().Be(1);
        index.AwaitsUser(items).Should().BeFalse("不是卡片");
    }

    [Fact]
    public void 移除後Reset_就地換掉用Replace_結果都和整份掃描相同()
    {
        var index = new ItemIndex();
        var items = new List<AgentChatItem>
        {
            Item("a"), Item("q", AgentItemKind.Approval, AgentItemStatus.Waiting), Item("b"), Item("c"),
        };
        index.AwaitsUser(items).Should().BeTrue();
        index.Find(items, "c").Should().BeSameAs(items[3]);

        items.RemoveAt(1);
        index.Reset();
        index.AwaitsUser(items).Should().BeFalse();
        index.IndexOf(items, "c").Should().Be(2);
        index.Find(items, "q").Should().BeNull();

        // 換掉最後一項（複本的串流更新）：同一個 id、不是卡片
        var newer = Item("c");
        index.Replace(items, 2, newer);
        items[2].Should().BeSameAs(newer);
        index.Find(items, "c").Should().BeSameAs(newer);
        items.Add(Item("d"));
        index.IndexOf(items, "d").Should().Be(3);

        // 換成等待中的卡片、再換成回答過的
        var card = Item("b", AgentItemKind.Question, AgentItemStatus.Waiting);
        index.Replace(items, 1, card);
        index.AwaitsUser(items).Should().BeTrue();
        index.WaitingCount(items).Should().Be(1);
        index.Replace(items, 1, Item("b", AgentItemKind.Question));
        index.AwaitsUser(items).Should().BeFalse();
        index.Replace(items, 1, Item("b"));
        index.WaitingCount(items).Should().Be(0);

        // 換成另一個 id
        index.Replace(items, 0, Item("z"));
        index.Find(items, "a").Should().BeNull();
        index.IndexOf(items, "z").Should().Be(0);
    }

    [Fact]
    public void 沒有Reset的移除_尾端的邊界變了照樣發現()
    {
        var index = new ItemIndex();
        var items = new List<AgentChatItem> { Item("a"), Item("b"), Item("c") };
        index.Find(items, "c").Should().NotBeNull();
        index.AwaitsUser(items).Should().BeFalse();

        // 回溯：移除最後兩項、再加新的
        items.RemoveRange(1, 2);
        items.Add(Item("q", AgentItemKind.Question, AgentItemStatus.Waiting));
        index.Find(items, "c").Should().BeNull();
        index.IndexOf(items, "q").Should().Be(1);
        index.AwaitsUser(items).Should().BeTrue();

        // 清空重放
        items.Clear();
        index.AwaitsUser(items).Should().BeFalse();
        index.Find(items, "q").Should().BeNull();
        items.AddRange([Item("x"), Item("y")]);
        index.IndexOf(items, "y").Should().Be(1);
    }

    [Fact]
    public void 項目的id被改過_退回整份掃描_結果仍然正確()
    {
        var index = new ItemIndex();
        var items = new List<AgentChatItem> { Item("a"), Item("b") };
        index.Find(items, "b").Should().NotBeNull();
        items[1].Id = "renamed";
        index.Find(items, "b").Should().BeNull();
        index.Find(items, "renamed").Should().BeSameAs(items[1]);
        index.IndexOf(items, "renamed").Should().Be(1);
    }

    [Fact]
    public void 隨機操作_每一步都和整份掃描相同()
    {
        var random = new Random(20261209);
        var index = new ItemIndex();
        var items = new List<AgentChatItem>();
        var next = 0;
        AgentChatItem Fresh(string? id = null)
        {
            var kind = (AgentItemKind)random.Next(0, 10);
            var status = random.Next(4) == 0 ? AgentItemStatus.Waiting : random.Next(3) == 0 ? AgentItemStatus.Running : AgentItemStatus.Done;
            return Item(id ?? "r" + next++, kind, status, asMessage: random.Next(5) == 0);
        }

        for (var step = 0; step < 4000; step++)
        {
            switch (random.Next(12))
            {
                case 0 when items.Count > 0:
                    items.RemoveAt(random.Next(items.Count));
                    index.Reset();
                    break;
                case 1 when items.Count > 0:
                {
                    var at = random.Next(items.Count);
                    index.Replace(items, at, Fresh(random.Next(4) == 0 ? null : items[at].Id));
                    break;
                }
                case 2 when items.Count > 0:
                {
                    // 卡片的狀態就地改（回答、改回可作答）
                    var card = items.FirstOrDefault(i => i.Kind is AgentItemKind.Question or AgentItemKind.Approval or AgentItemKind.PlanApproval);
                    if (card is not null)
                        card.Status = card.Status == AgentItemStatus.Waiting ? AgentItemStatus.Done : AgentItemStatus.Waiting;
                    break;
                }
                case 3 when items.Count > 2 && random.Next(20) == 0:
                    items = items.OrderBy(_ => random.Next()).ToList();   // 整個清單換掉
                    break;
                default:
                    items.Add(Fresh());
                    break;
            }

            index.AwaitsUser(items).Should().Be(Awaits(items));
            index.WaitingCount(items).Should().Be(Waiting(items));
            var probe = random.Next(3) == 0 || items.Count == 0 ? "r" + random.Next(next + 3) : items[random.Next(items.Count)].Id;
            index.Find(items, probe).Should().BeSameAs(items.FirstOrDefault(i => i.Id == probe));
            index.IndexOf(items, probe).Should().Be(items.FindIndex(i => i.Id == probe));
            var ids = new HashSet<string>(Enumerable.Range(0, random.Next(4)).Select(_ => "r" + random.Next(next + 1)));
            index.FindAll(items, ids).Should().Equal(items.Where(i => ids.Contains(i.Id)));
        }
    }

    /// <summary>執行中、等待中、做完的計畫、在不在清單裡：Verify 開著，每次查詢都和整份掃描比對，不一樣就丟例外</summary>
    [Fact]
    public void 執行中與計畫_亂數增刪換改_結果都和整份掃描相同()
    {
        var random = new Random(1222);
        var index = new ItemIndex();
        var items = new List<AgentChatItem>();
        var kinds = new[] { AgentItemKind.Assistant, AgentItemKind.Tool, AgentItemKind.Question, AgentItemKind.Notice };
        var statuses = new[] { AgentItemStatus.Running, AgentItemStatus.Done, AgentItemStatus.Failed };
        for (var step = 0; step < 4000; step++)
        {
            switch (random.Next(12))
            {
                case < 6:
                    var added = Item("i" + step, kinds[random.Next(kinds.Length)], statuses[random.Next(statuses.Length)]);
                    if (added.Kind == AgentItemKind.Tool && random.Next(6) == 0)
                        (added.ToolKind, added.Text) = ("plan", random.Next(2) == 0 ? "計畫" : " ");
                    items.Add(added);
                    break;
                case < 9 when items.Count > 0:
                    // 改狀態：畫面更新（MarkItemDirty）會告訴索引
                    var changed = items[random.Next(items.Count)];
                    changed.Status = statuses[random.Next(statuses.Length)];
                    index.NoteRunning(changed);
                    break;
                case 9 when items.Count > 0:
                    var at = random.Next(items.Count);
                    index.Replace(items, at, Item(items[at].Id, items[at].Kind, statuses[random.Next(statuses.Length)]));
                    break;
                case 10 when items.Count > 0:
                    items.RemoveAt(random.Next(items.Count));
                    index.Reset();
                    break;
                case 11 when random.Next(200) == 0:
                    items = new List<AgentChatItem>(items);
                    break;
            }

            index.Running(items).Should().Equal(items.Where(i => i.Status == AgentItemStatus.Running));
            index.Waiting(items).Should().BeEmpty();
            index.HasFinishedPlan(items).Should().Be(items.Any(i => i.Kind == AgentItemKind.Tool && i.ToolKind == "plan" && i.Status == AgentItemStatus.Done && !string.IsNullOrWhiteSpace(i.Text)));
            var probe = items.Count > 0 && random.Next(2) == 0 ? items[random.Next(items.Count)] : Item("i" + random.Next(step + 1));
            index.Contains(items, probe).Should().Be(items.Contains(probe));
        }
    }

    [Fact]
    public void 等待中與執行中_走訪時可以改狀態()
    {
        var index = new ItemIndex();
        var items = new List<AgentChatItem>
        {
            Item("a", AgentItemKind.Tool, AgentItemStatus.Running), Item("q", AgentItemKind.Question, AgentItemStatus.Waiting),
            Item("b", AgentItemKind.Tool, AgentItemStatus.Running), Item("p", AgentItemKind.PlanApproval, AgentItemStatus.Waiting, asMessage: true),
        };
        foreach (var item in index.Running(items))
            item.Status = AgentItemStatus.Done;
        foreach (var item in index.Waiting(items))
            item.Status = AgentItemStatus.Failed;
        index.Running(items).Should().BeEmpty();
        index.Waiting(items).Should().BeEmpty();
        index.Contains(items, null).Should().BeFalse();
        index.Contains(items, Item("a")).Should().BeFalse("比的是同一個物件");
    }
}
