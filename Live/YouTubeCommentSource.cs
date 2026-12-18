using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Medoz.Live;

/// <summary>
/// YouTube Live のコメントを取得する <see cref="ICommentSource"/> 実装。
/// YouTube Data API v3 を HttpClient で直接叩く (Google.Apis パッケージは使わない)。
///
/// 挙動は Python版 pytchat 利用 (comment_worker_youtube) に合わせ、
/// 「接続以降に投稿された新規コメントのみ」を流す (初回ページの既存コメントはスキップ)。
///
/// クォータ配慮のため liveChatMessages.list が返す pollingIntervalMillis に従って待機し、
/// nextPageToken を引き継いでポーリングする。
/// </summary>
public class YouTubeCommentSource : ICommentSource, IDropCounter, ICommentSourceDiagnostics, ICommentArrivalNotifier
{
    private const string ApiBase = "https://www.googleapis.com/youtube/v3/";

    /// <summary>pollingIntervalMillis が取得できない場合の待機時間 (ミリ秒)</summary>
    private const int DefaultPollIntervalMs = 5000;

    /// <summary>HTTP エラーなどで一時的に失敗したときの再試行待機時間 (ミリ秒)</summary>
    private const int RetryDelayMs = 5000;

    private readonly string _videoId;
    private readonly string _apiKey;
    private readonly HttpClient _http;

    private readonly BoundedCommentQueue _queue = new();
    private Task? _worker;

    /// <inheritdoc />
    public event Action? CommentArrived
    {
        add => _queue.CommentArrived += value;
        remove => _queue.CommentArrived -= value;
    }

    /// <summary>1ページ分の取得結果</summary>
    public record ChatPage(IReadOnlyList<Comment> Comments, string? NextPageToken, int PollingIntervalMillis);

    /// <param name="videoIdOrUrl">videoId または YouTube の視聴 URL</param>
    /// <param name="apiKey">YouTube Data API v3 の APIキー</param>
    /// <param name="handler">テスト用に注入する HttpMessageHandler (未指定なら既定の HttpClient を生成)</param>
    public YouTubeCommentSource(string videoIdOrUrl, string apiKey, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(videoIdOrUrl))
        {
            throw new ArgumentException("videoId または URL を指定してください。", nameof(videoIdOrUrl));
        }
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("YouTube API キーを指定してください。", nameof(apiKey));
        }

        _videoId = ExtractVideoId(videoIdOrUrl);
        _apiKey = apiKey;
        // handler 注入時もラップした HttpClient を自前で破棄する
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(30); // 応答しない API で停止・再試行が遅れないよう期限を設ける
    }

    /// <summary>
    /// videoId、または YouTube の各種 URL 形式から videoId を抽出する。
    /// 対応: watch?v=XXXX / youtu.be/XXXX / live/XXXX / embed/XXXX / shorts/XXXX。
    /// URL でなければそのまま videoId とみなす。
    /// </summary>
    public static string ExtractVideoId(string input)
    {
        string value = input.Trim();

        if (!value.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)
            && !value.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            // URL でない → videoId そのものとして扱う
            return value;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            // youtu.be/XXXX
            if (uri.Host.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
            {
                string path = uri.AbsolutePath.Trim('/');
                if (path.Length > 0)
                {
                    return path.Split('/')[0];
                }
            }

            // youtube.com/watch?v=XXXX
            string? v = GetQueryValue(uri.Query, "v");
            if (!string.IsNullOrEmpty(v))
            {
                return v;
            }

            // youtube.com/live/XXXX, /embed/XXXX, /shorts/XXXX
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            if (segments.Length >= 2
                && (segments[0].Equals("live", StringComparison.OrdinalIgnoreCase)
                    || segments[0].Equals("embed", StringComparison.OrdinalIgnoreCase)
                    || segments[0].Equals("shorts", StringComparison.OrdinalIgnoreCase)))
            {
                return segments[1];
            }
        }

        // ここまでで抽出できなければ最後の手段として v= を正規表現で拾う
        var match = Regex.Match(value, @"[?&]v=([^&]+)");
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        throw new ArgumentException($"URL から videoId を抽出できませんでした: {input}", nameof(input));
    }

    /// <summary>クエリ文字列 (先頭 '?' 有無どちらでも可) から指定キーの値を取り出す</summary>
    private static string? GetQueryValue(string query, string key)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0)
            {
                continue;
            }
            if (pair[..eq].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }
        return null;
    }

    public void Start(CancellationToken ct) => StartAsync(ct).GetAwaiter().GetResult();

    public async Task StartAsync(CancellationToken ct)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_cleanup is not null, this);
            if (_worker is not null) throw new InvalidOperationException("YouTube source already started.");
            _registration = ct.Register(_stop.Cancel);
            token = _stop.Token;
            _worker = Task.Run(RunAsync);
        }
        await ready.Task.ConfigureAwait(false);

        async Task RunAsync()
        {
            try
            {
                string chat = await ResolveActiveLiveChatIdAsync(token).ConfigureAwait(false);
                ready.TrySetResult();
                await PollLoopAsync(chat, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { ready.TrySetCanceled(token); }
            catch (Exception ex) { ready.TrySetException(ex); }
        }
    }

    /// <summary>
    /// videos.list で対象動画の activeLiveChatId を取得する。
    /// 動画が存在しない / ライブ配信でない / チャットが無効な場合は分かりやすい例外を投げる。
    /// </summary>
    public async Task<string> ResolveActiveLiveChatIdAsync(CancellationToken ct)
    {
        string url = $"{ApiBase}videos?part=liveStreamingDetails&id={Uri.EscapeDataString(_videoId)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("x-goog-api-key", _apiKey);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        if (!doc.RootElement.TryGetProperty("items", out var items) || items.GetArrayLength() == 0)
        {
            throw new InvalidOperationException($"動画が見つかりません (videoId={_videoId})。videoId を確認してください。");
        }

        var item = items[0];
        if (!item.TryGetProperty("liveStreamingDetails", out var details))
        {
            throw new InvalidOperationException($"この動画はライブ配信ではありません (videoId={_videoId})。");
        }

        if (!details.TryGetProperty("activeLiveChatId", out var chatId) || chatId.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException(
                $"アクティブなライブチャットがありません (videoId={_videoId})。配信が開始済みでチャットが有効か確認してください。");
        }

        return chatId.GetString()!;
    }

    /// <summary>
    /// liveChatMessages.list を 1 回叩き、コメント一覧・nextPageToken・pollingIntervalMillis を返す。
    /// </summary>
    public async Task<ChatPage> FetchMessagesAsync(string liveChatId, string? pageToken, CancellationToken ct)
    {
        string url = $"{ApiBase}liveChatMessages?liveChatId={Uri.EscapeDataString(liveChatId)}"
                   + $"&part=snippet,authorDetails";
        if (!string.IsNullOrEmpty(pageToken))
        {
            url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("x-goog-api-key", _apiKey);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        var comments = new List<Comment>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                string author = item.TryGetProperty("authorDetails", out var ad)
                    && ad.TryGetProperty("displayName", out var name) && name.ValueKind == JsonValueKind.String
                    ? name.GetString()!
                    : "名無し";

                string? message = null;
                if (item.TryGetProperty("snippet", out var snippet)
                    && snippet.TryGetProperty("displayMessage", out var msg) && msg.ValueKind == JsonValueKind.String)
                {
                    message = msg.GetString();
                }

                // テキストコメント以外 (スーパーチャットの金額のみ等) は displayMessage が無いのでスキップ
                if (!string.IsNullOrEmpty(message))
                {
                    comments.Add(new Comment(author, message)
                    {
                        // 再試行時の重複排除と鮮度判定のため、メッセージ ID と投稿時刻を保持する
                        Id = item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                             && !string.IsNullOrEmpty(idProp.GetString())
                            ? "youtube:" + idProp.GetString()
                            : null,
                        Source = "youtube",
                        ViewerId = ad.ValueKind == JsonValueKind.Object && ad.TryGetProperty("channelId", out var channelId)
                                   && channelId.ValueKind == JsonValueKind.String ? channelId.GetString() : null,
                        SentAt = snippet.TryGetProperty("publishedAt", out var pub) && pub.ValueKind == JsonValueKind.String
                                 && DateTimeOffset.TryParse(pub.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                                     System.Globalization.DateTimeStyles.AssumeUniversal, out var sentAt)
                            ? sentAt
                            : null,
                    });
                }
            }
        }

        string? nextPageToken = root.TryGetProperty("nextPageToken", out var tok) && tok.ValueKind == JsonValueKind.String
            ? tok.GetString()
            : null;

        int pollingMs = root.TryGetProperty("pollingIntervalMillis", out var poll)
            && poll.TryGetInt32(out int ms)
            ? ms
            : DefaultPollIntervalMs;

        return new ChatPage(comments, nextPageToken, pollingMs);
    }

    private async Task PollLoopAsync(string liveChatId, CancellationToken ct)
    {
        string? pageToken = null;
        int failures = 0;
        bool failing = false;
        bool firstPage = true; // 接続以降の新規コメントのみを流す (初回ページの既存分は捨てる)

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var page = await FetchMessagesAsync(liveChatId, pageToken, ct);

                if (!firstPage)
                {
                    foreach (var comment in page.Comments)
                    {
                        _queue.Enqueue(comment);
                    }
                }
                firstPage = false;
                pageToken = page.NextPageToken;
                failures = 0;
                if (failing)
                {
                    failing = false;
                    RaiseNotice(new CommentSourceNotice("youtube", "info",
                        "YouTube コメントの取得が復旧しました (同じ位置から再開。重複は ID で除外されます)"));
                }

                int delayMs = page.PollingIntervalMillis > 0 ? page.PollingIntervalMillis : DefaultPollIntervalMs;
                await Task.Delay(delayMs, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 一時的な HTTP エラー等ではループを殺さず、ログを出して再試行する
                if (ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest } && pageToken is not null)
                {
                    pageToken = null;
                    firstPage = true;
                    RaiseNotice(new("youtube", "warn", "ページ位置を再取得します。取得できないコメントがある可能性があります。", PossibleGap: true));
                    continue;
                }
                if (ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Forbidden or
                    System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone })
                {
                    RaiseNotice(new("youtube", "error", "権限または配信状態を確認してください。コメント取得を停止しました。"));
                    break;
                }
                if (!failing)
                {
                    failing = true;
                    RaiseNotice(new CommentSourceNotice("youtube", "warn",
                        $"YouTube コメントの取得に失敗しました ({ex.GetType().Name})。{RetryDelayMs / 1000}秒から間隔を延ばして再試行します"));
                }
                try
                {
                    await Task.Delay(RetryDelayMs * (1 << Math.Min(4, failures++)), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    public IReadOnlyList<Comment> Drain(int max) => _queue.Drain(max);

    /// <summary>取得失敗・復旧の通知 (Studio の配信ログに流す)。</summary>
    public event Action<CommentSourceNotice>? Notice;

    private void RaiseNotice(CommentSourceNotice notice)
    {
        try { Notice?.Invoke(notice); }
        catch { /* 通知先の例外でポーリングを止めない */ }
    }

    /// <summary>キュー上限超過・空コメントで破棄した件数。</summary>
    public long DroppedCount => _queue.DroppedCount;

    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenRegistration _registration;
    private readonly object _gate = new();
    private Task? _cleanup;

    public void Dispose() => _ = StopAsync();

    public ValueTask StopAsync()
    {
        lock (_gate) return new(_cleanup ??= CleanupAsync());
    }

    private async Task CleanupAsync()
    {
        await _stop.CancelAsync();
        try { if (_worker is not null) await _worker.ConfigureAwait(false); }
        finally
        {
            await _registration.DisposeAsync();
            _stop.Dispose();
            _http.Dispose();
        }
    }

}
