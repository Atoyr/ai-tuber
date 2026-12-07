namespace Medoz.AiTuber.Core.Tests;

/// <summary>
/// 未解決操作の確認と Pending の記録が原子的であること: 同時に走る公開処理 (別インスタンス = 別プロセスと同じ
/// ロックファイル経路) のうち公開するのは 1 つだけで、残りは送らずに止まる。
/// </summary>
public class PublishReservationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "aituber-publish-reserve-" + Guid.NewGuid().ToString("N"));
    private string LogPath => Path.Combine(_tempDir, "publish-log.jsonl");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    public async Task 同時に走る公開処理は1つだけが送信し残りは送らずに止まる(int workers)
    {
        int calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var start = new Barrier(workers);
        var tasks = Enumerable.Range(0, workers).Select(i => Task.Run(async () =>
        {
            // それぞれ別の PublishLog インスタンス (別プロセスと同じく、共有するのはファイルだけ)
            var coordinator = new PublishCoordinator(new PublishLog(LogPath), "tweet");
            start.SignalAndWait();
            return await coordinator.PublishAsync($"本文{i}", dryRun: false, async _ =>
            {
                Interlocked.Increment(ref calls);
                await gate.Task; // 送信中のまま他の処理に追い越されるか確かめる
            });
        })).ToArray();

        // 送信していない側は送信中の操作を見て先に戻ってくる
        while (tasks.Count(t => t.IsCompleted) < workers - 1)
        {
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(50));
        }
        gate.SetResult();
        var outcomes = await Task.WhenAll(tasks);

        Assert.Equal(1, calls);
        Assert.Single(outcomes, o => o.Status == PublishStatus.Succeeded);
        Assert.Equal(workers - 1, outcomes.Count(o => o.BlockedByUnresolved && o.OperationId is null));
        var pendings = new PublishLog(LogPath).ReadAll().Where(e => e.Status == PublishStatus.Pending).ToArray();
        Assert.Single(pendings);
    }

    [Fact]
    public async Task 送信開始前にPendingがディスクに記録され_送信中の中断は成否不明のまま次回を止める()
    {
        var log = new PublishLog(LogPath);
        IReadOnlyList<PublishLogEntry>? seenDuringPublish = null;
        using var cts = new CancellationTokenSource();

        var outcome = await new PublishCoordinator(log, "blog").PublishAsync("記事", dryRun: false, ct =>
        {
            // 別プロセスから見ても送信前に Pending がある (ここで落ちても未解決として残る)
            seenDuringPublish = new PublishLog(LogPath).ReadAll();
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }, cts.Token);

        Assert.Equal(PublishStatus.Pending, Assert.Single(seenDuringPublish!).Status);
        Assert.Equal(PublishStatus.Unknown, outcome.Status);

        int calls = 0;
        var next = await new PublishCoordinator(new PublishLog(LogPath), "blog")
            .PublishAsync("次の記事", dryRun: false, _ => { calls++; return Task.CompletedTask; });
        Assert.True(next.BlockedByUnresolved);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void 予約は未解決操作があれば何も書かない()
    {
        var log = new PublishLog(LogPath);
        Assert.Empty(log.TryReserve(log.NewEntry("op-1", "tweet", PublishStatus.Pending, "a", null)));

        var blocked = log.TryReserve(log.NewEntry("op-2", "tweet", PublishStatus.Pending, "b", null));

        Assert.Equal("op-1", Assert.Single(blocked).OperationId);
        Assert.Equal(new[] { "op-1" }, log.ReadAll().Select(e => e.OperationId));
        Assert.Empty(log.TryReserve(log.NewEntry("op-3", "blog", PublishStatus.Pending, "c", null))); // 別の種類は独立
        Assert.Throws<ArgumentException>(() => log.TryReserve(log.NewEntry("op-4", "tweet", PublishStatus.Succeeded, "d", null)));
    }
}
