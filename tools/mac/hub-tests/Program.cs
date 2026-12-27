using Xunit.Runners;

namespace HubTests;

/// <summary>
/// 用法：hub-tests [篩選]——篩選是以「|」隔開的字串，測試的完整名稱含其中一個就跑；沒給就全部跑。
/// 失敗的逐項印出名稱與原因，最後一行是合計；結束碼 0 全部通過、1 有失敗、2 沒有符合的測試、3 卡住（<see cref="StuckAfter"/> 沒有任何測試開始或結束：
/// 列出還在跑的就結束，不讓整批一直等）
/// </summary>
internal static class Program
{
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(4);

    private static int Main(string[] args)
    {
        var filters = args.Length > 0 ? args[0].Split('|', StringSplitOptions.RemoveEmptyEntries) : [];
        using var done = new ManualResetEventSlim();
        var gate = new object();
        int total = 0, failed = 0, skipped = 0;
        Dictionary<string, DateTime> running = new(StringComparer.Ordinal);
        var moved = DateTime.UtcNow;
        using var runner = AssemblyRunner.WithoutAppDomain(Path.Combine(AppContext.BaseDirectory, "MyriagentHub.Tests.dll"));
        runner.TestCaseFilter = test => filters.Length == 0
            || filters.Any(f => $"{test.TestMethod.TestClass.Class.Name}.{test.TestMethod.Method.Name}".Contains(f, StringComparison.Ordinal));
        runner.OnTestStarting = info =>
        {
            lock (gate)
                running[info.TestDisplayName] = moved = DateTime.UtcNow;
        };
        runner.OnTestFinished = info =>
        {
            lock (gate)
            {
                running.Remove(info.TestDisplayName);
                moved = DateTime.UtcNow;
            }
        };
        runner.OnTestFailed = info =>
        {
            lock (gate)
            {
                Console.WriteLine($"失敗 {info.TestDisplayName}\n  {info.ExceptionType}: {info.ExceptionMessage}\n{info.ExceptionStackTrace}");
                if (!string.IsNullOrWhiteSpace(info.Output))
                    Console.WriteLine("  輸出：\n" + info.Output);
            }
        };
        runner.OnErrorMessage = info =>
        {
            lock (gate)
                Console.WriteLine($"執行錯誤（{info.MesssageType}）{info.ExceptionType}: {info.ExceptionMessage}\n{info.ExceptionStackTrace}");
            Interlocked.Increment(ref failed);
        };
        runner.OnExecutionComplete = info =>
        {
            total = info.TotalTests;
            Interlocked.Add(ref failed, info.TestsFailed);
            skipped = info.TestsSkipped;
            Console.WriteLine($"合計 {info.TotalTests}，通過 {info.TotalTests - info.TestsFailed - info.TestsSkipped}，失敗 {info.TestsFailed}，略過 {info.TestsSkipped}（{info.ExecutionTime:0} 秒）");
            done.Set();
        };
        // 同時有五個程序在跑（run-hub-tests.sh）：各自再開滿每個核心的話，等時間的測試會逾時
        runner.Start(new AssemblyRunnerStartOptions { MaxParallelThreads = 3 });
        while (!done.Wait(TimeSpan.FromSeconds(5)))
        {
            lock (gate)
            {
                if (DateTime.UtcNow - moved < StuckAfter)
                    continue;
                foreach (var (name, at) in running.OrderBy(p => p.Value))
                    Console.WriteLine($"卡住 {name}（{(DateTime.UtcNow - at).TotalSeconds:0} 秒）");
                Console.WriteLine($"卡住：{running.Count} 項測試沒有結束");
            }

            Console.Out.Flush();
            Environment.Exit(3);
        }

        // AssemblyRunner 要等它自己回到閒置才能釋放
        while (runner.Status != AssemblyRunnerStatus.Idle)
            Thread.Sleep(20);
        return failed > 0 ? 1 : total == 0 ? 2 : 0;
    }
}
