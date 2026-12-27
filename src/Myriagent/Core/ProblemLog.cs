using System.Runtime.InteropServices;
using System.Text;
using Myriagent.Diagnostics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.Core;

/// <summary>
/// 使用問題記錄（docs/problem-log.md；2026-12-27 使用者要求：記下使用者的使用問題，作為之後優化與修正之用）：
/// app 當掉、出錯、操作失敗、代理的一輪失敗、畫面停住時，在 <c>&lt;資料根目錄&gt;\logs\problems\yyyy-MM.jsonl</c> 記一筆。
/// <list type="bullet">
/// <item>只存在這台電腦，不會自動送出：使用者在設定頁自己匯出或回報。</item>
/// <item>寫下之前先遮蔽（<see cref="ProblemRedactor"/>）：不留對話內容、檔名、網址、帳戶與電腦名稱。</item>
/// <item>來源是記錄檔的警告與錯誤（<see cref="Log.Observer"/>）、中樞的錯誤提示與代理失敗、網頁回報、<see cref="UiStallWatch"/>。</item>
/// <item>同一個問題 30 分鐘內只寫一行，其餘累計次數；保留 90 天，單檔 2 MB（滿了換一個檔，每個月最多兩個）。</item>
/// </list>
/// 任何執行緒都能呼叫，寫檔與遮蔽在背景執行緒；程序結束時同步寫完（當掉前的那一筆最重要）
/// </summary>
internal sealed class ProblemLog : IDisposable
{
    public const long MaxFileBytes = 2L * 1024 * 1024;

    public const int RetentionDays = 90;

    /// <summary>排著還沒寫的不同問題最多這麼多種（一直出錯時不讓記憶體長大，多的不記）</summary>
    private const int MaxPending = 200;

    private const int MaxTracked = 1000;

    /// <summary>寫不進去（防毒、備份正開著檔）時馬上再試幾次：程序結束前的那一筆沒有下次</summary>
    private const int WriteAttempts = 4;

    internal static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(30);

    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly string directory;
    private readonly string version;
    private readonly TimeProvider time;
    private readonly object gate = new();
    private readonly object writeGate = new();
    private readonly List<Raw> pending = [];
    private readonly Dictionary<string, Raw> pendingByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Repeat> repeats = new(StringComparer.Ordinal);
    private readonly Queue<string> steps = new();

    /// <summary>寫不進去、下次再寫的（已經遮蔽過）；只在 writeGate 裡用</summary>
    private readonly List<ProblemEntry> unwritten = [];

    private bool flushing;
    private bool disposed;
    private DateTime lastCleanupDay;

    private sealed class Raw
    {
        public required DateTimeOffset At;
        public required string Kind;
        public required string Message;
        public string? Detail;
        public int Count = 1;
        public IReadOnlyList<string> Steps = [];
    }

    private sealed class Repeat
    {
        public DateTimeOffset WrittenAt;
        public required ProblemEntry Last;

        /// <summary>上次寫下之後又發生、還沒寫的次數</summary>
        public int Unwritten;
    }

    public ProblemLog(string directory, string version, ProblemRedactor redactor, TimeProvider? time = null)
    {
        this.directory = directory;
        this.version = version;
        Redactor = redactor;
        this.time = time ?? TimeProvider.System;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    /// <summary>這台電腦的遮蔽規則（匯出時另外加上帳戶名稱與對話標題）</summary>
    public ProblemRedactor Redactor { get; }

    public string Directory => directory;

    /// <summary>設定「記錄使用問題」；關掉時什麼都不記（已經記下的留著，使用者可以清除）</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>app 用的那一份：資料根目錄底下，換掉這台的資料夾、使用者與電腦名稱</summary>
    public static ProblemLog CreateDefault(string version, string? installRoot)
    {
        var redactor = new ProblemRedactor(
        [
            (AppPaths.Root, ProblemRedactor.DataMark),
            (installRoot, ProblemRedactor.ProgramMark),
            (AppContext.BaseDirectory, ProblemRedactor.ProgramMark),
            (Path.GetTempPath(), ProblemRedactor.TempMark),
            (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ProblemRedactor.HomeMark),
        ], [Environment.MachineName, Environment.UserName]);
        return new ProblemLog(AppPaths.ProblemLogDirectory, version, redactor) { Enabled = ReadEnabled(AppPaths.SettingsFile) };
    }

    /// <summary>設定還沒讀進來之前（啟動的前段）也照使用者關掉的那個設定；讀不到當成開著</summary>
    internal static bool ReadEnabled(string settingsFile)
    {
        try
        {
            return !File.Exists(settingsFile) || JObject.Parse(File.ReadAllText(settingsFile, Utf8)).GetValue(nameof(AppSettings.ProblemLog), StringComparison.OrdinalIgnoreCase) is not { Type: JTokenType.Boolean } value || value.Value<bool>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }

    /// <summary>使用者的一個操作（網頁指令的名稱）：問題發生時附上最近幾個，看得出是做了什麼之後壞的</summary>
    public void Step(string? command)
    {
        if (!Enabled || !ProblemLogRules.IsStep(command))
            return;
        lock (gate)
        {
            steps.Enqueue(command!);
            while (steps.Count > ProblemLogRules.MaxSteps)
                steps.Dequeue();
        }
    }

    public void Record(string kind, string? message, string? detail = null)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(message))
            return;
        // 遮蔽前先截一次：很長的訊息（工具輸出）不必整段拿去比對
        message = Cut(message, ProblemLogRules.MaxMessageLength * 3);
        var key = kind + "|" + message;
        lock (gate)
        {
            if (disposed)
                return;
            if (pendingByKey.TryGetValue(key, out var same))
            {
                same.Count++;
                return;
            }

            if (pending.Count >= MaxPending)
                return;
            var raw = new Raw { At = time.GetLocalNow(), Kind = kind, Message = message, Detail = detail is null ? null : Cut(detail, ProblemLogRules.MaxDetailLength * 3), Steps = steps.ToArray() };
            pending.Add(raw);
            pendingByKey[key] = raw;
            if (flushing)
                return;
            flushing = true;
        }

        ThreadPool.QueueUserWorkItem(_ => FlushInBackground());
    }

    /// <summary>立即寫完排著的（同步），連同只累計、還沒寫的次數</summary>
    public void Flush()
    {
        WritePending();
        WriteRepeats();
    }

    /// <summary>目前記下的問題，合併成一個問題一筆，最近的在前面（讀檔：在背景執行緒叫）</summary>
    public IReadOnlyList<ProblemGroup> Read()
    {
        Flush();
        List<ProblemEntry> entries = [];
        var oldest = time.GetLocalNow().AddDays(-RetentionDays);
        lock (writeGate)
        {
            foreach (var file in Files().OrderBy(f => f, StringComparer.Ordinal))
            {
                try
                {
                    foreach (var line in File.ReadLines(file, Utf8))
                    {
                        if (ProblemLogRules.Parse(line) is { } entry)
                            entries.Add(entry);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 這個檔讀不到就少這一份：在這裡記警告會再寫進同一份記錄
                }
            }

            entries.AddRange(unwritten);
        }

        // 一個月一個檔，整個檔過期了才刪：檔裡過期的那幾筆不列、不匯出
        entries.RemoveAll(e => e.At < oldest);

        return ProblemLogRules.Group(entries);
    }

    /// <summary>刪掉記下的全部；有檔案刪不掉時回 false</summary>
    public bool Clear()
    {
        lock (gate)
        {
            pending.Clear();
            pendingByKey.Clear();
        }

        lock (writeGate)
        {
            repeats.Clear();
            unwritten.Clear();
            var ok = true;
            foreach (var file in Files().ToList())
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ok = false;
                }
            }

            return ok;
        }
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        Flush();
        lock (gate)
            disposed = true;
    }

    /// <summary>報告開頭的環境：版本、系統、語言，沒有電腦名稱</summary>
    public static IReadOnlyList<(string Name, string Value)> DescribeEnvironment(string display, string? edition) =>
    [
        ("版本", edition is null ? display : $"{display}・{edition}"),
        ("系統", $"{RuntimeInformation.OSDescription}（{RuntimeInformation.OSArchitecture}）"),
        ("執行環境", RuntimeInformation.FrameworkDescription),
        ("處理器與記憶體", $"{Environment.ProcessorCount} 個執行緒、{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024.0 / 1024 / 1024:0} GB"),
    ];

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    private void OnProcessExit(object? sender, EventArgs e) => Flush();

    private IEnumerable<string> Files() => System.IO.Directory.Exists(directory) ? System.IO.Directory.EnumerateFiles(directory, "*.jsonl") : [];

    private void FlushInBackground()
    {
        try
        {
            WritePending();
        }
        finally
        {
            bool again;
            lock (gate)
            {
                again = pending.Count > 0;
                flushing = again;
            }

            if (again)
                ThreadPool.QueueUserWorkItem(_ => FlushInBackground());
        }
    }

    private void WritePending()
    {
        lock (writeGate)
        {
            List<Raw> batch;
            lock (gate)
            {
                if (pending.Count == 0)
                    return;
                batch = [.. pending];
                pending.Clear();
                pendingByKey.Clear();
            }

            List<ProblemEntry> lines = [];
            foreach (var raw in batch)
            {
                var message = ProblemLogRules.Clean(Redactor.Redact(raw.Message), ProblemLogRules.MaxMessageLength);
                if (message.Length == 0)
                    continue;
                var key = ProblemLogRules.Fingerprint(raw.Kind, message);
                if (repeats.TryGetValue(key, out var repeat) && raw.At - repeat.WrittenAt < RepeatWindow)
                {
                    repeat.Unwritten += raw.Count;
                    repeat.Last = repeat.Last with { At = raw.At };
                    continue;
                }

                var detail = ProblemLogRules.Clean(Redactor.Redact(raw.Detail), ProblemLogRules.MaxDetailLength, multiline: true);
                var entry = new ProblemEntry(raw.At, version, raw.Kind, message, detail.Length == 0 ? null : detail, raw.Count + (repeat?.Unwritten ?? 0), raw.Steps);
                lines.Add(entry);
                if (repeats.Count >= MaxTracked)
                {
                    WriteRepeats();
                    repeats.Clear();
                }

                repeats[key] = new Repeat { WrittenAt = raw.At, Last = entry };
            }

            Append(lines);
        }
    }

    private void WriteRepeats()
    {
        lock (writeGate)
        {
            List<ProblemEntry> lines = [];
            foreach (var repeat in repeats.Values.Where(r => r.Unwritten > 0))
            {
                // 細節已經寫過一次，只補次數與最後一次的時間
                lines.Add(repeat.Last with { Count = repeat.Unwritten, Detail = null, Steps = null });
                repeat.Unwritten = 0;
            }

            Append(lines);
        }
    }

    /// <summary>附加到這個月的檔；寫不進去的留著，下次有新的問題或結束時再寫（在這裡記警告會再走回來，所以什麼都不記）</summary>
    private void Append(List<ProblemEntry> entries)
    {
        entries = [.. unwritten, .. entries];
        unwritten.Clear();
        if (entries.Count == 0)
            return;
        foreach (var month in entries.GroupBy(e => ProblemLogRules.FileName(e.At)))
        {
            if (!TryAppend(month.Key, string.Concat(month.Select(e => ProblemLogRules.ToLine(e) + "\n"))))
                unwritten.AddRange(month);
        }

        // 一直寫不進去（磁碟滿、沒有權限）：留最新的
        if (unwritten.Count > MaxPending)
            unwritten.RemoveRange(0, unwritten.Count - MaxPending);
        if (lastCleanupDay != time.GetLocalNow().Date)
            Cleanup();
    }

    private bool TryAppend(string fileName, string text)
    {
        var path = Path.Combine(directory, fileName);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                System.IO.Directory.CreateDirectory(directory);
                Roll(path);
                // 別的程式正在讀（記事本、備份）也寫得進去
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.Write(Utf8.GetBytes(text));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= WriteAttempts)
                    return false;
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>滿了換一個檔；正被讀著改不了名就先接著寫，下次再換</summary>
    private static void Roll(string path)
    {
        try
        {
            Log.RollIfTooLarge(path, MaxFileBytes, Path.GetFileNameWithoutExtension(path) + ".1.jsonl");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Cleanup()
    {
        lastCleanupDay = time.GetLocalNow().Date;
        foreach (var file in Files().ToList())
        {
            try
            {
                if (File.GetLastWriteTime(file) < time.GetLocalNow().DateTime.AddDays(-RetentionDays))
                    File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 正被別的程式開著：明天再刪
            }
        }
    }
}
