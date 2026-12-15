using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Medoz.AiTuber.Core.Evaluation;

/// <summary>
/// 配信セッション記録の見出し (JSONL の 1 行目)。評価で「どの条件の配信か」を比較するための情報だけを持つ。
/// API キー・ペルソナの絶対パス・視聴者情報は含めない。
/// </summary>
public sealed record SessionRecordHeader
{
    /// <summary>記録形式のバージョン。</summary>
    public int Format { get; init; } = SessionRecordFile.CurrentFormat;
    public string SessionId { get; init; } = Guid.NewGuid().ToString("N");
    /// <summary>"live" (コメントのみ) / "unified" (コメント + 画面) / "commentary" (画面のみの実況専用モード)。</summary>
    public string Mode { get; init; } = "live";
    /// <summary>"cli" / "studio" / "test"。</summary>
    public string Host { get; init; } = "cli";
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
    public string PersonaName { get; init; } = "";
    public string PersonaSlug { get; init; } = "";
    /// <summary>人格・モード指示の内容ハッシュ (先頭 16 桁)。人格の変更前後を区別する。</summary>
    public string PersonaFingerprint { get; init; } = "";
    public string? SoulFileName { get; init; }
    public string Provider { get; init; } = "";
    public string Model { get; init; } = "";
    /// <summary>"safe" / "lowLatency" / "unified"。</summary>
    public string SpeechMode { get; init; } = "";
    /// <summary>コメントソースの種類 (manual / console / twitch / youtube)。チャンネル名等の接続先は含めない。</summary>
    public string Source { get; init; } = "";
    public string EngineVersion { get; init; } = "";
    /// <summary>評価に効く設定値 (バッチ間隔・フリートーク秒数・履歴ターン数など)。秘密情報は入れない。</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
    /// <summary>キャラクターの発話本文を記録したか (繰り返し・キャラらしさの振り返り用)。</summary>
    public bool RecordsSpokenText { get; init; } = true;
    /// <summary>視聴者のコメント本文・名前を記録したか。この実装では常に false (件数と出所のみ)。</summary>
    public bool RecordsViewerText { get; init; }
}

/// <summary>
/// 記録した 1 イベント (JSONL の 2 行目以降)。LiveEvent を評価に必要な項目だけに平坦化したもの。
/// 視聴者の名前・本文・ID は持たない。本文 (Text) はキャラクターの発話のみで、<see cref="LogRedactor"/> を通す。
/// </summary>
public sealed record RecordedEvent
{
    public DateTimeOffset At { get; init; }
    /// <summary>state / comments / freetalk / reply / skip / note / notice / topic / subtitle / subtitle-end / screen / turn / avatar / discarded</summary>
    public string Type { get; init; } = "";
    public string? State { get; init; }
    public string? Kind { get; init; }
    public string? Status { get; init; }
    public string? TurnId { get; init; }
    public string? Text { get; init; }
    public string? Detail { get; init; }
    public string? Level { get; init; }
    /// <summary>skip の分類 (moderation / timeout / failure / summary / other)、discarded の理由など。</summary>
    public string? Category { get; init; }
    public string? Outcome { get; init; }
    public string? Emotion { get; init; }
    public int? Segment { get; init; }
    public long? Count { get; init; }
    /// <summary>選んだコメントのうち最も古いものの経過秒数 (投稿時刻が分かる場合)。</summary>
    public double? AgeSec { get; init; }
    public IReadOnlyList<string>? Sources { get; init; }
}

/// <summary>読み込んだ記録。<see cref="SkippedLines"/> は壊れて読めなかった行数 (強制終了で最終行が欠けた場合など)。</summary>
public sealed record SessionRecord(SessionRecordHeader Header, IReadOnlyList<RecordedEvent> Events, int SkippedLines);

/// <summary>セッション記録ファイル (JSONL) の保存先・読み書き・保持期間の処理。</summary>
public static class SessionRecordFile
{
    public const int CurrentFormat = 1;
    public const string Extension = ".jsonl";
    public const string MetricsExtension = ".metrics.json";

    /// <summary>JSON の書式 (camelCase・null 省略・日本語をエスケープしない)。</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>記録の保存ディレクトリ: <c>&lt;dataDir&gt;/&lt;slug&gt;/sessions</c>。</summary>
    public static string SessionsDir(string dataDir, string slug) => Path.Combine(dataDir, slug, "sessions");

    /// <summary>評価記録 (Markdown) の保存ディレクトリ: <c>&lt;dataDir&gt;/&lt;slug&gt;/evaluations</c>。</summary>
    public static string EvaluationsDir(string dataDir, string slug) => Path.Combine(dataDir, slug, "evaluations");

    /// <summary>記録ファイル名 (<c>yyyyMMdd-HHmmss-&lt;id8&gt;.jsonl</c>)。</summary>
    public static string FileNameFor(SessionRecordHeader header)
    {
        string id = header.SessionId.Length > 8 ? header.SessionId[..8] : header.SessionId;
        return $"{header.StartedAt:yyyyMMdd-HHmmss}-{SafeName(id)}{Extension}";
    }

    /// <summary>人格本文とモード指示の内容から指紋を作る (内容の同一性確認用。復元はできない)。</summary>
    public static string Fingerprint(params string?[] parts)
    {
        var sb = new StringBuilder();
        foreach (string? part in parts)
        {
            sb.Append(part ?? "").Append('\u001f');
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    /// <summary>記録を読み込む。1 行目が見出しでなければ例外。壊れた行は読み飛ばして数える。</summary>
    public static SessionRecord Read(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        string? first = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(first))
        {
            throw new InvalidDataException($"記録ファイルが空です: {path}");
        }
        SessionRecordHeader header;
        try
        {
            using var doc = JsonDocument.Parse(first);
            if (!doc.RootElement.TryGetProperty("type", out var type) || type.GetString() != "header" ||
                !doc.RootElement.TryGetProperty("header", out var body))
            {
                throw new InvalidDataException($"記録ファイルの 1 行目が見出しではありません: {path}");
            }
            header = body.Deserialize<SessionRecordHeader>(JsonOptions)
                     ?? throw new InvalidDataException($"見出しを読めません: {path}");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"記録ファイルの見出しが壊れています: {path}", ex);
        }
        if (header.Format > CurrentFormat)
        {
            throw new InvalidDataException($"未知の記録形式 (format {header.Format}) です: {path}");
        }

        var events = new List<RecordedEvent>();
        int skipped = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            try
            {
                RecordedEvent? e = JsonSerializer.Deserialize<RecordedEvent>(line, JsonOptions);
                if (e is null || string.IsNullOrEmpty(e.Type))
                {
                    skipped++;
                    continue;
                }
                events.Add(e);
            }
            catch (JsonException)
            {
                skipped++;
            }
        }
        return new SessionRecord(header, events, skipped);
    }

    /// <summary>保存ディレクトリ内の記録を新しい順に列挙する。</summary>
    public static IReadOnlyList<string> List(string sessionsDir)
        => Directory.Exists(sessionsDir)
            ? Directory.GetFiles(sessionsDir, "*" + Extension).OrderByDescending(f => f, StringComparer.Ordinal).ToArray()
            : [];

    /// <summary>
    /// 保持期間を過ぎた記録 (*.jsonl / *.metrics.json) を列挙し、apply なら削除する。
    /// 対象は保存ディレクトリ直下のこの形式のファイルだけで、評価記録 (人がレビューした Markdown) や他のファイルは消さない。
    /// 期限はファイル名の日時ではなく最終更新時刻で判定する。
    /// </summary>
    public static IReadOnlyList<string> Purge(string sessionsDir, TimeSpan olderThan, bool apply, DateTimeOffset? now = null)
    {
        if (!Directory.Exists(sessionsDir))
        {
            return [];
        }
        if (olderThan <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(olderThan), "保持期間は正の値にしてください。");
        }
        DateTimeOffset cutoff = (now ?? DateTimeOffset.Now) - olderThan;
        var targets = Directory.GetFiles(sessionsDir)
            .Where(IsManagedArtifact)
            .Where(f => File.GetLastWriteTimeUtc(f) < cutoff.UtcDateTime)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();
        if (apply)
        {
            foreach (string file in targets)
            {
                // Recheck after preview/enumeration; a changed or linked file is never a cleanup target.
                if (IsManagedArtifact(file) && File.GetLastWriteTimeUtc(file) < cutoff.UtcDateTime) File.Delete(file);
            }
        }
        return targets;
    }

    private static bool IsManagedArtifact(string path)
    {
        try
        {
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(path))!); dir is not null; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            bool metrics = path.EndsWith(MetricsExtension, StringComparison.Ordinal);
            if (!metrics && !path.EndsWith(Extension, StringComparison.Ordinal)) return false;
            // Filename AND explicit header contract must agree. Extensions alone do not prove ownership.
            using var reader = new StreamReader(path);
            string json = metrics ? reader.ReadToEnd() : reader.ReadLine() ?? "";
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("header", out var body) ||
                body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("format", out var format) ||
                !format.TryGetInt32(out int version) || version != CurrentFormat ||
                !body.TryGetProperty("sessionId", out var id) || id.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(id.GetString()) || !body.TryGetProperty("startedAt", out var started) ||
                !started.TryGetDateTimeOffset(out _) || !body.TryGetProperty("mode", out var mode) ||
                mode.GetString() is not ("live" or "unified" or "commentary")) return false;
            if (metrics ? !root.TryGetProperty("metrics", out _) :
                !root.TryGetProperty("type", out var type) || type.GetString() != "header") return false;
            var header = body.Deserialize<SessionRecordHeader>(JsonOptions)!;
            string expected = FileNameFor(header);
            if (metrics) expected = expected[..^Extension.Length] + MetricsExtension;
            return Path.GetFileName(path) == expected;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        { return false; }
    }

    internal static string SafeName(string value)
        => new(value.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
}

/// <summary>
/// 記録ファイルへの追記 (スレッドセーフ)。書き込みに失敗したら記録を止めて <see cref="Error"/> に理由を残し、
/// 配信ループには例外を伝えない (記録の失敗で配信を止めない)。
/// </summary>
public sealed class SessionRecordWriter : IDisposable
{
    private readonly object _lock = new();
    private StreamWriter? _writer;

    public string Path { get; }

    /// <summary>書き込みに失敗した理由 (失敗していなければ null)。</summary>
    public string? Error { get; private set; }

    /// <summary>新しい記録ファイルを作って見出しを書く。既存ファイルは上書きしない (例外)。</summary>
    public SessionRecordWriter(string path, SessionRecordHeader header)
    {
        Path = path;
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        try { _writer.WriteLine(JsonSerializer.Serialize(new { type = "header", header }, SessionRecordFile.JsonOptions)); }
        catch { _writer.Dispose(); _writer = null; throw; }
    }

    public void Append(RecordedEvent recorded)
    {
        lock (_lock)
        {
            if (_writer is null)
            {
                return;
            }
            try
            {
                _writer.WriteLine(JsonSerializer.Serialize(recorded, SessionRecordFile.JsonOptions));
            }
            catch (Exception ex)
            {
                Error = ex.GetType().Name;
                try { _writer.Dispose(); } catch { }
                _writer = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
    }
}
