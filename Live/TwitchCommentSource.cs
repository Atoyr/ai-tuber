using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace Medoz.Live;

/// <summary>
/// Twitch のライブ配信チャットを取得する <see cref="ICommentSource"/> 実装。
///
/// Twitch IRC (irc.chat.twitch.tv:6697) へ <b>匿名 (read-only) 接続</b>する。
/// <c>NICK justinfan&lt;数字&gt;</c> でログインすれば OAuth もトークンも不要で視聴者コメントを読める。
/// display-name タグを得るため <c>CAP REQ :twitch.tv/tags</c> を要求する。
///
/// サーバの <c>PING</c> には <c>PONG</c> を返す (返さないと切断される)。
/// 切断・例外時はログを出して数秒後に自動再接続し、ループを殺さない。キャンセルで綺麗に停止する。
///
/// IRC 行のパースは副作用の無い static メソッド (<see cref="ParseLine"/> /
/// <see cref="TryParseComment"/> / <see cref="IsPing"/> / <see cref="NormalizeChannel"/>) に
/// 分離してあり、ここがユニットテストの主対象。
/// </summary>
public class TwitchCommentSource : ICommentSource, IDropCounter, ICommentSourceDiagnostics, ICommentArrivalNotifier
{
    private const string Host = "irc.chat.twitch.tv";
    private const int Port = 6697;

    /// <summary>切断・例外時の再接続待機時間 (ミリ秒)</summary>
    private const int ReconnectDelayMs = 5000;

    private readonly string _channel;
    private readonly TimeSpan _idleTimeout;
    private readonly string _nick;
    private readonly Func<CancellationToken, Task<Stream>> _connect;

    private readonly BoundedCommentQueue _queue = new();
    private Task? _worker;

    /// <inheritdoc />
    public event Action? CommentArrived
    {
        add => _queue.CommentArrived += value;
        remove => _queue.CommentArrived -= value;
    }

    /// <param name="channelOrUrl">チャンネル名 (素の名前 / <c>#name</c> / <c>twitch.tv/name</c> URL のいずれでも可)</param>
    /// <param name="connectionFactory">
    /// テスト用に注入する接続ファクトリ。未指定なら TLS で本番の Twitch IRC に接続する。
    /// 再接続のたびに呼ばれ、その都度新しいストリームを返す想定。
    /// </param>
    /// <param name="idleTimeout">受信待ち上限。既定は6分。</param>
    public TwitchCommentSource(string channelOrUrl, Func<CancellationToken, Stream>? connectionFactory = null,
        TimeSpan? idleTimeout = null)
    {
        _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(6);
        if (_idleTimeout <= TimeSpan.Zero || _idleTimeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        _channel = NormalizeChannel(channelOrUrl);
        _nick = "justinfan" + Random.Shared.Next(10000, 99999);
        _connect = connectionFactory is null ? DefaultConnect : token => Task.FromResult(connectionFactory(token));
    }

    /// <summary>接続先チャンネル名 (正規化済み・小文字)。</summary>
    public string Channel => _channel;

    // ---- 接続 (本番) ----

    private static async Task<Stream> DefaultConnect(CancellationToken ct)
    {
        var client = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await client.ConnectAsync(Host, Port, timeout.Token);
            var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            try { await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Host }, timeout.Token); }
            catch { ssl.Dispose(); throw; }
            // SslStream と TcpClient の両方を確実に破棄できるよう合成ストリームで包む
            return new OwningStream(ssl, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public void Start(CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_cleanup is not null, this);
            if (_worker is not null) throw new InvalidOperationException("Twitch source already started.");
            var token = _stop.Token;
            _registration = ct.Register(_stop.Cancel);
            _worker = Task.Run(() => RunLoopAsync(token));
        }
    }

    /// <summary>接続・切断・再接続の通知 (Studio の配信ログに流す)。</summary>
    public event Action<CommentSourceNotice>? Notice;

    private void RaiseNotice(CommentSourceNotice notice)
    {
        try { Notice?.Invoke(notice); }
        catch { /* 通知先の例外で受信ループを止めない */ }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        bool connectedOnce = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using Stream stream = await _connect(ct);
                using var reader = new StreamReader(stream, new UTF8Encoding(false));
                using var writer = new StreamWriter(stream, new UTF8Encoding(false))
                {
                    AutoFlush = true,
                    NewLine = "\r\n",
                };

                // 匿名ログイン + タグ要求 + チャンネル参加 (PASS は不要)
                await writer.WriteLineAsync(("CAP REQ :twitch.tv/tags").AsMemory(), ct);
                await writer.WriteLineAsync(($"NICK {_nick}").AsMemory(), ct);
                await writer.WriteLineAsync(($"JOIN #{_channel}").AsMemory(), ct);
                RaiseNotice(connectedOnce
                    ? new CommentSourceNotice("twitch", "warn",
                        $"Twitch #{_channel} に再接続しました。切断中のコメントは取得できていない可能性があります (Twitch IRC は過去分を再送しません)",
                        PossibleGap: true)
                    : new CommentSourceNotice("twitch", "info", "Twitch に参加しました"));
                connectedOnce = true;

                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (!ct.IsCancellationRequested)
                {
                    idle.CancelAfter(_idleTimeout);
                    string? line = await reader.ReadLineAsync(idle.Token);
                    if (line is null) break;
                    if (line.Length > 16384 || line.Contains('\0')) continue;
                    if (line.StartsWith("RECONNECT", StringComparison.Ordinal) || line.Contains(" RECONNECT", StringComparison.Ordinal) && ParseLine(line).Command == "RECONNECT") break;
                    if (IsPing(line))
                    {
                        // PONG を返さないとサーバに切断される
                        await writer.WriteLineAsync((BuildPong(line)).AsMemory(), ct);
                        continue;
                    }

                    if (TryParseComment(line, out var comment, _channel))
                    {
                        _queue.Enqueue(comment);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                RaiseNotice(new CommentSourceNotice("twitch", "warn",
                    $"Twitch の接続が切れました ({ex.GetType().Name})。{ReconnectDelayMs / 1000}秒後に再接続します", PossibleGap: true));
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            // 切断・EOF・例外のいずれでもここに来る。少し待ってから再接続する。
            try
            {
                await Task.Delay(ReconnectDelayMs, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public IReadOnlyList<Comment> Drain(int max) => _queue.Drain(max);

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
        }
    }

    // ================= 以下、純粋 (副作用なし) なパース処理 =================

    /// <summary>パース済みの IRC メッセージ (テスト用に公開)。</summary>
    /// <param name="Tags"><c>@key=value;...</c> の展開結果。無ければ空。</param>
    /// <param name="Prefix"><c>:</c> の直後の送信元 (例 <c>login!login@login.tmi.twitch.tv</c>)。無ければ null。</param>
    /// <param name="Command">コマンド (<c>PRIVMSG</c> / <c>PING</c> / <c>JOIN</c> / 数値応答など)。</param>
    /// <param name="Parameters">トレーリング (<c>:</c> 以降) を除いたパラメータ列。</param>
    /// <param name="Trailing"><c>:</c> 以降の本文。無ければ null。</param>
    public sealed record IrcMessage(
        IReadOnlyDictionary<string, string> Tags,
        string? Prefix,
        string Command,
        IReadOnlyList<string> Parameters,
        string? Trailing);

    /// <summary>
    /// IRC 行を <c>[@tags] [:prefix] COMMAND [params] [:trailing]</c> に分解する。
    /// トレーリング開始は最初の <c>" :"</c> なので、本文中の <c>:</c> や絵文字はそのまま保持される。
    /// </summary>
    public static IrcMessage ParseLine(string line)
    {
        string rest = line ?? string.Empty;

        // 1) タグ (@...)
        IReadOnlyDictionary<string, string> tags;
        if (rest.StartsWith('@'))
        {
            int sp = rest.IndexOf(' ');
            string tagSection = sp < 0 ? rest[1..] : rest[1..sp];
            tags = ParseTags(tagSection);
            rest = sp < 0 ? string.Empty : rest[(sp + 1)..];
        }
        else
        {
            tags = new Dictionary<string, string>();
        }

        // 2) プレフィックス (:...)
        string? prefix = null;
        if (rest.StartsWith(':'))
        {
            int sp = rest.IndexOf(' ');
            if (sp < 0)
            {
                prefix = rest[1..];
                rest = string.Empty;
            }
            else
            {
                prefix = rest[1..sp];
                rest = rest[(sp + 1)..];
            }
        }

        // 3) トレーリング (最初の " :" 以降)
        string? trailing = null;
        int trailingAt = rest.IndexOf(" :", StringComparison.Ordinal);
        if (trailingAt >= 0)
        {
            trailing = rest[(trailingAt + 2)..];
            rest = rest[..trailingAt];
        }
        else if (rest.StartsWith(':'))
        {
            // パラメータが無く先頭がトレーリングのみ (例: "PING" は該当しないが保険)
            trailing = rest[1..];
            rest = string.Empty;
        }

        // 4) コマンド + パラメータ
        var tokens = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string command = tokens.Length > 0 ? tokens[0] : string.Empty;
        var parameters = tokens.Length > 1 ? tokens[1..] : Array.Empty<string>();

        return new IrcMessage(tags, prefix, command, parameters, trailing);
    }

    /// <summary><c>key=value;key2=value2;...</c> 形式のタグ列を辞書に展開する。</summary>
    public static IReadOnlyDictionary<string, string> ParseTags(string tagSection)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(tagSection))
        {
            return dict;
        }
        foreach (var pair in tagSection.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0)
            {
                dict[pair] = string.Empty;
            }
            else
            {
                dict[pair[..eq]] = DecodeTag(pair.AsSpan(eq + 1));
            }
        }
        return dict;
    }

    /// <summary>
    /// タグのエスケープを一度だけ展開する。制御文字は利用前に拒否する。
    /// </summary>
    private static string DecodeTag(ReadOnlySpan<char> raw)
    {
        if (!raw.Contains('\\')) return raw.ToString();
        var result = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\') result.Append(raw[i]);
            else if (++i < raw.Length)
                result.Append(raw[i] switch { ':' => ';', 's' => ' ', 'r' => '\r', 'n' => '\n', var c => c });
        }
        return result.ToString();
    }

    /// <summary>
    /// PRIVMSG 行なら著者・本文を取り出して true を返す。それ以外 (JOIN / PING / システム通知等) は false。
    /// 著者名はタグ <c>display-name</c>、空なら login 名 (プレフィックスの <c>!</c> より前) にフォールバックする。
    /// </summary>
    public static bool TryParseComment(string line, out Comment comment)
        => TryParseComment(line, out comment, null);

    private static bool TryParseComment(string line, out Comment comment, string? channel)
    {
        comment = default!;
        if (string.IsNullOrEmpty(line) || line.Length > 16384 || line.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            return false;
        }

        var msg = ParseLine(line);
        if (msg.Command != "PRIVMSG" || msg.Parameters.Count != 1 || !msg.Parameters[0].StartsWith('#') ||
            msg.Parameters[0].Length == 1 || string.IsNullOrWhiteSpace(msg.Prefix) ||
            (channel is not null && !msg.Parameters[0].Equals("#" + channel, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        string? body = msg.Trailing;
        if (string.IsNullOrEmpty(body))
        {
            return false;
        }

        if (msg.Tags.Values.Any(value => value.Length > 1024 || value.Any(char.IsControl))) return false;
        string author = ResolveAuthor(msg);
        comment = new Comment(author, body)
        {
            // 再接続時の重複排除と鮮度判定のため、メッセージ ID と送信時刻を保持する (無ければ null)
            Id = msg.Tags.TryGetValue("id", out string? id) && !string.IsNullOrEmpty(id) ? "twitch:" + id : null,
            Source = "twitch",
            ViewerId = msg.Tags.TryGetValue("user-id", out string? viewerId) && !string.IsNullOrEmpty(viewerId) ? viewerId : null,
            SentAt = msg.Tags.TryGetValue("tmi-sent-ts", out string? ts) && long.TryParse(ts, out long ms) && ms > 0 && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                : null,
        };
        return true;
    }

    /// <summary>display-name タグ (空でない) を優先し、無ければプレフィックスの login 名を使う。</summary>
    private static string ResolveAuthor(IrcMessage msg)
    {
        if (msg.Tags.TryGetValue("display-name", out var displayName) && !string.IsNullOrWhiteSpace(displayName))
        {
            return displayName;
        }

        string? login = ExtractLogin(msg.Prefix);
        return string.IsNullOrEmpty(login) ? "名無し" : login;
    }

    /// <summary><c>login!login@login.tmi.twitch.tv</c> から login 部分を取り出す。</summary>
    private static string? ExtractLogin(string? prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return null;
        }
        int bang = prefix.IndexOf('!');
        if (bang > 0)
        {
            return prefix[..bang];
        }
        int at = prefix.IndexOf('@');
        return at > 0 ? prefix[..at] : prefix;
    }

    /// <summary>サーバの生存確認 (<c>PING :xxx</c>) かどうか。</summary>
    public static bool IsPing(string line)
        => !string.IsNullOrEmpty(line)
           && string.Equals(ParseLine(line).Command, "PING", StringComparison.Ordinal);

    /// <summary>
    /// PING 行に対して返すべき <c>PONG :xxx</c> 応答文字列を組み立てる。
    /// ペイロードは PING のトレーリングをそのまま反射する。
    /// </summary>
    public static string BuildPong(string line)
    {
        string? payload = ParseLine(line).Trailing;
        return string.IsNullOrEmpty(payload) ? "PONG" : $"PONG :{payload}";
    }

    /// <summary>
    /// チャンネル指定を正規化する。<c>twitch.tv/Name</c> URL / <c>#Name</c> / 素の <c>Name</c> の
    /// いずれも受け付け、小文字のチャンネル名を返す。
    /// </summary>
    public static string NormalizeChannel(string channelOrUrl)
    {
        if (string.IsNullOrWhiteSpace(channelOrUrl) || channelOrUrl.Any(char.IsControl))
        {
            throw new ArgumentException("チャンネル名または twitch.tv の URL を指定してください。", nameof(channelOrUrl));
        }

        string value = channelOrUrl.Trim();

        if (value.Contains("twitch.tv", StringComparison.OrdinalIgnoreCase))
        {
            string withScheme = value.Contains("://", StringComparison.Ordinal) ? value : "https://" + value;
            if (Uri.TryCreate(withScheme, UriKind.Absolute, out var uri)
                && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0
                && (uri.Host == "twitch.tv" || uri.Host.EndsWith(".twitch.tv", StringComparison.OrdinalIgnoreCase)))
            {
                var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length > 0)
                {
                    value = segments[0];
                }
            }
        }

        value = value.TrimStart('#').Trim();
        if (value.Length is 0 or > 25 || value.Any(ch => ch != '_' && !char.IsAsciiLetterOrDigit(ch)))
        {
            throw new ArgumentException("チャンネル名の形式が不正です。", nameof(channelOrUrl));
        }

        return value.ToLowerInvariant();
    }

    /// <summary>SslStream と、その土台の TcpClient をまとめて破棄するためのラッパー。</summary>
    private sealed class OwningStream : Stream
    {
        private readonly Stream _inner;
        private readonly IDisposable _owned;

        public OwningStream(Stream inner, IDisposable owned)
        {
            _inner = inner;
            _owned = owned;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            => _inner.ReadAsync(buffer, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            => _inner.WriteAsync(buffer, ct);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _owned.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
