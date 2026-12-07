namespace Myriagent.Core;

/// <summary>
/// 在一條專用的背景執行緒寫檔：UI 執行緒只準備好內容（快照、序列化好的位元組）交過來，寫暫存檔、落盤（FlushFileBuffers）與換檔都在這裡。
/// 落盤要等磁碟把資料真的寫進去：平常幾毫秒，代理在跑建置、搬大檔時同一顆磁碟很忙，一次可能等上好幾秒
/// （2026-12-08：磁碟忙的時候，維護計時器在 UI 執行緒寫 usage-segments\open.json 可能卡上好幾秒，所有視窗跟著停住；一輪開始、結束時同步寫
/// 很大的 items.json 每次也要幾百毫秒）。
/// <list type="bullet">
/// <item>鍵（檔案的完整路徑）：同一個鍵只留最新的一份——還沒開始寫的被換成新的內容，排的位置不變（先排的先寫）。</item>
/// <item>群組（對話 id；其他檔以鍵當群組）：同一組一次只有一個執行緒在寫。整組作廢（<see cref="Forget(string, TimeSpan?)"/>：刪掉對話）、
/// 整組現在就寫完（<see cref="Settle"/>：搬進回收區、要讀回剛寫的檔之前）。</item>
/// <item>寫的時候資料夾不在了（對話刪掉或搬進回收區）照樣是 <see cref="DirectoryNotFoundException"/>：略過、不算失敗。建不建資料夾由寫的那一方決定
/// （對話資料夾裡的檔一律不建：只有幾個檔的資料夾會讓刪掉的對話在下次啟動「還原」回來）。</item>
/// <item>失敗時呼叫那一筆自己的回報（在寫的那條執行緒上；呼叫端自己回 UI 執行緒）。</item>
/// </list>
/// 同一個檔不能一邊排在這裡、一邊在別處直接寫（兩邊搶同一個暫存檔，較舊的內容還可能晚到）：要直接寫之前先 <see cref="ForgetKey"/>。
/// 結束 app 時：<see cref="Drain"/> 等排著的寫完，還沒寫完的以 <see cref="SettleAll"/> 在呼叫端寫，最後 <see cref="Dispose"/>（之後排的不收，
/// <see cref="Enqueue"/> 回 false，呼叫端照舊同步寫）
/// </summary>
internal class BackgroundFileWriter : IDisposable
{
    private sealed class Job
    {
        public Job(string key, string group, long seq, Action write, Action<Exception>? failed)
        {
            Key = key;
            Group = group;
            Seq = seq;
            Write = write;
            Failed = failed;
        }

        public string Key { get; }

        public string Group { get; }

        /// <summary>第一次排進來的順序（換成新的內容時不變）</summary>
        public long Seq { get; }

        public Action Write { get; set; }

        public Action<Exception>? Failed { get; set; }
    }

    private readonly object gate = new();
    private readonly string threadName;
    private readonly Dictionary<string, Job> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(string Key, long Seq)> order = new();

    /// <summary>正在寫的群組與鍵（背景執行緒或 <see cref="Settle"/>、<see cref="SettleAll"/> 的呼叫端）</summary>
    private readonly HashSet<string> busyGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> busyKeys = new(StringComparer.OrdinalIgnoreCase);
    private Thread? thread;
    private long nextSeq;
    private bool disposed;

    public BackgroundFileWriter(string threadName = "背景存檔")
    {
        this.threadName = threadName;
    }

    /// <summary>測試用：寫了幾份（含失敗的、在呼叫端補寫的）</summary>
    internal int Written { get; private set; }

    /// <summary>測試用：背景執行緒的 ManagedThreadId（還沒寫過是 null）</summary>
    internal int? WorkerThreadId { get; private set; }

    /// <summary>
    /// 排一筆要寫的：<paramref name="key"/> 還沒開始寫的那筆換成這筆（位置不變）。第一次呼叫時開背景執行緒。
    /// 已經 <see cref="Dispose"/> 回 false（不收；呼叫端自己同步寫）
    /// </summary>
    /// <param name="group">同一組一次只寫一個、可以整組作廢或補寫；null＝以鍵當群組</param>
    /// <param name="write">實際寫檔（背景執行緒或補寫的呼叫端執行）；資料夾不在了丟 DirectoryNotFoundException 就好</param>
    /// <param name="failed">寫入失敗時呼叫（在寫的那條執行緒上）；null＝只記錄</param>
    public bool Enqueue(string key, string? group, Action write, Action<Exception>? failed = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(write);
        lock (gate)
        {
            if (disposed)
                return false;
            if (pending.TryGetValue(key, out var existing))
            {
                existing.Write = write;
                existing.Failed = failed;
            }
            else
            {
                var job = new Job(key, group ?? key, ++nextSeq, write, failed);
                pending[key] = job;
                order.Enqueue((key, job.Seq));
            }
            if (thread is null)
            {
                thread = new Thread(Loop) { IsBackground = true, Name = threadName };
                thread.Start();
            }
            Monitor.PulseAll(gate);
            return true;
        }
    }

    /// <summary>這一組還有排著或正在寫的</summary>
    public bool IsPending(string group)
    {
        lock (gate)
            return busyGroups.Contains(group) || pending.Values.Any(j => SameName(j.Group, group));
    }

    /// <summary>這個鍵還有排著或正在寫的</summary>
    public bool IsKeyPending(string key)
    {
        lock (gate)
            return pending.ContainsKey(key) || busyKeys.Contains(key);
    }

    /// <summary>
    /// 整組作廢（刪掉對話、或要自己同步寫整組之前）：排著的拿掉，正在寫的等它寫完（通常幾十毫秒，最多等 <paramref name="timeout"/>）。
    /// 等不到回 false（呼叫端照常做）
    /// </summary>
    public bool Forget(string group, TimeSpan? timeout = null)
    {
        var deadline = Deadline(timeout ?? TimeSpan.FromSeconds(10));
        lock (gate)
        {
            foreach (var job in pending.Values.Where(j => SameName(j.Group, group)).ToList())
                pending.Remove(job.Key);
            return WaitLocked(() => !busyGroups.Contains(group), deadline);
        }
    }

    /// <summary>
    /// 要自己同步寫這個檔（或刪掉它）之前：排著的那筆作廢，正在寫的等它寫完（最多等 <paramref name="timeout"/>）。
    /// 回傳有沒有作廢掉排著的（呼叫端據此知道「之前交給背景的那份不會寫了」）
    /// </summary>
    public bool ForgetKey(string key, TimeSpan? timeout = null)
    {
        var deadline = Deadline(timeout ?? TimeSpan.FromSeconds(10));
        lock (gate)
        {
            var cancelled = pending.Remove(key);
            WaitLocked(() => !busyKeys.Contains(key), deadline);
            return cancelled;
        }
    }

    /// <summary>
    /// 這一組（<paramref name="key"/> 有值時只有那個檔）排著的現在就在呼叫端寫完：搬動資料夾、讀回剛寫的檔之前。正在寫的先等它寫完
    /// （最多等 <paramref name="timeout"/>，等不到回 false、不寫）
    /// </summary>
    public bool Settle(string group, string? key = null, TimeSpan? timeout = null)
    {
        var deadline = Deadline(timeout ?? TimeSpan.FromSeconds(10));
        List<Job> jobs;
        lock (gate)
        {
            if (!WaitLocked(() => !busyGroups.Contains(group), deadline))
                return false;
            jobs = pending.Values
                .Where(j => SameName(j.Group, group) && (key is null || SameName(j.Key, key)))
                .OrderBy(j => j.Seq)
                .ToList();
            if (jobs.Count == 0)
                return true;
            foreach (var job in jobs)
            {
                pending.Remove(job.Key);
                busyKeys.Add(job.Key);
            }
            busyGroups.Add(group);
        }
        try
        {
            foreach (var job in jobs)
                Run(job);
        }
        finally
        {
            lock (gate)
            {
                busyGroups.Remove(group);
                foreach (var job in jobs)
                    busyKeys.Remove(job.Key);
                Written += jobs.Count;
                Monitor.PulseAll(gate);
            }
        }
        return true;
    }

    /// <summary>等排著的都寫完（最多 <paramref name="timeout"/>）：app 結束前。等不到的以 <see cref="SettleAll"/> 在呼叫端寫</summary>
    public bool Drain(TimeSpan timeout)
    {
        var deadline = Deadline(timeout);
        lock (gate)
            return WaitLocked(() => pending.Count == 0 && busyGroups.Count == 0, deadline);
    }

    /// <summary>
    /// 排著的全部在呼叫端照順序寫完（<see cref="Drain"/> 等不到時：背景執行緒卡在很慢的落盤，其他檔不能跟著被丟掉）。
    /// 正在別處寫的那一組等它（最多 <paramref name="timeout"/>，之後放棄那一組）
    /// </summary>
    public void SettleAll(TimeSpan timeout)
    {
        var deadline = Deadline(timeout);
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            Job? job;
            lock (gate)
            {
                while (true)
                {
                    job = pending.Values.Where(j => !skipped.Contains(j.Group) && !busyGroups.Contains(j.Group)).MinBy(j => j.Seq);
                    if (job is not null || !pending.Values.Any(j => !skipped.Contains(j.Group)))
                        break;
                    // 剩下的都在別處正在寫的組：等一下；逾時就放棄那些組（記錄）
                    if (!WaitLocked(() => pending.Values.Any(j => !skipped.Contains(j.Group) && !busyGroups.Contains(j.Group)), deadline))
                    {
                        foreach (var stuck in pending.Values.Where(j => !skipped.Contains(j.Group)).Select(j => j.Group).ToList())
                        {
                            skipped.Add(stuck);
                            Log.Warn($"背景存檔：{stuck} 一直在寫，放棄補寫它排著的檔");
                        }
                    }
                }
                if (job is null)
                    return;
                pending.Remove(job.Key);
                busyGroups.Add(job.Group);
                busyKeys.Add(job.Key);
            }
            try
            {
                Run(job);
            }
            finally
            {
                lock (gate)
                {
                    busyGroups.Remove(job.Group);
                    busyKeys.Remove(job.Key);
                    Written++;
                    Monitor.PulseAll(gate);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            pending.Clear();
            order.Clear();
            Monitor.PulseAll(gate);
        }
    }

    private void Loop()
    {
        WorkerThreadId = Environment.CurrentManagedThreadId;
        while (true)
        {
            Job job;
            lock (gate)
            {
                while (true)
                {
                    if (disposed)
                        return;
                    if (order.Count == 0)
                    {
                        Monitor.Wait(gate);
                        continue;
                    }
                    var (key, seq) = order.Peek();
                    // 被作廢、補寫掉的（或作廢之後重新排的：那一筆有自己的位置）留在順序裡：略過
                    if (!pending.TryGetValue(key, out var candidate) || candidate.Seq != seq)
                    {
                        order.Dequeue();
                        continue;
                    }
                    // 那一組正在別處補寫（Settle 開始之後才排的）：等它寫完
                    if (busyGroups.Contains(candidate.Group))
                    {
                        Monitor.Wait(gate);
                        continue;
                    }
                    order.Dequeue();
                    pending.Remove(key);
                    busyGroups.Add(candidate.Group);
                    busyKeys.Add(key);
                    job = candidate;
                    break;
                }
            }

            Run(job);

            // 先回報失敗再標成寫完（Run 裡）：Forget、Drain 回來時失敗一定已經回報了
            lock (gate)
            {
                busyGroups.Remove(job.Group);
                busyKeys.Remove(job.Key);
                Written++;
                Monitor.PulseAll(gate);
            }
        }
    }

    private static void Run(Job job)
    {
        try
        {
            job.Write();
        }
        catch (DirectoryNotFoundException)
        {
            // 對話已經刪掉或搬進回收區：不寫（不重建資料夾）
        }
        catch (Exception ex)
        {
            if (job.Failed is null)
            {
                Log.Warn($"背景存檔失敗（{job.Key}）：{ex.Message}");
                return;
            }
            try
            {
                job.Failed(ex);
            }
            catch
            {
                // 通知失敗（宿主正在結束）：寫的那一方下次照樣會再交一份
            }
        }
    }

    private static long Deadline(TimeSpan timeout) => Environment.TickCount64 + (long)timeout.TotalMilliseconds;

    /// <summary>在鎖裡等條件成立（Monitor.Wait 會放開鎖）；到期回 false</summary>
    private bool WaitLocked(Func<bool> done, long deadline)
    {
        while (!done())
        {
            var left = deadline - Environment.TickCount64;
            if (left <= 0)
                return false;
            Monitor.Wait(gate, (int)Math.Min(left, int.MaxValue));
        }
        return true;
    }

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
