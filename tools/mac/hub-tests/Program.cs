using Xunit.Runners;

namespace HubTests;

/// <summary>
/// 用法：hub-tests [篩選]——篩選是以「|」隔開的字串，測試的完整名稱含其中一個就跑；沒給就全部跑。
/// 失敗的逐項印出名稱與原因，最後一行是合計；結束碼 0 全部通過、1 有失敗、2 沒有符合的測試
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var filters = args.Length > 0 ? args[0].Split('|', StringSplitOptions.RemoveEmptyEntries) : [];
        using var done = new ManualResetEventSlim();
        var gate = new object();
        int total = 0, failed = 0, skipped = 0;
        using var runner = AssemblyRunner.WithoutAppDomain(Path.Combine(AppContext.BaseDirectory, "MyriagentHub.Tests.dll"));
        runner.TestCaseFilter = test => filters.Length == 0
            || filters.Any(f => $"{test.TestMethod.TestClass.Class.Name}.{test.TestMethod.Method.Name}".Contains(f, StringComparison.Ordinal));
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
        done.Wait();
        // AssemblyRunner 要等它自己回到閒置才能釋放
        while (runner.Status != AssemblyRunnerStatus.Idle)
            Thread.Sleep(20);
        return failed > 0 ? 1 : total == 0 ? 2 : 0;
    }
}
