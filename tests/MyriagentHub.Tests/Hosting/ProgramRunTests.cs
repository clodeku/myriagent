using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using MyriagentHub.Hosting;

namespace MyriagentHub.Tests.Hosting;

/// <summary>
/// 進入點怎麼結束（Program.RunAsync）：啟動途中被取消、停止逾時都要接住，不能變成未處理的例外（Windows 會寫當機報告；
/// 2026-12-22 實機：報告留下的程序快照一直占著那一版的檔案，部署清不掉舊版）
/// </summary>
public sealed class ProgramRunTests
{
    private static WebApplication App(IHostedService service, TimeSpan? shutdown = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = shutdown ?? TimeSpan.FromSeconds(5));
        builder.Services.AddSingleton(service);
        return builder.Build();
    }

    [Fact]
    public async Task 啟動步驟被取消_接住_回報啟動途中被取消()
        => (await Program.RunAsync(App(new Starting(() => throw new TaskCanceledException())))).Should().Be(Program.RunOutcome.StartCancelled);

    [Fact]
    public async Task 停止時有元件沒停完_接住_回報停止逾時()
    {
        var app = App(new NeverStops(), TimeSpan.FromMilliseconds(200));
        app.Lifetime.ApplicationStarted.Register(app.Lifetime.StopApplication);
        (await Program.RunAsync(app)).Should().Be(Program.RunOutcome.StopTimedOut);
    }

    [Fact]
    public async Task 正常停止()
    {
        var app = App(new Starting(() => { }));
        app.Lifetime.ApplicationStarted.Register(app.Lifetime.StopApplication);
        (await Program.RunAsync(app)).Should().Be(Program.RunOutcome.Completed);
    }

    [Fact]
    public async Task 啟動步驟的其他失敗照舊往外丟()
        => await FluentActions.Awaiting(() => Program.RunAsync(App(new Starting(() => throw new InvalidOperationException("壞了")))))
            .Should().ThrowAsync<InvalidOperationException>();

    /// <summary>同 StartupSequence：在主機的 StartingAsync 做事</summary>
    private sealed class Starting(Action run) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken)
        {
            run();
            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>停不下來的元件（每日備份的 VACUUM INTO 取消不了的那種）：等到主機放棄</summary>
    private sealed class NeverStops : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
