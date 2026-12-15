using System.Runtime.CompilerServices;
using Medoz.AiTuber.Core;
using Medoz.Live;
using Medoz.MultiLLMClient;
using static Medoz.Live.Tests.LiveSessionTests;

namespace Medoz.Live.Tests;

/// <summary>
/// 第1段階の安全性: 全文審査後の発話 (既定)・低遅延モードの撤回不可の明示・途中失敗・生成と要約の期限・
/// コメントキューの上限とドロップ通知・コメントソース起動失敗時の Faulted。
/// </summary>
public class LiveSessionSafetyTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly string _dir;
    private readonly PersonaPackage _package;

    public LiveSessionSafetyTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "aituber-livesafe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "persona.json"),
            """{ "schemaVersion": 1, "name": "ぷる乃", "slug": "puruno", "voice": { "speakerId": 3, "emotionStyles": {} } }""");
        File.WriteAllText(Path.Combine(_dir, "character.md"), "あなたはぷる乃です。");
        File.WriteAllText(Path.Combine(_dir, "live_system.md"), "配信モードの指示。");
        _package = PersonaPackage.Load(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private sealed record Harness(LiveSession Session, Action<Comment> Enqueue, FakeAudioSink Sink,
                                  FakeSynthesizer Synth, SharedMemory Memory, List<LiveEvent> Events);

    private Harness Create(FakeChatClient chat, string[] banned, bool lowLatency = false,
                           LiveSessionLimits? limits = null, ICommentSource? source = null)
    {
        ICommentSource manual = source ?? new ManualCommentSource();
        Action<Comment> enqueue = manual switch
        {
            ManualCommentSource m => c => m.Enqueue(c),
            TrackingManual t => c => t.Enqueue(c),
            _ => _ => { },
        };
        var sink = new FakeAudioSink();
        var synth = new FakeSynthesizer();
        var memory = new SharedMemory(Path.Combine(_dir, "memory.json"));
        var session = new LiveSession(
            new LiveSessionOptions { CommentBatchSec = 0.02, FreetalkAfterSec = 999 },
            manual, new Persona(chat, _package, "live_system.md"), new ModerationFilter(banned), memory,
            synth, sink, lowLatencySpeech: lowLatency, limits: limits);
        var events = new List<LiveEvent>();
        session.EventRaised += e => { lock (events) { events.Add(e); } };
        return new Harness(session, enqueue, sink, synth, memory, events);
    }

    private static async Task<T> WaitForEvent<T>(LiveSession session, Func<T, bool>? match = null) where T : LiveEvent
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.EventRaised += e => { if (e is T t && (match is null || match(t))) tcs.TrySetResult(t); };
        return await tcs.Task.WaitAsync(Timeout);
    }

    [Fact]
    public async Task ConsecutiveRejectedTurnsAtCapacityKeepThePreviousTwelvePairs()
    {
        var chat = new FakeChatClient();
        var h = Create(chat, ["blockedword"]);
        await using var session = h.Session;
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        try
        {
            for (int i = 1; i <= 18; i++)
            {
                bool reject = i is >= 13 and <= 15;
                chat.StreamFactory = _ => [reject ? "blockedword" : "ok."];
                Task completed = reject ? WaitForEvent<ReplySkipped>(session) : WaitForEvent<ReplySpoken>(session);
                h.Enqueue(new("viewer", $"turn-{i}."));
                await completed;
                var request = chat.StreamCalls.Last();
                Assert.Equal(Math.Min(i - 1, 12) * 2 + 1, request.Length);
                for (int j = 0; j < request.Length; j++)
                    Assert.Equal(j % 2 == 0 ? "user" : "assistant", request[j].Role);
                Assert.Contains($"turn-{Math.Max(1, i - 15)}.", request[0].Content);
                if (i >= 16)
                    Assert.DoesNotContain(request, m => m.Content.Contains("turn-13."));
            }
        }
        finally { cts.Cancel(); await run.WaitAsync(Timeout); }
    }

    [Fact]
    public void ReconnectSuppressesRecentSourceIdsEvenAfterDrain()
    {
        var queue = new BoundedCommentQueue();
        var first = new Comment("viewer", "hello") { Id = "a", Source = "youtube" };
        Assert.True(queue.Enqueue(first));
        Assert.Single(queue.Drain(2));
        Assert.False(queue.Enqueue(first));
        Assert.True(queue.Enqueue(first with { Source = "twitch" }));
        Assert.True(queue.Enqueue(first with { Id = null }));
        Assert.True(queue.Enqueue(first with { Id = null }));
    }

    [Fact]
    public void UnreadableMemoryWarnsWithoutLeakingDetails()
    {
        var h = Create(new FakeChatClient(), []);
        string db = h.Memory.Store.DatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        File.WriteAllText(db, "sensitive");
        var warnings = new List<string>();
        var request = MemoryContext.ForTurn(h.Memory, [new("user", "hello")], [new("viewer", "hello")], warnings.Add);
        Assert.Equal("hello", Assert.Single(request).Content);
        Assert.DoesNotContain("sensitive", Assert.Single(warnings));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("expire")]
    [InlineData("restrict")]
    public async Task RecalledReplyIsIsolatedAfterRevocation(string change)
    {
        var chat = new FakeChatClient { StreamFactory = _ => ["nebula milestone."] };
        var h = Create(chat, []);
        var candidate = h.Memory.Store.AddCandidate("nebula hidden fact", "s", "e", MemoryAudience.Live);
        var approved = h.Memory.Store.Review(candidate.Id, candidate.Revision, candidate.Summary, candidate.Audience, candidate.Certainty, true);
        await using var session = h.Session;
        var spoken = WaitForEvent<ReplySpoken>(session);
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        h.Enqueue(new("viewer", "nebula"));
        await spoken;
        Assert.Contains("hidden fact", chat.StreamCalls[0].Last().Content);
        if (change == "delete") h.Memory.Store.Delete(approved.Id, approved.Revision);
        else if (change == "expire")
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" + h.Memory.Store.DatabasePath);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE memories SET expires=0, document=json_set(document,'$.ExpiresAt','1970-01-01T00:00:00Z') WHERE id=$id";
            command.Parameters.AddWithValue("$id", approved.Id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        else h.Memory.Store.Review(approved.Id, approved.Revision, approved.Summary,
            MemoryAudience.Reflect, approved.Certainty, true);
        chat.StreamFactory = _ => ["New reply."];
        var second = WaitForEvent<ReplySpoken>(session, e => e.Text == "New reply.");
        h.Enqueue(new("viewer", "cooking"));
        await second;
        var third = WaitForEvent<ReplySpoken>(session);
        h.Enqueue(new("viewer", "nebula"));
        await third;
        cts.Cancel(); await run.WaitAsync(Timeout);
        string later = string.Join(" ", chat.StreamCalls.Skip(1).SelectMany(x => x).Select(m => m.Content));
        Assert.DoesNotContain("hidden fact", later);
        Assert.DoesNotContain("nebula milestone", later);
        Assert.All(chat.GenerateCalls, call => Assert.DoesNotContain("nebula milestone", string.Join(" ", call.Select(m => m.Content))));
    }

    [Fact]
    public async Task 安全モードでは2文目の違反で1文目も発話しない()
    {
        var chat = new FakeChatClient { StreamFactory = _ => new[] { "こんにちは。", "殺す。" } };
        var h = Create(chat, new[] { "殺す" });
        await using var _ = h.Session;
        Assert.Equal("safe", h.Session.SpeechMode);

        var skipped = WaitForEvent<ReplySkipped>(h.Session);
        using var cts = new CancellationTokenSource();
        Task run = h.Session.RunAsync(cts.Token);
        h.Enqueue(new Comment("viewer", "やあ"));
        var skip = await skipped;
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Contains("禁止ワード", skip.Reason);
        Assert.Empty(h.Synth.Segments); // 合成すらしていない
        Assert.Empty(h.Sink.Played);
        Assert.DoesNotContain(h.Events, e => e is ReplySpoken);
    }

    [Fact]
    public async Task 低遅延モードは撤回不可を通知し違反前の文は流れる()
    {
        var chat = new FakeChatClient { StreamFactory = _ => new[] { "こんにちは。", "殺す。" } };
        var h = Create(chat, new[] { "殺す" }, lowLatency: true);
        await using var _ = h.Session;
        Assert.Equal("lowLatency", h.Session.SpeechMode);

        var notice = WaitForEvent<SessionNotice>(h.Session, n => n.Message.Contains("低遅延"));
        var skipped = WaitForEvent<ReplySkipped>(h.Session);
        using var cts = new CancellationTokenSource();
        Task run = h.Session.RunAsync(cts.Token);
        await notice;
        h.Enqueue(new Comment("viewer", "やあ"));
        await skipped;
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Contains(h.Synth.Segments, s => s.Text == "こんにちは。"); // 既出の文は撤回できない
        Assert.DoesNotContain(h.Synth.Segments, s => s.Text.Contains("殺す"));
        Assert.Contains(h.Events, e => e is SessionNotice n && n.Message.Contains("撤回できません"));
    }

    [Fact]
    public async Task 生成の途中失敗は何も発話せずループを続ける()
    {
        int call = 0;
        var chat = new FakeChatClient
        {
            StreamOverride = (_, ct) => Interlocked.Increment(ref call) == 1 ? FailAfterFirst(ct) : Tokens("元気だよ。"),
        };
        var h = Create(chat, Array.Empty<string>());
        await using var _ = h.Session;

        var skipped = WaitForEvent<ReplySkipped>(h.Session);
        var spoken = WaitForEvent<ReplySpoken>(h.Session);
        using var cts = new CancellationTokenSource();
        Task run = h.Session.RunAsync(cts.Token);
        h.Enqueue(new Comment("viewer", "1"));
        var skip = await skipped;
        h.Enqueue(new Comment("viewer", "2"));
        var reply = await spoken;
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Contains("失敗", skip.Reason);
        Assert.Equal("元気だよ。", reply.Text);
        Assert.DoesNotContain(h.Synth.Segments, s => s.Text.Contains("前半"));
        Assert.Equal(SessionState.Stopped, h.Session.State);
        // 失敗ターンの user メッセージは履歴から破棄されている
        Assert.Single(chat.StreamCalls.Last());
    }

    [Fact]
    public async Task 生成が期限を超えたらそのターンを破棄して次へ進む()
    {
        int call = 0;
        var chat = new FakeChatClient
        {
            StreamOverride = (_, ct) => Interlocked.Increment(ref call) == 1 ? Hang(ct) : Tokens("お待たせ。"),
        };
        var h = Create(chat, Array.Empty<string>(),
                       limits: new LiveSessionLimits { GenerationTimeout = TimeSpan.FromMilliseconds(150) });
        await using var _ = h.Session;

        var skipped = WaitForEvent<ReplySkipped>(h.Session);
        var spoken = WaitForEvent<ReplySpoken>(h.Session);
        using var cts = new CancellationTokenSource();
        Task run = h.Session.RunAsync(cts.Token);
        h.Enqueue(new Comment("viewer", "1"));
        var skip = await skipped;
        h.Enqueue(new Comment("viewer", "2"));
        await spoken;
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Contains("期限", skip.Reason);
    }

    [Fact]
    public async Task 要約が応答しなくても期限内に停止しリソースを解放する()
    {
        var chat = new FakeChatClient
        {
            StreamFactory = _ => new[] { "こんにちは。" },
            GenerateOverride = async ct =>
            {
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
                return "";
            },
        };
        var source = new TrackingManual();
        var h = Create(chat, Array.Empty<string>(),
                       limits: new LiveSessionLimits { SummaryTimeout = TimeSpan.FromMilliseconds(200) }, source: source);

        var spoken = WaitForEvent<ReplySpoken>(h.Session);
        using var cts = new CancellationTokenSource();
        Task run = h.Session.RunAsync(cts.Token);
        h.Enqueue(new Comment("viewer", "やあ"));
        await spoken;
        cts.Cancel();
        await run.WaitAsync(Timeout);
        await h.Session.DisposeAsync();

        Assert.Equal(SessionState.Stopped, h.Session.State);
        Assert.Contains(h.Events, e => e is ReplySkipped s && s.Reason.Contains("配信メモ生成が期限"));
        Assert.Empty(h.Memory.Load().StreamNotes);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task 審査に通らない要約は保存しない()
    {
        var chat = new FakeChatClient
        {
            StreamFactory = _ => new[] { "こんにちは。" },
            GenerateResult = "連絡先は 090-1234-5678 でした",
        };
        var h = Create(chat, Array.Empty<string>());
        await using var _ = h.Session;

        var spoken = WaitForEvent<ReplySpoken>(h.Session);
        using var cts = new CancellationTokenSource();
        Task run = h.Session.RunAsync(cts.Token);
        h.Enqueue(new Comment("viewer", "やあ"));
        await spoken;
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Empty(h.Memory.Load().StreamNotes);
        Assert.Contains(h.Events, e => e is ReplySkipped s && s.Reason.Contains("配信メモを保存しませんでした"));
    }

    [Fact]
    public async Task 大量コメントはキュー上限で古いものから破棄され件数が通知される()
    {
        var manual = new ManualCommentSource(capacity: 3);
        for (int i = 0; i < 10; i++)
        {
            manual.Enqueue(new Comment($"v{i}", $"コメント{i}"));
        }
        Assert.Equal(7, manual.DroppedCount);

        var chat = new FakeChatClient { StreamFactory = _ => new[] { "ありがとう。" } };
        var h = Create(chat, Array.Empty<string>(), source: manual);
        await using var _ = h.Session;

        var notice = WaitForEvent<SessionNotice>(h.Session, n => n.Message.Contains("破棄"));
        var picked = WaitForEvent<CommentsPicked>(h.Session);
        using var cts = new CancellationTokenSource();
        Task run = h.Session.RunAsync(cts.Token);
        var n = await notice;
        var p = await picked;
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Contains("7 件", n.Message);
        Assert.Equal(7, h.Session.DroppedComments);
        // 新しい3件だけが残っている
        Assert.Equal(new[] { "v7", "v8", "v9" }, p.Comments.Select(c => c.Author).OrderBy(a => a));
    }

    [Fact]
    public async Task コメントソースの起動失敗はFaultedになり例外が伝わる()
    {
        var chat = new FakeChatClient();
        var memory = new SharedMemory(Path.Combine(_dir, "memory.json"));
        await using var session = new LiveSession(new LiveSessionOptions(), new ThrowingSource(),
            new Persona(chat, _package, "live_system.md"), new ModerationFilter(Array.Empty<string>()), memory,
            new FakeSynthesizer(), new FakeAudioSink());

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(CancellationToken.None));
        Assert.Equal(SessionState.Faulted, session.State);
    }

    // --- ヘルパー ---

    private static async IAsyncEnumerable<string> Tokens(params string[] tokens)
    {
        foreach (string t in tokens)
        {
            await Task.Yield();
            yield return t;
        }
    }

    private static async IAsyncEnumerable<string> FailAfterFirst([EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return "前半の文。";
        throw new HttpRequestException("ストリームが切断されました");
    }

    private static async IAsyncEnumerable<string> Hang([EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Delay(System.Threading.Timeout.Infinite, ct);
        yield break;
    }

    private sealed class TrackingManual : ICommentSource
    {
        private readonly ManualCommentSource _inner = new();
        public bool Disposed { get; private set; }
        public bool Enqueue(Comment c) => _inner.Enqueue(c);
        public void Start(CancellationToken ct) { }
        public IReadOnlyList<Comment> Drain(int max) => _inner.Drain(max);
        public void Dispose() => Disposed = true;
    }

    private sealed class ThrowingSource : ICommentSource
    {
        public void Start(CancellationToken ct) => throw new InvalidOperationException("接続できません");
        public IReadOnlyList<Comment> Drain(int max) => Array.Empty<Comment>();
        public void Dispose() { }
    }

    [Theory]
    [InlineData("先に安全。死[joy]ね")]
    [InlineData("死\n[joy]ね")]
    [InlineData("090-1234-\n[joy]5678")]
    public async Task TransformedRejectionHappensBeforeAnySynthesis(string generated)
    {
        var h = Create(new FakeChatClient { StreamFactory = _ => [generated] }, ["死ね"]);
        await using var _ = h.Session;
        var skipped = WaitForEvent<ReplySkipped>(h.Session);
        using var cts = new CancellationTokenSource();
        var run = h.Session.RunAsync(cts.Token);
        h.Enqueue(new Comment("viewer", "090-1111-2222"));
        await skipped;
        cts.Cancel();
        await run.WaitAsync(Timeout);
        Assert.Empty(h.Synth.Segments);
        Assert.DoesNotContain(h.Events, e => e is CommentsPicked or ReplySpoken);
    }
}
