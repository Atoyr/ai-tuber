using System.Net;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Medoz.Live;

namespace Medoz.Live.Tests;

public class YouTubeCommentSourceTests
{
    // ---- テスト用の HttpMessageHandler ----
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> Keys { get; } = new();
        public List<string> RequestedUrls { get; } = new();

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Keys.Add(request.Headers.GetValues("x-goog-api-key").Single());
            RequestedUrls.Add(request.RequestUri!.ToString());
            return Task.FromResult(_responder(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => responder(request, ct);
    }

    private static Task PollingTask(YouTubeCommentSource source)
        => (Task)typeof(YouTubeCommentSource).GetField("_worker", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(source)!;

    [Fact]
    public async Task HttpTimeoutRetriesFromLastPageAndRecoversComments()
    {
        var requests = new ConcurrentQueue<string>();
        var notices = new ConcurrentQueue<CommentSourceNotice>();
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int polls = 0;
        using var handler = new AsyncHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/videos", StringComparison.Ordinal))
                return Json("""{"items":[{"liveStreamingDetails":{"activeLiveChatId":"CHAT"}}]}""");
            requests.Enqueue(request.RequestUri.Query);
            switch (Interlocked.Increment(ref polls))
            {
                case 1:
                    return Json("""{"items":[],"nextPageToken":"cursor","pollingIntervalMillis":1}""");
                case 2:
                    await Task.Delay(System.Threading.Timeout.Infinite, ct); // HttpClient's own timeout, not the session token.
                    throw new InvalidOperationException("unreachable");
                default:
                    return Json("""{"items":[{"id":"new","snippet":{"displayMessage":"recovered"},"authorDetails":{"displayName":"viewer"}}],"nextPageToken":"next","pollingIntervalMillis":60000}""");
            }
        });
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);
        var http = (HttpClient)typeof(YouTubeCommentSource).GetField("_http", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(source)!;
        http.Timeout = TimeSpan.FromMilliseconds(50);
        source.Notice += notice =>
        {
            notices.Enqueue(notice);
            if (notice.Level == "info") recovered.TrySetResult();
        };
        using var cts = new CancellationTokenSource();
        source.Start(cts.Token);
        try
        {
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(cts.IsCancellationRequested);
            Assert.Equal("recovered", Assert.Single(source.Drain(10)).Message);
            Assert.Equal(3, Volatile.Read(ref polls));
            Assert.All(requests.Skip(1), query => Assert.Contains("pageToken=cursor", query));
            Assert.Equal(["warn", "info"], notices.Select(n => n.Level));
        }
        finally
        {
            cts.Cancel();
            await PollingTask(source).WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionCancellationStopsPollingDuringRequestOrRetryDelay(bool duringRetry)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notices = new ConcurrentQueue<CommentSourceNotice>();
        int polls = 0;
        using var handler = new AsyncHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/videos", StringComparison.Ordinal))
                return Json("""{"items":[{"liveStreamingDetails":{"activeLiveChatId":"CHAT"}}]}""");
            Interlocked.Increment(ref polls);
            entered.TrySetResult();
            if (duringRetry) throw new TaskCanceledException("HTTP timeout", new TimeoutException());
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);
        source.Notice += notice => { notices.Enqueue(notice); retrying.TrySetResult(); };
        using var cts = new CancellationTokenSource();
        source.Start(cts.Token);
        try
        {
            await (duringRetry ? retrying.Task : entered.Task).WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            cts.Cancel();
            await PollingTask(source).WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(1, Volatile.Read(ref polls));
        Assert.Equal(duringRetry ? 1 : 0, notices.Count);
        Assert.DoesNotContain(notices, n => n.Level == "info");
    }

    // ---- videoId 抽出 ----
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc123XYZ", "abc123XYZ")]
    [InlineData("https://www.youtube.com/watch?v=abc123XYZ&t=42s", "abc123XYZ")]
    [InlineData("https://youtu.be/abc123XYZ", "abc123XYZ")]
    [InlineData("https://youtu.be/abc123XYZ?si=xxxx", "abc123XYZ")]
    [InlineData("https://www.youtube.com/live/abc123XYZ", "abc123XYZ")]
    [InlineData("https://www.youtube.com/embed/abc123XYZ", "abc123XYZ")]
    [InlineData("https://www.youtube.com/shorts/abc123XYZ", "abc123XYZ")]
    [InlineData("abc123XYZ", "abc123XYZ")]
    public void ExtractVideoId_ParsesVariousForms(string input, string expected)
    {
        Assert.Equal(expected, YouTubeCommentSource.ExtractVideoId(input));
    }

    [Fact]
    public async Task ResolveActiveLiveChatId_ReturnsId_WhenLive()
    {
        var handler = new FakeHandler(_ => Json("""
            { "items": [ { "liveStreamingDetails": { "activeLiveChatId": "CHAT_ID_123" } } ] }
            """));
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);

        string chatId = await source.ResolveActiveLiveChatIdAsync(CancellationToken.None);

        Assert.Equal("CHAT_ID_123", chatId);
        Assert.Contains("videos?part=liveStreamingDetails", handler.RequestedUrls[0]);
        Assert.Contains("id=VIDEO", handler.RequestedUrls[0]);
        Assert.DoesNotContain("KEY", handler.RequestedUrls[0]);
        Assert.Equal("KEY", handler.Keys[0]);
    }

    [Fact]
    public async Task ResolveActiveLiveChatId_Throws_WhenVideoNotFound()
    {
        var handler = new FakeHandler(_ => Json("""{ "items": [] }"""));
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => source.ResolveActiveLiveChatIdAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ResolveActiveLiveChatId_Throws_WhenNotLive()
    {
        // ライブ配信でない (liveStreamingDetails が無い)
        var handler = new FakeHandler(_ => Json("""{ "items": [ { } ] }"""));
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => source.ResolveActiveLiveChatIdAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ResolveActiveLiveChatId_Throws_WhenNoActiveChat()
    {
        // 配信枠はあるがチャットが有効でない (activeLiveChatId が無い)
        var handler = new FakeHandler(_ => Json("""
            { "items": [ { "liveStreamingDetails": { "scheduledStartTime": "2026-01-01T00:00:00Z" } } ] }
            """));
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => source.ResolveActiveLiveChatIdAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FetchMessages_ParsesAuthorAndMessage()
    {
        var handler = new FakeHandler(_ => Json("""
            {
              "pollingIntervalMillis": 2500,
              "nextPageToken": "NEXT_TOKEN",
              "items": [
                { "snippet": { "displayMessage": "こんにちは!" }, "authorDetails": { "displayName": "太郎" } },
                { "snippet": { "displayMessage": "初見です" },   "authorDetails": { "displayName": "花子" } }
              ]
            }
            """));
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);

        var page = await source.FetchMessagesAsync("CHAT_ID", pageToken: null, CancellationToken.None);

        Assert.Equal(2, page.Comments.Count);
        Assert.Equal("太郎", page.Comments[0].Author);
        Assert.Equal("こんにちは!", page.Comments[0].Message);
        Assert.Equal("花子", page.Comments[1].Author);
        Assert.Equal("初見です", page.Comments[1].Message);
        Assert.Equal(2500, page.PollingIntervalMillis);
        Assert.Equal("NEXT_TOKEN", page.NextPageToken);
    }

    [Fact]
    public async Task FetchMessages_UsesChannelIdForViewerIdentityAndNeverFallsBackToDisplayName()
    {
        var handler = new FakeHandler(_ => Json("""
            {"items":[
              {"snippet":{"displayMessage":"nebula"},"authorDetails":{"displayName":"Same","channelId":"UCabcdefghijklmnopqrstuv"}},
              {"snippet":{"displayMessage":"nebula"},"authorDetails":{"displayName":"Same"}},
              {"snippet":{"displayMessage":"nebula"}}
            ]}
            """));
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);
        var page = await source.FetchMessagesAsync("CHAT_ID", null, CancellationToken.None);
        Assert.Equal("UCabcdefghijklmnopqrstuv", page.Comments[0].ViewerId);
        Assert.Null(page.Comments[1].ViewerId);
        Assert.Null(page.Comments[2].ViewerId);
        Assert.DoesNotContain("UCabcdefghijklmnopqrstuv", System.Text.Json.JsonSerializer.Serialize(page.Comments));
    }

    [Fact]
    public async Task FetchMessages_KeepsMessageIdAndPublishedAt_ForDeduplication()
    {
        var handler = new FakeHandler(_ => Json("""
            {
              "items": [
                { "id": "MSG1", "snippet": { "displayMessage": "やあ", "publishedAt": "2026-12-08T11:00:00.5Z" },
                  "authorDetails": { "displayName": "太郎" } }
              ]
            }
            """));
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);

        var page = await source.FetchMessagesAsync("CHAT_ID", pageToken: null, CancellationToken.None);

        var comment = Assert.Single(page.Comments);
        Assert.Equal("youtube:MSG1", comment.Id);
        Assert.Equal("youtube", comment.Source);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 11, 0, 0, 500, TimeSpan.Zero), comment.SentAt);
    }

    [Fact]
    public async Task FetchMessages_SkipsItemsWithoutDisplayMessage()
    {
        // displayMessage の無いイベント (スーパーチャットの金額のみ等) はスキップされる
        var handler = new FakeHandler(_ => Json("""
            {
              "pollingIntervalMillis": 1000,
              "items": [
                { "snippet": { }, "authorDetails": { "displayName": "無言さん" } },
                { "snippet": { "displayMessage": "やあ" }, "authorDetails": { "displayName": "太郎" } }
              ]
            }
            """));
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);

        var page = await source.FetchMessagesAsync("CHAT_ID", pageToken: null, CancellationToken.None);

        Assert.Single(page.Comments);
        Assert.Equal("太郎", page.Comments[0].Author);
    }

    [Fact]
    public async Task FetchMessages_CarriesPageTokenIntoRequest()
    {
        var handler = new FakeHandler(_ => Json("""{ "pollingIntervalMillis": 1000, "items": [] }"""));
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);

        await source.FetchMessagesAsync("CHAT_ID", pageToken: "TOKEN_ABC", CancellationToken.None);

        Assert.Contains("liveChatId=CHAT_ID", handler.RequestedUrls[0]);
        Assert.Contains("pageToken=TOKEN_ABC", handler.RequestedUrls[0]);
    }

    [Fact]
    public async Task FetchMessages_DefaultsPolling_WhenMissing()
    {
        var handler = new FakeHandler(_ => Json("""{ "items": [] }"""));
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);

        var page = await source.FetchMessagesAsync("CHAT_ID", pageToken: null, CancellationToken.None);

        Assert.True(page.PollingIntervalMillis > 0); // 既定値にフォールバック
        Assert.Null(page.NextPageToken);
        Assert.Empty(page.Comments);
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Exited, Released;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); return new(); }
            finally { Exited = true; }
        }
        protected override void Dispose(bool disposing) { Released = Exited; base.Dispose(disposing); }
    }

    [Fact]
    public async Task StopDuringDiscoveryCancelsBeforeReleasingTransport()
    {
        var handler = new WaitingHandler();
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);
        Task start = source.StartAsync(default);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await source.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.True(handler.Released);
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task ExpiredCursorStartsFreshAndTerminalFailureStopsPolling(HttpStatusCode terminal)
    {
        int n = 0;
        var handler = new FakeHandler(req => (++n) switch
        {
            1 => Json("""{"items":[{"liveStreamingDetails":{"activeLiveChatId":"CHAT"}}]}"""),
            2 => Json("""{"nextPageToken":"expired","pollingIntervalMillis":1}"""),
            3 => Json("{}", HttpStatusCode.BadRequest),
            4 => Json("""{"items":[{"snippet":{"displayMessage":"past"}}],"pollingIntervalMillis":1}"""),
            _ => Json("{}", terminal),
        });
        using var source = new YouTubeCommentSource("VIDEO", "KEY", handler);
        var notices = new ConcurrentQueue<CommentSourceNotice>();
        source.Notice += notices.Enqueue;
        await source.StartAsync(default);
        await PollingTask(source).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("pageToken=expired", handler.RequestedUrls[2]);
        Assert.DoesNotContain("pageToken", handler.RequestedUrls[3]);
        Assert.Empty(source.Drain(10));
        Assert.Contains(notices, notice => notice.PossibleGap);
        Assert.Equal("error", notices.Last().Level);
        await source.StopAsync();
    }
}
