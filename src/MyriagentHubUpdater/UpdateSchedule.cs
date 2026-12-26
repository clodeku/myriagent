namespace MyriagentHubUpdater;

/// <summary>這次被叫起來要做什麼</summary>
internal enum TickAction
{
    None,

    /// <summary>只查有沒有新版（自動更新關著：讓 Hub 網頁說得出有新版）</summary>
    Check,

    /// <summary>查，有新版就裝</summary>
    Update,
}

/// <summary>系統排程每隔一段時間叫一次，這裡決定要不要做事：平常只在凌晨換版（換版時 Hub 會停幾十秒，各電腦自己重新連上）</summary>
internal static class UpdateSchedule
{
    /// <summary>自動更新的時段（本機時間）：每日備份是 03:30，錯開</summary>
    public const int WindowStartHour = 4;

    public const int WindowEndHour = 6;

    /// <summary>同一天只做一次</summary>
    private static readonly TimeSpan OncePerNight = TimeSpan.FromHours(20);

    /// <summary>這台晚上都關機：超過這麼久沒檢查，白天也做</summary>
    private static readonly TimeSpan Overdue = TimeSpan.FromHours(36);

    /// <summary>上次失敗（多半是網路）之後隔多久再試</summary>
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);

    public static TickAction Decide(DateTimeOffset now, UpdaterState state, UpdateRequest? request)
    {
        if (request?.Action == UpdateRequest.Now)
            return TickAction.Update;
        var sinceCheck = Since(now, state.CheckedAt);
        if (sinceCheck < OncePerNight || Since(now, state.TriedAt) < RetryAfterFailure)
            return TickAction.None;
        if (!state.Auto)
            return TickAction.Check;
        return now.Hour is >= WindowStartHour and < WindowEndHour || sinceCheck > Overdue ? TickAction.Update : TickAction.None;
    }

    /// <summary>沒有紀錄、時鐘被往回調（紀錄在未來）都當成很久以前</summary>
    private static TimeSpan Since(DateTimeOffset now, long? at)
        => at is { } ms && now.ToUnixTimeMilliseconds() - ms is >= 0 and var elapsed ? TimeSpan.FromMilliseconds(elapsed) : TimeSpan.MaxValue;
}
