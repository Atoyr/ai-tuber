using Xunit;
using Medoz.Studio.Events;
using Medoz.Studio.LiveHosting;
using Medoz.Studio.Security;
using Medoz.Studio.Sessions;
using Microsoft.AspNetCore.Http;

namespace Medoz.Studio.Tests;

/// <summary>Studio の操作保護 (Host / Origin / トークン) と発話セッションの排他、SSE の上限。</summary>
public class StudioProtectionTests
{
    private const int Port = 5100;
    private readonly StudioRequestGuard _guard = new(Port, token: "secret-token");

    [Theory]
    [InlineData("127.0.0.1:5100")]
    [InlineData("localhost:5100")]
    [InlineData("[::1]:5100")]
    public void 正規UIのGETとトークン付きPOSTは通す(string host)
    {
        Assert.True(_guard.Evaluate("GET", host, null, "same-origin", null).Allowed);
        Assert.True(_guard.Evaluate("POST", host, $"http://{host}", "same-origin", "secret-token").Allowed);
        Assert.True(_guard.Evaluate("PUT", host, null, null, "secret-token").Allowed);
    }

    [Theory]
    [InlineData("evil.example:5100")]  // DNS リバインディング
    [InlineData("127.0.0.1:8080")]     // 別ポート
    [InlineData("")]
    [InlineData(null)]
    public void 偽のHostは読み取りも拒否する(string? host)
    {
        var decision = _guard.Evaluate("GET", host, null, null, null);

        Assert.False(decision.Allowed);
        Assert.Equal(403, decision.StatusCode);
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://127.0.0.1:8223")] // 別ポートの別アプリ (PuruPuru 等) からも不可
    [InlineData("null")]                   // サンドボックス iframe / file://
    public void 別オリジンからの要求はトークンがあっても拒否する(string origin)
    {
        Assert.False(_guard.Evaluate("POST", "127.0.0.1:5100", origin, null, "secret-token").Allowed);
        Assert.False(_guard.Evaluate("GET", "127.0.0.1:5100", origin, null, null).Allowed);
    }

    [Fact]
    public void クロスサイトのフェッチメタデータは拒否する()
    {
        Assert.False(_guard.Evaluate("POST", "127.0.0.1:5100", null, "cross-site", "secret-token").Allowed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong-token")]
    [InlineData("secret-tokem")]
    public void 状態変更要求はトークン欠落や不一致を拒否する(string? token)
    {
        foreach (string method in new[] { "POST", "PUT", "DELETE", "PATCH" })
        {
            var decision = _guard.Evaluate(method, "127.0.0.1:5100", null, null, token);
            Assert.False(decision.Allowed);
            Assert.Contains("トークン", decision.Reason);
        }
    }

    [Fact]
    public void 既定のトークンは起動ごとにランダム()
    {
        var a = new StudioRequestGuard(Port);
        var b = new StudioRequestGuard(Port);

        Assert.NotEqual(a.Token, b.Token);
        Assert.True(a.Token.Length >= 32);
    }

    [Fact]
    public async Task ミドルウェアは拒否時に403を返し次へ進まない()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Host = new HostString("127.0.0.1:5100");
        context.Request.Headers.Origin = "https://evil.example";
        context.Response.Body = new MemoryStream();
        bool nextCalled = false;

        await _guard.InvokeAsync(context, () => { nextCalled = true; return Task.CompletedTask; });

        Assert.False(nextCalled);
        Assert.Equal(403, context.Response.StatusCode);
    }

    [Fact]
    public async Task ミドルウェアはトークン付きの正規要求を通す()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Host = new HostString("localhost:5100");
        context.Request.Headers[StudioRequestGuard.TokenHeader] = "secret-token";
        bool nextCalled = false;

        await _guard.InvokeAsync(context, () => { nextCalled = true; return Task.CompletedTask; });

        Assert.True(nextCalled);
    }

    // --- セッション排他 ---

    [Fact]
    public void 同時開始は1つだけが成功し他は409()
    {
        var coordinator = new SessionCoordinator();
        int successes = 0, conflicts = 0;
        var leases = new System.Collections.Concurrent.ConcurrentBag<SessionLease>();

        Parallel.For(0, 32, i =>
        {
            try
            {
                leases.Add(coordinator.Acquire(i % 2 == 0 ? "live" : "commentary"));
                Interlocked.Increment(ref successes);
            }
            catch (LiveSessionHostException ex) when (ex.StatusCode == 409)
            {
                Interlocked.Increment(ref conflicts);
            }
        });

        Assert.Equal(1, successes);
        Assert.Equal(31, conflicts);
    }

    [Fact]
    public void 解放後は別セッションを開始でき二重解放は無害()
    {
        var coordinator = new SessionCoordinator();
        var live = coordinator.Acquire("live");
        var ex = Assert.Throws<LiveSessionHostException>(() => coordinator.Acquire("commentary"));
        Assert.Contains("配信セッションの実行中", ex.Message);

        live.Dispose();
        live.Dispose(); // 二重停止相当
        using var commentary = coordinator.Acquire("commentary");

        Assert.Equal("commentary", coordinator.CurrentOwner);
        live.Dispose(); // 古いリースの解放が新しいリースを消さない
        Assert.Equal("commentary", coordinator.CurrentOwner);
    }

    [Fact]
    public void 別プロセスが音声資源を使用中なら409で開始しない()
    {
        string dir = Path.Combine(Path.GetTempPath(), "studio-lock-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 別プロセス (CLI) 相当: 同じロックファイルを先に保持する
            using var other = Medoz.AiTuber.Core.SpeechResourceLock.TryAcquire(
                Medoz.AiTuber.Core.SpeechResourceLock.DefaultPath(dir), "Live CLI", out _);
            Assert.NotNull(other);
            var coordinator = SessionCoordinator.WithSpeechLock(dir);

            var ex = Assert.Throws<LiveSessionHostException>(() => coordinator.Acquire("live"));

            Assert.Equal(409, ex.StatusCode);
            Assert.Contains("別のプロセス", ex.Message);
            Assert.Null(coordinator.CurrentOwner); // 途中失敗でリースが残らない
            other!.Dispose();
            using var lease = coordinator.Acquire("live"); // 解放後は開始できる
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    // --- SSE の上限 ---

    [Fact]
    public async Task 遅い購読者のキューは上限で古いものから破棄され件数が数えられる()
    {
        var broker = new EventBroker();
        using var cts = new CancellationTokenSource();
        var enumerator = broker.SubscribeAsync(cts.Token, replay: false).GetAsyncEnumerator();
        var firstMove = enumerator.MoveNextAsync(); // 購読開始 (チャネル登録)
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "info", "first"));
        Assert.True(await firstMove);

        // 読まない購読者に上限を超えて流す
        int total = EventBroker.SubscriberQueueCapacity + 50;
        for (int i = 0; i < total; i++)
        {
            broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "info", $"m{i}"));
        }

        Assert.Equal(50, broker.DroppedCount);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Contains("\"m50\"", enumerator.Current.Data); // 古い 50 件 (m0..m49) が捨てられている
        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task 同時購読数には上限がある()
    {
        var broker = new EventBroker();
        using var cts = new CancellationTokenSource();
        var subs = new List<(IAsyncEnumerator<SseEvent> E, Task<bool> Pending)>();
        for (int i = 0; i < EventBroker.MaxSubscribers; i++)
        {
            var e = broker.SubscribeAsync(cts.Token, replay: false).GetAsyncEnumerator();
            subs.Add((e, e.MoveNextAsync().AsTask()));
        }

        Assert.False(broker.CanSubscribe);
        var extra = broker.SubscribeAsync(cts.Token, replay: false).GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await extra.MoveNextAsync());

        cts.Cancel();
        foreach (var (e, pending) in subs)
        {
            Assert.False(await pending); // キャンセルで列挙が綺麗に終わる
            await e.DisposeAsync();
        }
        Assert.True(broker.CanSubscribe);
    }
}
