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
    [property: JsonPropertyName("detail")] string? Detail)
{
    // Absent on old entries. Never replay the entire legacy log into a restored database.
    public string? PublicationId { get; init; }
    public string? HistoryText { get; init; }
    public DateTimeOffset? HistoryDate { get; init; }
    public bool HistoryApplied { get; init; }
    [JsonIgnore] public bool NeedsHistory => Status == PublishStatus.Succeeded && HistoryText is not null && !HistoryApplied;
}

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
            var entries = ReadAllLocked();
            var unresolved = UnresolvedOf(entries, pending.Kind);
            if (unresolved.Count > 0)
            {
                return unresolved;
            }
            var duplicate = entries.Where(e => e.Kind == pending.Kind && e.Status == PublishStatus.Succeeded)
                .GroupBy(e => e.OperationId).Select(g => g.Last()).TakeLast(pending.Kind == "blog" ? 10 : 20)
                .FirstOrDefault(e => e.ContentSha256 == pending.ContentSha256 ||
                    (pending.HistoryText is not null && e.HistoryText == pending.HistoryText));
            if (duplicate is not null) return [duplicate];
            AppendLocked(pending);
            return Array.Empty<PublishLogEntry>();
        }
    }

    internal IDisposable? TryBegin(string kind)
    {
        EnsureDirectory();
        return SafeFile.TryAcquireLock(LockPath + "." + Sha256(kind) + ".lock");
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
                  .Where(e => e.Kind == kind && (e.Status is PublishStatus.Pending or PublishStatus.Unknown || e.NeedsHistory)).ToArray();

    /// <summary>操作ごとの最新状態。</summary>
    public IReadOnlyList<PublishLogEntry> Latest()
        => ReadAll().GroupBy(e => e.OperationId).Select(g => g.Last()).ToArray();

    /// <summary>未解決 (Pending のまま / Unknown) の操作。これがある間は同じ種類の自動公開をしない。</summary>
    public IReadOnlyList<PublishLogEntry> Unresolved(string kind) => UnresolvedOf(ReadAll(), kind);

    /// <summary>運用者が確認した結果で未解決の操作を確定させる (succeeded / failed のみ)。</summary>
    public PublishLogEntry Resolve(string operationId, PublishStatus status, string? note = null, string? expectedKind = null)
    {
        if (status is not (PublishStatus.Succeeded or PublishStatus.Failed))
        {
            throw new ArgumentException("解決には succeeded か failed を指定してください。", nameof(status));
        }
        using var guard = SafeFile.AcquireLock(LockPath, LockTimeout);
        var current = ReadAllLocked().LastOrDefault(e => e.OperationId == operationId)
            ?? throw new ArgumentException($"操作 ID が見つかりません: {operationId}", nameof(operationId));
        if ((expectedKind is not null && current.Kind != expectedKind) ||
            current.Status is not (PublishStatus.Pending or PublishStatus.Unknown))
            throw new ArgumentException("対象の公開先と未解決の操作 ID を確認してください。");
        using var lease = TryBegin(current.Kind) ?? throw new ArgumentException("送信中の操作を確定できません。");
        var entry = current with { Status = status, At = _clock(), Detail = note ?? "運用者が手動で確定" };
        AppendLocked(entry);
        return entry;
    }

    public void ApplyHistory(string kind, SharedMemory memory)
    {
        using var guard = SafeFile.AcquireLock(LockPath, LockTimeout);
        foreach (var entry in UnresolvedOf(ReadAllLocked(), kind).Where(e => e.NeedsHistory))
        {
            if (entry.HistoryDate is not { } date || kind is not ("tweet" or "blog"))
                throw new InvalidDataException("公開履歴の種類または日付が不正です。");
            memory.RecordPublication(entry.OperationId, kind, entry.HistoryText!, date);
            AppendLocked(entry with { HistoryApplied = true });
        }
    }

    internal DateTimeOffset Now => _clock();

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
    public int ExitCode => BlockedByUnresolved ? 3 : Status switch
    {
        PublishStatus.Succeeded or PublishStatus.DryRun => 0,
        PublishStatus.Unknown => 2,
        _ => 1,
    };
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

    public static PublishOutcome Preview() => new(PublishStatus.DryRun, null, "dry-run (公開していません)");

    public static PublishOutcome Blocked() => new(PublishStatus.Unknown, null,
        "未解決、送信中、または履歴未反映のため中止しました。--publish-status で確認してください。")
        { BlockedByUnresolved = true };

    public Task<PublishOutcome> PublishAsync(string content, bool dryRun,
                                                   Func<CancellationToken, Task> publish, CancellationToken ct = default,
                                                   SharedMemory? memory = null, string? historyText = null,
                                                   DateTimeOffset? historyDate = null)
    {
        ArgumentNullException.ThrowIfNull(publish);
        return PublishWithIdAsync(content, dryRun, async token =>
        {
            await publish(token);
            return null;
        }, ct, memory, historyText, historyDate);
    }

    public async Task<PublishOutcome> PublishWithIdAsync(string content, bool dryRun,
        Func<CancellationToken, Task<string?>> publish, CancellationToken ct = default,
        SharedMemory? memory = null, string? historyText = null, DateTimeOffset? historyDate = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(publish);
        string operationId = $"{_kind}-{DateTimeOffset.Now:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}";

        if (dryRun) return Preview();
        if (memory is not null && string.IsNullOrWhiteSpace(historyText))
            throw new ArgumentException("公開履歴が必要です。", nameof(historyText));

        // ここで中止要求済みなら送っていない = 失敗確定 (予約もしない)
        if (ct.IsCancellationRequested)
        {
            return new PublishOutcome(PublishStatus.Failed, null, "送信前に中止しました");
        }

        // 未解決操作の確認と Pending の記録をプロセス間で原子的に行う (同時実行による二重公開の防止)
        using var lease = _log.TryBegin(_kind);
        if (lease is null) return Blocked();
        var pending = _log.NewEntry(operationId, _kind, PublishStatus.Pending, content, null) with
        {
            HistoryText = memory is null ? null : historyText,
            HistoryDate = memory is null ? null : historyDate ?? DateTimeOffset.Now,
        };
        var unresolved = _log.TryReserve(pending);
        if (unresolved.Count > 0)
        {
            if (unresolved[0].Status == PublishStatus.Succeeded && !unresolved[0].NeedsHistory)
                return new(PublishStatus.Failed, null, "直近の公開内容と重複しています。");
            return Blocked() with { Message = $"{Blocked().Message} {unresolved[0].OperationId}" };
        }

        string? publicationId;
        try
        {
            publicationId = await publish(ct);
        }
        catch (PublishRejectedException)
        {
            _log.Append(pending with { At = _log.Now, Status = PublishStatus.Failed });
            return new(PublishStatus.Failed, operationId, "公開先に拒否されたか、送信前に失敗しました。");
        }
        catch (Exception ex)
        {
            _log.Append(pending with { At = _log.Now, Status = PublishStatus.Unknown, Detail = ex.GetType().Name });
            return new(PublishStatus.Unknown, operationId, "公開の成否が不明です。公開先を確認してください。");
        }
        _log.Append(pending with { At = _log.Now, Status = PublishStatus.Succeeded, PublicationId = publicationId });
        if (memory is not null)
        {
            try { _log.ApplyHistory(_kind, memory); }
            catch (Exception)
            {
                return new(PublishStatus.Succeeded, operationId, "公開済み。履歴反映は --sync-publish で再開してください。")
                    { BlockedByUnresolved = true };
            }
        }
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
    public static int? Handle(string[] args, PublishLog log, string kind, TextWriter output, SharedMemory? memory = null)
    {
        bool TrySync()
        {
            try { log.ApplyHistory(kind, memory!); return true; }
            catch (Exception ex)
            {
                output.WriteLine($"履歴への反映に失敗しました ({ex.GetType().Name})。原因を解消後 --sync-publish を再実行してください。");
                return false;
            }
        }
        if (args.Contains("--sync-publish") && memory is not null)
        {
            if (!TrySync()) return 3;
            output.WriteLine("公開済みの未反映履歴を照合しました。外部送信は行っていません。");
            return 0;
        }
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
                output.WriteLine($"{e.OperationId}\t{e.Status}\t{e.At:yyyy-MM-dd HH:mm:ss}\t{e.ContentSha256}\t{(e.NeedsHistory ? "--sync-publish" : "--resolve-publish")}");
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
            var entry = log.Resolve(args[index + 1], status, expectedKind: kind);
            if (entry.NeedsHistory && memory is not null && !TrySync()) return 3;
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
