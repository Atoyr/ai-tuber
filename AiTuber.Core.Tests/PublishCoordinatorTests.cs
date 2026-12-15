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
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("true", null)]
    [InlineData(" 0", null)]
    [InlineData("typo", null)]
    public void OnlyExplicitZeroEnablesPublishing(string? raw, bool? expected)
    {
        foreach (string name in new[] { "BLOG_DRY_RUN", "TWEET_DRY_RUN" })
        {
            if (expected is null) Assert.Throws<ArgumentException>(() => AppConfig.ParseDryRun(name, raw));
            else Assert.Equal(expected, AppConfig.ParseDryRun(name, raw));
        }
    }

    [Theory]
    [InlineData("tweet")]
    [InlineData("blog")]
    public async Task PreviewNeverInvokesSenderOrWritesLog(string kind)
    {
        int calls = 0;
        var result = await new PublishCoordinator(_log, kind).PublishAsync("preview", true,
            _ => { calls++; return Task.CompletedTask; });
        Assert.Equal(0, calls);
        Assert.Equal(PublishStatus.DryRun, result.Status);
        Assert.False(File.Exists(_log.FilePath));
    }

    [Fact]
    public async Task OnlyOneResolutionAfterSendAndNoReplayAfterDeletion()
    {
        var memory = new SharedMemory(Path.Combine(_tempDir, "memory.json"));
        bool refused = false;
        var outcome = await new PublishCoordinator(_log, "blog").PublishAsync("markdown", false, _ =>
        {
            var pending = Assert.Single(_log.Unresolved("blog"));
            refused = Record.Exception(() => _log.Resolve(pending.OperationId, PublishStatus.Failed)) is ArgumentException;
            throw new TimeoutException();
        }, memory: memory, historyText: "Title");
        Assert.True(refused);
        Assert.Throws<ArgumentException>(() => _log.Resolve(outcome.OperationId!, PublishStatus.Failed, expectedKind: "tweet"));
        var entry = _log.Resolve(outcome.OperationId!, PublishStatus.Succeeded);
        Assert.Throws<ArgumentException>(() => _log.Resolve(entry.OperationId, PublishStatus.Failed));
        Assert.True(entry.NeedsHistory);
        int sends = 0;
        var coordinator = new PublishCoordinator(_log, "blog");
        var blocked = await coordinator.PublishAsync("next", false, _ => { sends++; return Task.CompletedTask; });
        Assert.True(blocked.BlockedByUnresolved);
        _log.ApplyHistory("blog", memory);
        Assert.Equal("Title", Assert.Single(memory.Load().RecentPosts).Title);
        memory.Update(d => d.RecentPosts.Clear());
        _log.Append(entry); // simulate interruption after SQLite commit and before JSONL acknowledgement
        _log.ApplyHistory("blog", memory);
        Assert.Empty(memory.Load().RecentPosts);
        Assert.Empty(_log.Unresolved("blog"));
        var duplicate = await coordinator.PublishAsync("markdown", false, _ => { sends++; return Task.CompletedTask; });
        Assert.Equal(PublishStatus.Failed, duplicate.Status);
        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task HistoryFailureBlocksNewPostsAndCanBeRepairedWithoutResending()
    {
        var path = Path.Combine(_tempDir, "memory.json");
        var rejected = new SharedMemory(path, filter: new ModerationFilter(["blockedword"]));
        var coordinator = new PublishCoordinator(_log, "tweet");
        int sends = 0;
        Task Send(CancellationToken _) { sends++; return Task.CompletedTask; }

        var outcome = await coordinator.PublishWithIdAsync("blockedword", false,
            async ct => { await Send(ct); return "123"; }, memory: rejected, historyText: "blockedword");
        Assert.Equal("123", Assert.Single(_log.Unresolved("tweet")).PublicationId);
        Assert.Equal(PublishStatus.Succeeded, outcome.Status);
        Assert.Equal(3, outcome.ExitCode);
        Assert.True(Assert.Single(_log.Unresolved("tweet")).NeedsHistory);
        Assert.Equal(3, (await coordinator.PublishAsync("next", false, Send)).ExitCode);
        Assert.Equal(3, PublishCli.Handle(["--sync-publish"], _log, "tweet", TextWriter.Null, rejected));
        var restored = new SharedMemory(path);
        Assert.Equal(0, PublishCli.Handle(["--sync-publish"], _log, "tweet", TextWriter.Null, restored));
        Assert.Equal("blockedword", Assert.Single(restored.Load().RecentTweets));
        Assert.Empty(_log.Unresolved("tweet"));
        Assert.Equal(1, sends);
    }
}
