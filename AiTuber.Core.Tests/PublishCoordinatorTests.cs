using Medoz.AiTuber.Core;

namespace Medoz.AiTuber.Core.Tests;

/// <summary>公開処理の状態管理: 操作 ID・成功/失敗/成否不明の記録と、成否不明時に自動再送しないこと。</summary>
public class PublishCoordinatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly PublishLog _log;

    public PublishCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "aituber-publish-" + Guid.NewGuid().ToString("N"));
        _log = new PublishLog(Path.Combine(_tempDir, "publish-log.jsonl"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task 成功時はPendingとSucceededを記録する()
    {
        var coordinator = new PublishCoordinator(_log, "tweet");
        int calls = 0;

        var outcome = await coordinator.PublishAsync("こんにちは", dryRun: false, _ => { calls++; return Task.CompletedTask; });

        Assert.Equal(PublishStatus.Succeeded, outcome.Status);
        Assert.Equal(1, calls);
        var entries = _log.ReadAll();
        Assert.Equal(new[] { PublishStatus.Pending, PublishStatus.Succeeded }, entries.Select(e => e.Status));
        Assert.All(entries, e => Assert.Equal(outcome.OperationId, e.OperationId));
        Assert.Equal(PublishLog.Sha256("こんにちは"), entries[0].ContentSha256);
    }

    [Fact]
    public async Task 明示的な拒否はFailedで次回は公開できる()
    {
        var coordinator = new PublishCoordinator(_log, "tweet");

        var failed = await coordinator.PublishAsync("a", false, _ => throw new PublishRejectedException("403 Forbidden"));
        var next = await coordinator.PublishAsync("b", false, _ => Task.CompletedTask);

        Assert.Equal(PublishStatus.Failed, failed.Status);
        Assert.Equal(PublishStatus.Succeeded, next.Status);
        Assert.Empty(_log.Unresolved("tweet"));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("network")]
    [InlineData("cancel")]
    public async Task 成否不明時はUnknownを記録し以降の自動公開を止める(string kind)
    {
        var coordinator = new PublishCoordinator(_log, "tweet");
        using var cts = new CancellationTokenSource();
        Func<CancellationToken, Task> ambiguous = kind switch
        {
            "timeout" => _ => throw new TaskCanceledException("HttpClient.Timeout"),
            "network" => _ => throw new HttpRequestException("connection reset"),
            _ => _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); },
        };

        var first = await coordinator.PublishAsync("同じ本文", false, ambiguous, cts.Token);
        int resendCalls = 0;
        var second = await coordinator.PublishAsync("同じ本文", false, _ => { resendCalls++; return Task.CompletedTask; });

        Assert.Equal(PublishStatus.Unknown, first.Status);
        Assert.True(second.BlockedByUnresolved);
        Assert.Equal(0, resendCalls); // 自動再送しない
        Assert.Single(_log.Unresolved("tweet"));
        Assert.Contains(first.OperationId!, second.Message);
    }

    [Fact]
    public async Task 途中で落ちてPendingのまま残った操作も未解決扱い()
    {
        // 送信直前に Pending を書いた後でプロセスが落ちた状況
        _log.Append(new PublishLogEntry("tweet-crashed", "tweet", PublishStatus.Pending, DateTimeOffset.Now,
                                        PublishLog.Sha256("x"), "x", null));
        var coordinator = new PublishCoordinator(_log, "tweet");
        int calls = 0;

        var outcome = await coordinator.PublishAsync("y", false, _ => { calls++; return Task.CompletedTask; });

        Assert.True(outcome.BlockedByUnresolved);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task 運用者が確定させると公開を再開できる()
    {
        var coordinator = new PublishCoordinator(_log, "blog");
        var unknown = await coordinator.PublishAsync("記事", false, _ => throw new IOException("push 中断"));

        _log.Resolve(unknown.OperationId!, PublishStatus.Succeeded, "公開先で確認済み");
        var next = await coordinator.PublishAsync("次の記事", false, _ => Task.CompletedTask);

        Assert.Equal(PublishStatus.Succeeded, next.Status);
        Assert.Throws<ArgumentException>(() => _log.Resolve(unknown.OperationId!, PublishStatus.Unknown));
    }

    [Fact]
    public async Task 種類が違えば未解決操作の影響を受けない_dryrunは公開扱いにしない()
    {
        var tweets = new PublishCoordinator(_log, "tweet");
        var blogs = new PublishCoordinator(_log, "blog");
        await tweets.PublishAsync("t", false, _ => throw new TimeoutException());

        var dry = await tweets.PublishAsync("t2", dryRun: true, _ => Task.CompletedTask);
        var blog = await blogs.PublishAsync("b", false, _ => Task.CompletedTask);

        Assert.Equal(PublishStatus.DryRun, dry.Status);       // dry-run は未解決があっても実行できる (公開しないため)
        Assert.Equal(PublishStatus.Succeeded, blog.Status);
    }

    [Fact]
    public async Task 送信前にキャンセル済みなら送らずFailed()
    {
        var coordinator = new PublishCoordinator(_log, "tweet");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int calls = 0;

        var outcome = await coordinator.PublishAsync("x", false, _ => { calls++; return Task.CompletedTask; }, cts.Token);

        Assert.Equal(PublishStatus.Failed, outcome.Status);
        Assert.Equal(0, calls);
        Assert.Empty(_log.ReadAll());
    }
}
