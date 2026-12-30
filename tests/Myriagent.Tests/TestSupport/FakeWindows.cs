using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Tests.Hub;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.TestSupport;

/// <summary>多視窗的假視窗（完整視窗：主視窗或另外開的視窗）</summary>
internal sealed class FakeWindowView(string id, string key, bool primary) : FakeView(id), IWindowView
{
    public string WindowKey => key;

    public bool IsPrimaryWindow => primary;
}

internal sealed class FakeWindowHost : IWindowHost
{
    public List<(string Key, string? Source, bool AtCursor)> Opened { get; } = new();

    public List<string> Activated { get; } = new();

    public List<string> Closed { get; } = new();

    public List<string> Located { get; } = new();

    public TabDropTarget Drop { get; set; } = new(TabDropKind.None);

    public bool OpenResult { get; set; } = true;

    public bool OpenWindow(string key, string? sourceViewId, bool atCursor)
    {
        Opened.Add((key, sourceViewId, atCursor));
        return OpenResult;
    }

    public TabDropTarget LocateTabDrop(string sourceViewId)
    {
        Located.Add(sourceViewId);
        return Drop;
    }

    public void ActivateWindow(string viewId) => Activated.Add(viewId);

    public void CloseWindow(string viewId) => Closed.Add(viewId);

    /// <summary>中樞送來的各視窗外框（依序；只在 UI 執行緒寫）</summary>
    public List<IReadOnlyDictionary<string, WindowBorder>> Borders { get; } = new();

    public void UpdateWindowBorders(IReadOnlyDictionary<string, WindowBorder> borders)
        => Borders.Add(new Dictionary<string, WindowBorder>(borders));

    /// <summary>重新載入的 view（依序）</summary>
    public List<string> Reloaded { get; } = new();

    public void ReloadWindow(string viewId) => Reloaded.Add(viewId);

    /// <summary>以版面開的視窗（依序）</summary>
    public List<(string Key, JObject Layout, WindowPlacementInfo? Placement)> LayoutOpened { get; } = new();

    public bool OpenLayoutWindow(string key, JObject layout, WindowPlacementInfo? placement)
    {
        LayoutOpened.Add((key, layout, placement));
        return OpenResult;
    }

    /// <summary>開過的臨時對話獨立視窗（依序）；view id 依序是 quick-1、quick-2…</summary>
    public List<(string ViewId, string? Source, WindowPlacementInfo? Placement, bool? TopMost, bool Activate)> QuickOpened { get; } = new();

    public string? OpenQuickWindow(string? sourceViewId, WindowPlacementInfo? placement, bool? topMost, bool activate)
    {
        if (!OpenResult)
            return null;
        var id = $"quick-{QuickOpened.Count + 1}";
        QuickOpened.Add((id, sourceViewId, placement, topMost, activate));
        return id;
    }

    public List<(string ViewId, bool TopMost)> Pinned { get; } = new();

    public void SetQuickWindowTopMost(string viewId, bool topMost) => Pinned.Add((viewId, topMost));

    public int PlacementsRemembered { get; private set; }

    public void RememberWindowPlacements() => PlacementsRemembered++;
}
