namespace MyriagentHubUpdater;

/// <summary>裝一版的結果</summary>
internal enum ApplyOutcome
{
    /// <summary>新版在跑、健康檢查通過（或本來就是這一版）</summary>
    Installed,

    /// <summary>還沒動到服務就停下（檢查沒過、空間不夠…）：原本的照常執行</summary>
    Refused,

    /// <summary>新版沒通過健康檢查，已經換回原本那一版（第一次安裝時是停在沒有執行）</summary>
    RolledBack,

    /// <summary>退不回去、狀態不明：要人處理</summary>
    Broken,
}

/// <param name="Retry">不是新版的問題（例如備份途中磁碟出錯）：下次照樣再試這一版</param>
internal sealed record ApplyResult(ApplyOutcome Outcome, string Detail, bool Retry = false);

/// <summary>第一次安裝（與之後改網域）的設定</summary>
/// <param name="Domain">null＝沿用設定檔裡的</param>
/// <param name="Email">null＝不改</param>
internal sealed record SetupRequest(string? Domain, string? Email, int? Port);

/// <summary>依作業系統不同的部分。全部以系統管理員（root）執行</summary>
internal interface IHubPlatform
{
    /// <summary>是不是系統管理員（root）</summary>
    bool IsElevated { get; }

    /// <summary>目前安裝的是哪一版；沒裝回 null</summary>
    string? CurrentRelease { get; }

    /// <summary>
    /// 安裝時放套件的資料夾：只有系統管理員寫得進去（第一次安裝時程式資料夾還沒建好、沒有收權限）。驗過之後到使用之間不會被別人換掉。用完由呼叫的一方刪
    /// </summary>
    string CreatePrivateFolder();

    /// <summary>
    /// 服務帳號、資料夾與權限、設定檔、服務的登記、防火牆：每一步先看現況，重跑是安全的。服務這時還不啟動。
    /// 設定檔的內容沒變就不重寫：<see cref="Apply"/> 靠它的修改時間看服務啟動之後有沒有改過設定
    /// </summary>
    void Prepare(HubPackage package, SetupRequest request, ISetupLog log);

    /// <summary>更新時也要先 <see cref="Prepare"/>（Mac 的服務定義檔跟著版本走；Windows 的服務登記不變、重做一次權限很慢）</summary>
    bool PrepareOnUpdate { get; }

    /// <summary>
    /// 換到這一版：預檢、停止、備份資料庫、切換、啟動、健康檢查、失敗自動退回。本來就是這一版時，沒在執行、不正常、
    /// 或啟動之後改過設定的重新啟動，其他的什麼都不做
    /// </summary>
    ApplyResult Apply(HubPackage package, ISetupLog log);

    /// <summary>登記定時叫 <c>tick</c> 的系統排程（與 Windows「應用程式」裡的移除項目）。每次更新之後也重做一次</summary>
    void RegisterSchedule(string version, ISetupLog log);

    /// <summary>停止並移除服務、排程與程式；<paramref name="deleteData"/> 才連資料一起刪</summary>
    void Uninstall(bool deleteData, ISetupLog log);
}

/// <summary>進度與記錄：一份寫檔、一份給安裝畫面</summary>
internal interface ISetupLog
{
    /// <summary>大步驟（畫面上的進度，0～100）</summary>
    void Step(int percent, string text);

    void Info(string text);

    /// <summary>給安裝畫面的一項結果（<see cref="SetupLog.LoginKey"/>、<see cref="SetupLog.UrlKey"/>）：只在標準輸出，不寫進任何記錄檔（有第一次登入的密碼）</summary>
    void Tell(string key, string value);
}
