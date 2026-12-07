using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Medoz.AiTuber.Core;

/// <summary>公開操作の状態 (design.md「投稿、障害、運用」)。</summary>
public enum PublishStatus
{
    /// <summary>リクエスト直前に記録。これが最後の状態のまま残っていれば、途中で落ちた = 成否不明。</summary>
    Pending,
    /// <summary>公開が確定した。</summary>
    Succeeded,
    /// <summary>公開されていないことが確定した (送信前の失敗・相手が明示的に拒否)。</summary>
    Failed,
    /// <summary>成否不明 (タイムアウト・通信断・送信中のキャンセル等)。自動再送せず手動で確認する。</summary>
    Unknown,
    /// <summary>dry-run (公開していない)。</summary>
    DryRun,
}

/// <summary>publish-log.jsonl の1行。同じ OperationId の最後の行がその操作の現在状態。</summary>
public sealed record PublishLogEntry(
    [property: JsonPropertyName("operationId")] string OperationId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("status")] PublishStatus Status,
    [property: JsonPropertyName("at")] DateTimeOffset At,
    [property: JsonPropertyName("contentSha256")] string ContentSha256,
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("detail")] string? Detail);

/// <summary>
/// 公開操作の記録 (data/&lt;slug&gt;/publish-log.jsonl。追記のみ)。
/// 送信前に Pending を書き、結果で Succeeded / Failed / Unknown を追記する。
/// 認証情報は記録しない (呼び出し側は本文と分類済みのエラーメッセージだけを渡す)。
/// </summary>
public sealed class PublishLog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string _path;
    private readonly Func<DateTimeOffset> _clock;

    public PublishLog(string path, Func<DateTimeOffset>? clock = null)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    /// <summary>既定の保存先 (data/&lt;slug&gt;/publish-log.jsonl)。</summary>
    public static string PathFor(AppConfig config, string slug) => Path.Combine(config.DataDir, slug, "publish-log.jsonl");

    public string FilePath => _path;

    private string LockPath => _path + ".lock";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    /// <summary>1行追記する (プロセス間ロック付き)。</summary>
    public void Append(PublishLogEntry entry)
    {
        EnsureDirectory();
        using (SafeFile.AcquireLock(LockPath, LockTimeout))
        {
            AppendLocked(entry);
        }
    }

    /// <summary>
    /// 公開前の予約: 同じ種類の未解決操作が無ければ Pending を追記し、空を返す。あれば何も書かずにそれらを返す。
    /// 確認と追記を1つのプロセス間ロック (OS がプロセス終了時に解放するロックファイル) の中で行うため、
    /// 複数プロセス・複数スレッドの公開処理が同時に確認を通過して二重に公開することはない。
    /// Pending はディスクへ flush してから返るので、公開中にクラッシュしても未解決として残り、次回の公開を止める。
    /// </summary>
    public IReadOnlyList<PublishLogEntry> TryReserve(PublishLogEntry pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (pending.Status != PublishStatus.Pending)
        {
            throw new ArgumentException("予約は Pending の記録だけです。", nameof(pending));
        }
        EnsureDirectory();
        using (SafeFile.AcquireLock(LockPath, LockTimeout))
        {
            var unresolved = UnresolvedOf(ReadAllLocked(), pending.Kind);
            if (unresolved.Count > 0)
            {
                return unresolved;
            }
            AppendLocked(pending);
            return Array.Empty<PublishLogEntry>();
        }
    }

    private void EnsureDirectory()
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private void AppendLocked(PublishLogEntry entry)
    {
        using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.WriteLine(JsonSerializer.Serialize(entry, JsonOptions));
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    /// <summary>全行を読む (壊れた行は無視せず例外。成否不明の判断材料を黙って失わない)。</summary>
    public IReadOnlyList<PublishLogEntry> ReadAll()
    {
        if (!File.Exists(_path))
        {
            return Array.Empty<PublishLogEntry>();
        }
        using (SafeFile.AcquireLock(LockPath, LockTimeout))
        {
            return ReadAllLocked();
        }
    }

    private IReadOnlyList<PublishLogEntry> ReadAllLocked()
    {
        var entries = new List<PublishLogEntry>();
        if (!File.Exists(_path))
        {
            return entries;
        }
        int lineNo = 0;
        foreach (string line in File.ReadLines(_path))
        {
            lineNo++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            try
            {
                entries.Add(JsonSerializer.Deserialize<PublishLogEntry>(line, JsonOptions)
                            ?? throw new JsonException("null"));
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"公開ログの {lineNo} 行目が壊れています: {Path.GetFullPath(_path)}", ex);
            }
        }
        return entries;
    }

    private static IReadOnlyList<PublishLogEntry> UnresolvedOf(IReadOnlyList<PublishLogEntry> entries, string kind)
        => entries.GroupBy(e => e.OperationId).Select(g => g.Last())
                  .Where(e => e.Kind == kind && e.Status is PublishStatus.Pending or PublishStatus.Unknown).ToArray();

    /// <summary>操作ごとの最新状態。</summary>
    public IReadOnlyList<PublishLogEntry> Latest()
        => ReadAll().GroupBy(e => e.OperationId).Select(g => g.Last()).ToArray();

    /// <summary>未解決 (Pending のまま / Unknown) の操作。これがある間は同じ種類の自動公開をしない。</summary>
    public IReadOnlyList<PublishLogEntry> Unresolved(string kind) => UnresolvedOf(ReadAll(), kind);

    /// <summary>運用者が確認した結果で未解決の操作を確定させる (succeeded / failed のみ)。</summary>
    public PublishLogEntry Resolve(string operationId, PublishStatus status, string? note = null)
    {
        if (status is not (PublishStatus.Succeeded or PublishStatus.Failed))
        {
            throw new ArgumentException("解決には succeeded か failed を指定してください。", nameof(status));
        }
        var current = Latest().FirstOrDefault(e => e.OperationId == operationId)
            ?? throw new ArgumentException($"操作 ID が見つかりません: {operationId}", nameof(operationId));
        var entry = current with { Status = status, At = _clock(), Detail = note ?? "運用者が手動で確定" };
        Append(entry);
        return entry;
    }

    internal PublishLogEntry NewEntry(string operationId, string kind, PublishStatus status, string content, string? detail)
        => new(operationId, kind, status, _clock(), Sha256(content), content, detail);

    public static string Sha256(string content)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
}

/// <summary>
/// 公開先が「公開されていない」ことを確定させて失敗した (送信前の失敗、相手の明示的な拒否 4xx など)。
/// これ以外の例外は成否不明として扱う。
/// </summary>
public sealed class PublishRejectedException : Exception
{
    public PublishRejectedException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>公開処理の結果。</summary>
public sealed record PublishOutcome(PublishStatus Status, string? OperationId, string Message)
{
    /// <summary>未解決の操作があったため公開しなかった。</summary>
    public bool BlockedByUnresolved { get; init; }
}

/// <summary>
/// 公開処理の状態管理。生成・審査済みの本文を受け取り、
/// 未解決操作の確認 → 操作 ID 発行と Pending 記録 → 公開 → 結果記録 を行う。
/// 成否不明 (Unknown) は自動再送しない。次回以降も、運用者が <see cref="PublishLog.Resolve"/> で
/// 確定させるまで同じ種類の公開を止める (重複投稿の防止)。
/// </summary>
public sealed class PublishCoordinator
{
    private readonly PublishLog _log;
    private readonly string _kind;

    public PublishCoordinator(PublishLog log, string kind)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _kind = string.IsNullOrWhiteSpace(kind) ? throw new ArgumentException("kind", nameof(kind)) : kind;
    }

    public async Task<PublishOutcome> PublishAsync(string content, bool dryRun,
                                                   Func<CancellationToken, Task> publish, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(publish);
        string operationId = $"{_kind}-{DateTimeOffset.Now:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}";

        if (dryRun)
        {
            await publish(ct);
            _log.Append(_log.NewEntry(operationId, _kind, PublishStatus.DryRun, content, null));
            return new PublishOutcome(PublishStatus.DryRun, operationId, "dry-run (公開していません)");
        }

        // ここで中止要求済みなら送っていない = 失敗確定 (予約もしない)
        if (ct.IsCancellationRequested)
        {
            return new PublishOutcome(PublishStatus.Failed, null, "送信前に中止しました");
        }

        // 未解決操作の確認と Pending の記録をプロセス間で原子的に行う (同時実行による二重公開の防止)
        var unresolved = _log.TryReserve(_log.NewEntry(operationId, _kind, PublishStatus.Pending, content, null));
        if (unresolved.Count > 0)
        {
            string ids = string.Join(", ", unresolved.Select(e => e.OperationId));
            return new PublishOutcome(PublishStatus.Unknown, null,
                $"成否不明の公開操作があるため公開を中止しました (自動再送しません): {ids}。" +
                $"公開先を確認し、{_log.FilePath} の操作を --resolve-publish <操作ID> succeeded|failed で確定してください。")
            { BlockedByUnresolved = true };
        }

        try
        {
            await publish(ct);
        }
        catch (PublishRejectedException ex)
        {
            _log.Append(_log.NewEntry(operationId, _kind, PublishStatus.Failed, content, ex.Message));
            return new PublishOutcome(PublishStatus.Failed, operationId, $"公開に失敗しました: {ex.Message}");
        }
        catch (Exception ex)
        {
            // タイムアウト・通信断・送信中のキャンセル等: 届いたかどうか分からない
            string detail = $"{ex.GetType().Name}: {ex.Message}";
            _log.Append(_log.NewEntry(operationId, _kind, PublishStatus.Unknown, content, detail));
            return new PublishOutcome(PublishStatus.Unknown, operationId,
                $"公開の成否が不明です (自動再送しません。公開先を確認してください): {detail}");
        }
        _log.Append(_log.NewEntry(operationId, _kind, PublishStatus.Succeeded, content, null));
        return new PublishOutcome(PublishStatus.Succeeded, operationId, "公開しました");
    }
}

/// <summary>
/// CLI 共通: <c>--resolve-publish &lt;操作ID&gt; succeeded|failed</c> (成否不明の操作を運用者が確定する) と
/// <c>--publish-status</c> (未解決操作の一覧) の処理。
/// </summary>
public static class PublishCli
{
    /// <summary>該当オプションがあれば処理して終了コードを返す。無ければ null。</summary>
    public static int? Handle(string[] args, PublishLog log, string kind, TextWriter output)
    {
        if (args.Contains("--publish-status"))
        {
            var unresolved = log.Unresolved(kind);
            if (unresolved.Count == 0)
            {
                output.WriteLine($"未解決の公開操作はありません ({log.FilePath})");
                return 0;
            }
            foreach (var e in unresolved)
            {
                output.WriteLine($"{e.OperationId}\t{e.Status}\t{e.At:yyyy-MM-dd HH:mm:ss}\t{e.Content}\t{e.Detail}");
            }
            return 0;
        }

        int index = Array.IndexOf(args, "--resolve-publish");
        if (index < 0)
        {
            return null;
        }
        if (index + 2 >= args.Length ||
            !Enum.TryParse(args[index + 2], ignoreCase: true, out PublishStatus status) ||
            status is not (PublishStatus.Succeeded or PublishStatus.Failed))
        {
            output.WriteLine("使い方: --resolve-publish <操作ID> succeeded|failed (公開先で実際の結果を確認してから指定してください)");
            return 1;
        }
        try
        {
            var entry = log.Resolve(args[index + 1], status);
            output.WriteLine($"{entry.OperationId} を {entry.Status} として確定しました");
            return 0;
        }
        catch (ArgumentException ex)
        {
            output.WriteLine(ex.Message);
            return 1;
        }
    }
}
