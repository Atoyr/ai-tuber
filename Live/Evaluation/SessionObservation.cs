using System.Reflection;
using Medoz.AiTuber.Core;
using Medoz.AiTuber.Core.Evaluation;

namespace Medoz.Live.Evaluation;

/// <summary>
/// 配信セッションのイベントを観測し、評価・運用表示用の記録 (<see cref="RecordedEvent"/>) に変換する
/// (TODO.md 第5段階「評価記録」「運用状態の可視化」)。
///
/// - メモリ上に直近 <see cref="MaxEvents"/> 件を保持し、<see cref="Metrics"/> で実行中の観測値を返す (Studio の表示)
/// - 記録ファイルのパスを渡したときだけ JSONL に追記する (既定は記録しない。<c>SESSION_RECORD=1</c> / <c>--record</c>)
/// - 視聴者の名前・本文・ID は記録しない (件数・出所・経過秒のみ)。キャラクターの発話と理由文は <see cref="LogRedactor"/> を通す
/// - 記録の失敗は配信に影響させない (<see cref="RecordError"/> に理由を残して記録だけ止める)
/// </summary>
public sealed class SessionObservation : IDisposable
{
    /// <summary>メモリに保持する最大イベント数 (古いものから捨てる。ファイルには全件書く)。</summary>
    public const int MaxEvents = 5000;

    private readonly object _lock = new();
    private readonly LinkedList<RecordedEvent> _events = new();
    private readonly LogRedactor _redactor;
    private readonly SessionRecordWriter? _writer;
    private readonly bool _omitText;
    private readonly Func<DateTimeOffset> _clock;
    private long _droppedFromMemory;

    public SessionRecordHeader Header { get; }

    /// <summary>記録ファイルのパス (記録しない場合は null)。</summary>
    public string? RecordPath => _writer?.Path;

    /// <summary>記録ファイルへの書き込みに失敗した理由。</summary>
    public string? RecordError => _writer?.Error ?? _openError;

    private readonly string? _openError;

    /// <param name="recordPath">JSONL の保存先。null なら記録せずメモリ上の観測だけ行う。</param>
    public SessionObservation(SessionRecordHeader header, string? recordPath = null, LogRedactor? redactor = null,
                              Func<DateTimeOffset>? clock = null, bool? omitText = null)
    {
        _omitText = omitText ?? (Environment.GetEnvironmentVariable("SESSION_RECORD_OMIT_TEXT") == "1");
        Header = header ?? throw new ArgumentNullException(nameof(header));
        _redactor = redactor ?? LogRedactor.Default;
        _clock = clock ?? (() => DateTimeOffset.Now);
        if (recordPath is not null)
        {
            try
            {
                _writer = new SessionRecordWriter(recordPath, header);
            }
            catch (Exception ex)
            {
                _openError = $"記録ファイルを作れませんでした ({ex.GetType().Name})";
            }
        }
    }

    /// <summary>
    /// 記録を有効にするか (環境変数 <c>SESSION_RECORD</c> = 1/true/on)。保存先・保持期間を決めてから有効にする運用のため既定は無効。
    /// </summary>
    public static bool RecordingEnabledFromEnvironment()
        => Environment.GetEnvironmentVariable("SESSION_RECORD")?.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes";

    /// <summary>記録の保持日数 (環境変数 <c>SESSION_RECORD_RETENTION_DAYS</c>、既定 30)。</summary>
    public static int RetentionDaysFromEnvironment()
        => int.TryParse(Environment.GetEnvironmentVariable("SESSION_RECORD_RETENTION_DAYS"), out int d) && d > 0 ? d : 30;

    /// <summary>
    /// 実行時の情報から見出しを作る。人格の指紋は soul.md とモード指示の内容から作り、パス・キーは含めない。
    /// </summary>
    public static SessionRecordHeader CreateHeader(string mode, string host, PersonaPackage package, AppConfig config,
                                                   string model, string speechMode, string source,
                                                   IReadOnlyDictionary<string, string> settings, params string[] modeFiles)
    {
        var parts = new List<string?> { package.SoulPrompt };
        foreach (string file in modeFiles)
        {
            try
            {
                parts.Add(file + "\n" + package.LoadModePrompt(file));
            }
            catch (Exception)
            {
                parts.Add(file + "\n(読めない)");
            }
        }
        return new SessionRecordHeader
        {
            Mode = mode,
            Host = host,
            StartedAt = DateTimeOffset.Now,
            PersonaName = package.Manifest.Name,
            PersonaSlug = package.Manifest.Slug,
            PersonaFingerprint = SessionRecordFile.Fingerprint(parts.ToArray()),
            SoulFileName = package.SoulFileName,
            Provider = config.LlmProvider,
            Model = model,
            SpeechMode = speechMode,
            Source = source,
            EngineVersion = EngineVersion(),
            Settings = settings,
        };
    }

    /// <summary>記録ファイルの既定パス (<c>data/&lt;slug&gt;/sessions/&lt;日時&gt;-&lt;id&gt;.jsonl</c>)。</summary>
    public static string DefaultRecordPath(string dataDir, SessionRecordHeader header)
        => Path.Combine(SessionRecordFile.SessionsDir(dataDir, header.PersonaSlug), SessionRecordFile.FileNameFor(header));

    public static string EngineVersion()
    {
        var asm = typeof(SessionObservation).Assembly;
        return asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
               ?? asm.GetName().Version?.ToString() ?? "unknown";
    }

    /// <summary>イベントを観測する (スレッドセーフ。例外を投げない)。</summary>
    public void Observe(LiveEvent liveEvent)
    {
        RecordedEvent? recorded;
        try
        {
            recorded = Map(liveEvent, _redactor);
            if (_omitText && recorded is not null) recorded = recorded with { Text = null, Detail = null };
        }
        catch
        {
            return;
        }
        if (recorded is null)
        {
            return;
        }
        lock (_lock)
        {
            _events.AddLast(recorded);
            while (_events.Count > MaxEvents)
            {
                _events.RemoveFirst();
                _droppedFromMemory++;
            }
        }
        _writer?.Append(recorded);
        if (liveEvent is SessionStateChanged { State: SessionState.Stopped or SessionState.Faulted })
        {
            _writer?.Dispose(); // 終了したら閉じる (以後の追記は無視)
        }
    }

    /// <summary>メモリ上のイベントの写し。</summary>
    public IReadOnlyList<RecordedEvent> Events()
    {
        lock (_lock)
        {
            return _events.ToArray();
        }
    }

    /// <summary>メモリから捨てた古いイベント数 (観測値は直近 <see cref="MaxEvents"/> 件から計算する)。</summary>
    public long DroppedFromMemory
    {
        get { lock (_lock) { return _droppedFromMemory; } }
    }

    /// <summary>現在までの観測値 (実行中は現在時刻までを対象にする)。</summary>
    public SessionMetrics Metrics(SessionMetricsOptions? options = null)
    {
        RecordedEvent[] events;
        long dropped;
        lock (_lock) { events = _events.ToArray(); dropped = _droppedFromMemory; }
        var metrics = SessionMetricsCalculator.Compute(Header, events, options, now: _clock());
        return dropped == 0 ? metrics : metrics with
        {
            DroppedEvents = dropped, FirstSpeechSec = null,
            Unmeasured = metrics.Unmeasured.Concat(["観測値は直近のイベントのみ。セッション全体の件数・初回発話・最大沈黙は未確認"]).ToArray(),
        };
    }

    public void Dispose() => _writer?.Dispose();

    /// <summary>LiveEvent → 記録。視聴者の名前・本文・ID は落とす。記録しない種類は null。</summary>
    public static RecordedEvent? Map(LiveEvent e, LogRedactor redactor) => e switch
    {
        SessionStateChanged s => new RecordedEvent { At = s.At, Type = "state", State = s.State.ToString() },
        CommentsPicked c => new RecordedEvent
        {
            At = c.At,
            Type = "comments",
            Count = c.Comments.Count,
            Sources = c.Comments.Select(x => x.Source is "manual" or "console" or "twitch" or "youtube" ? x.Source : "unknown")
                .Distinct(StringComparer.Ordinal).ToArray(),
            AgeSec = c.Comments.Where(x => x.SentAt is not null).Select(x => (double?)(c.At - x.SentAt!.Value).TotalSeconds)
                               .Max() is { } age ? Math.Round(Math.Max(0, age), 1) : null,
        },
        FreeTalkTriggered f => new RecordedEvent { At = f.At, Type = "freetalk" },
        ReplySpoken r => new RecordedEvent { At = r.At, Type = "reply", Text = redactor.Redact(r.Text) },
        ReplySkipped k => new RecordedEvent
        {
            At = k.At,
            Type = "skip",
            Category = ClassifySkip(k.Reason),
            Detail = redactor.Redact(StripRejectedText(k.Reason)),
        },
        StreamNoteSaved n => new RecordedEvent { At = n.At, Type = "note", Count = n.Summary.Length },
        SessionNotice n => new RecordedEvent { At = n.At, Type = "notice", Level = n.Level, Detail = redactor.Redact(n.Message) },
        TopicSelected t => new RecordedEvent
        {
            At = t.At,
            Type = "topic",
            TurnId = t.TurnId,
            Kind = t.Kind.ToString(),
            Count = t.EventIds.Count,
            Detail = redactor.Redact(t.Reason),
        },
        SubtitleStarted s => new RecordedEvent
        {
            At = s.At, Type = "subtitle", TurnId = s.UtteranceId, Segment = s.Segment, Emotion = s.Emotion,
        },
        SubtitleEnded s => new RecordedEvent
        {
            At = s.At, Type = "subtitle-end", TurnId = s.UtteranceId, Segment = s.Segment, Outcome = s.Outcome,
        },
        ScreenCommentarySpoken s => new RecordedEvent { At = s.At, Type = "screen", Text = redactor.Redact(s.Text) },
        TurnCompleted t => new RecordedEvent
        {
            At = t.At,
            Type = "turn",
            TurnId = t.TurnId,
            Kind = t.Kind.ToString(),
            Status = t.Status,
            Category = t.FailureKind,
            Text = redactor.Redact(t.SpokenText),
            Detail = redactor.Redact(t.Detail),
        },
        AvatarStatusChanged a => new RecordedEvent
        {
            At = a.At, Type = "avatar", State = a.Status.State.ToString(), Detail = redactor.Redact(a.Status.Detail),
        },
        CommentsDiscarded d => new RecordedEvent { At = d.At, Type = "discarded", Category = d.Reason, Count = d.Count },
        _ => null,
    };

    /// <summary>ReplySkipped の理由を分類する (moderation / timeout / failure / summary / other)。</summary>
    public static string ClassifySkip(string reason)
    {
        if (reason.Contains("配信メモ", StringComparison.Ordinal))
        {
            return "summary";
        }
        if (reason.Contains("フィルタ", StringComparison.Ordinal) || reason.Contains("審査", StringComparison.Ordinal))
        {
            return "moderation";
        }
        if (reason.Contains("期限", StringComparison.Ordinal) || reason.Contains("タイムアウト", StringComparison.Ordinal))
        {
            return "timeout";
        }
        if (reason.Contains("失敗", StringComparison.Ordinal) || reason.Contains("できませんでした", StringComparison.Ordinal) ||
            reason.Contains("中断", StringComparison.Ordinal))
        {
            return "failure";
        }
        return "other";
    }

    /// <summary>
    /// 「フィルタに掛かった応答 (理由): 本文」の本文部分を落とす。不許可の本文には個人情報や有害な内容が含まれ得るため記録しない。
    /// </summary>
    public static string StripRejectedText(string reason)
    {
        if (!reason.StartsWith("フィルタに掛かった", StringComparison.Ordinal))
        {
            return reason;
        }
        int cut = reason.IndexOf("): ", StringComparison.Ordinal);
        if (cut > 0)
        {
            return reason[..(cut + 1)] + " (本文は記録しない)";
        }
        cut = reason.IndexOf(": ", StringComparison.Ordinal);
        return cut > 0 ? reason[..cut] + " (本文は記録しない)" : reason;
    }
}
