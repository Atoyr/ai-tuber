using Medoz.AiTuber.Core;
using Medoz.AiTuber.Core.Evaluation;

namespace Medoz.GameCommentary;

/// <summary>CLI observation in the same JSONL/metrics format as Studio, without a dependency on Live.</summary>
public sealed class CommentaryObservation : ICommentaryObserver, IDisposable
{
    public const int MaxEvents = 5000;
    private readonly object _gate = new();
    private readonly Queue<RecordedEvent> _events = new();
    private readonly SessionRecordWriter? _writer;
    private readonly LogRedactor _redactor;
    private long _dropped;
    private bool _closed;
    private readonly string? _openError;
    public SessionRecordHeader Header { get; }
    public string? RecordError => _openError ?? _writer?.Error;

    public CommentaryObservation(SessionRecordHeader header, string? recordPath = null, LogRedactor? redactor = null)
    {
        Header = header;
        _redactor = redactor ?? LogRedactor.Default;
        if (recordPath is not null)
        {
            try { _writer = new(recordPath, header); }
            catch (Exception ex) { _openError = $"記録ファイルを作れませんでした ({ex.GetType().Name})"; }
        }
    }

    public static SessionRecordHeader CreateHeader(ActivityRuntime runtime, bool noVoice) => new()
    {
        Mode = "commentary", Host = "cli", PersonaName = runtime.Package.Manifest.Name,
        PersonaSlug = runtime.Package.Manifest.Slug, SoulFileName = runtime.Package.SoulFileName,
        PersonaFingerprint = SessionRecordFile.Fingerprint(runtime.Package.SoulPrompt,
            "game_system.md\n" + runtime.Package.LoadModePrompt("game_system.md")),
        Provider = runtime.Config.LlmProvider, Model = runtime.Config.LlmModel,
        SpeechMode = noVoice ? "unobserved" : "commentary", Source = "screen",
        EngineVersion = typeof(CommentaryObservation).Assembly.GetName().Version?.ToString() ?? "unknown",
        Settings = new Dictionary<string, string>
        {
            ["captureMethod"] = runtime.Config.CaptureMethod,
            ["captureIntervalSec"] = runtime.Config.CaptureIntervalSec.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["maxTokens"] = runtime.Config.CommentaryMaxTokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
        },
    };

    private void Add(RecordedEvent e)
    {
        lock (_gate)
        {
            if (_closed) return;
            _events.Enqueue(e);
            if (_events.Count > MaxEvents) { _events.Dequeue(); _dropped++; }
            _writer?.Append(e);
        }
    }

    public void State(string state, DateTimeOffset at) => Add(new() { Type = "state", State = state, At = at });
    public void TurnStarted(string turnId, DateTimeOffset at)
        => Add(new() { Type = "topic", At = at, TurnId = turnId, Kind = "Screen", Count = 0 });
    public void PlaybackStarted(string turnId, DateTimeOffset at, string text)
    {
        Add(new() { Type = "subtitle", At = at, TurnId = turnId + "-u", Segment = 0, Emotion = "neutral" });
        Add(new() { Type = "screen", At = at, Text = _redactor.Redact(text) });
    }
    public void PlaybackEnded(string turnId, DateTimeOffset at, string outcome)
        => Add(new() { Type = "subtitle-end", At = at, TurnId = turnId + "-u", Segment = 0, Outcome = outcome });
    public void TurnCompleted(string turnId, DateTimeOffset at, string status, string? spokenText, string? detail, string? failureKind)
        => Add(new() { Type = "turn", At = at, TurnId = turnId, Kind = "Screen", Status = status,
            Text = _redactor.Redact(spokenText), Detail = _redactor.Redact(detail), Category = failureKind });

    public SessionMetrics Metrics(DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            var m = SessionMetricsCalculator.Compute(Header, _events.ToArray(), now: now ?? DateTimeOffset.Now);
            return _dropped == 0 ? m : m with { DroppedEvents = _dropped, FirstSpeechSec = null,
                Unmeasured = m.Unmeasured.Concat(["観測値は直近5000件のみ。セッション全体は未確認"]).ToArray() };
        }
    }

    public void Dispose()
    {
        lock (_gate) { _closed = true; _writer?.Dispose(); }
    }
}
