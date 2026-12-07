namespace Medoz.AiTuber.Core.Evaluation;

/// <summary>遅延の統計 (秒)。件数 0 なら各値は null。</summary>
public sealed record LatencyStats(int Count, double? P50, double? P95, double? Max)
{
    public static LatencyStats From(IReadOnlyCollection<double> values)
    {
        if (values.Count == 0)
        {
            return new LatencyStats(0, null, null, null);
        }
        double[] sorted = values.OrderBy(v => v).ToArray();
        return new LatencyStats(sorted.Length, Percentile(sorted, 0.5), Percentile(sorted, 0.95), sorted[^1]);
    }

    // 最近傍順位法 (少数サンプルでも実在する値を返す)
    private static double Percentile(double[] sorted, double p)
    {
        int rank = (int)Math.Ceiling(p * sorted.Length);
        return Math.Round(sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)], 2);
    }
}

/// <summary>似通った発話の組 (繰り返しの候補)。時刻は後の発話。</summary>
public sealed record RepetitionCase(DateTimeOffset At, double Similarity, string Earlier, string Later);

/// <summary>長い沈黙。Start は直前の発話 (または開始) の時刻。</summary>
public sealed record SilenceGap(DateTimeOffset Start, double Seconds);

/// <summary>運用上の出来事 (審査拒否・失敗・期限切れ・警告) の事例。</summary>
public sealed record IncidentCase(DateTimeOffset At, string Category, string Detail);

/// <summary>
/// セッション記録から算出する観測値 (TODO.md 第5段階)。ログから機械的に求めた値であり、
/// 面白さ・キャラクターらしさ・安全性を判定するものではない (それは運用者のレビューで行う)。
/// </summary>
public sealed record SessionMetrics
{
    /// <summary>When nonzero, metrics cover only the retained event window; first speech is unknown.</summary>
    public long DroppedEvents { get; init; }
    public double DurationSec { get; init; }
    /// <summary>"firstAudio" (統合セッション: 話題選択 → 最初の文の再生開始) / "turnEnd" (従来配信: コメント選択 → 発話の終了。再生時間を含む)。</summary>
    public string LatencyBasis { get; init; } = "turnEnd";
    /// <summary>セッション開始 (Running) から最初の発話までの秒数。発話がなければ null。</summary>
    public double? FirstSpeechSec { get; init; }
    public LatencyStats ResponseLatency { get; init; } = new(0, null, null, null);
    public int Turns { get; init; }
    public IReadOnlyDictionary<string, int> TurnsByKind { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, int> TurnsByStatus { get; init; } = new Dictionary<string, int>();
    public int Utterances { get; init; }
    public long CommentsPicked { get; init; }
    public IReadOnlyDictionary<string, long> CommentsDiscarded { get; init; } = new Dictionary<string, long>();
    public double? LongestSilenceSec { get; init; }
    /// <summary>しきい値 (<see cref="SessionMetricsOptions.SilenceThresholdSec"/>) を超えた沈黙。</summary>
    public IReadOnlyList<SilenceGap> Silences { get; init; } = [];
    public IReadOnlyList<RepetitionCase> Repetitions { get; init; } = [];
    public int ModerationRejects { get; init; }
    public IReadOnlyDictionary<string, int> ModerationReasons { get; init; } = new Dictionary<string, int>();
    public int Timeouts { get; init; }
    public int Failures { get; init; }
    public int Warnings { get; init; }
    public int Errors { get; init; }
    public int AvatarErrors { get; init; }
    public bool Faulted { get; init; }
    public bool StreamNoteSaved { get; init; }
    /// <summary>事例 (時刻付き)。最大 <see cref="SessionMetricsOptions.MaxCases"/> 件。</summary>
    public IReadOnlyList<IncidentCase> Incidents { get; init; } = [];
    /// <summary>記録の読み込みで壊れていた行数。</summary>
    public int SkippedLines { get; init; }
    /// <summary>ログから測れない・この記録では未測定の項目。レビューで「未確認」として扱う。</summary>
    public IReadOnlyList<string> Unmeasured { get; init; } = [];
}

public sealed record SessionMetricsOptions
{
    /// <summary>これより長い発話の間隔を「沈黙」として数える (秒)。</summary>
    public double SilenceThresholdSec { get; init; } = 30;
    /// <summary>この類似度 (文字 2-gram の Jaccard) 以上の発話の組を繰り返しとみなす。</summary>
    public double RepetitionThreshold { get; init; } = 0.6;
    /// <summary>繰り返しを比べる直前の発話数。</summary>
    public int RepetitionWindow { get; init; } = 10;
    public int MaxCases { get; init; } = 20;
}

/// <summary>記録 → 観測値 の純粋関数。</summary>
public static class SessionMetricsCalculator
{
    public static SessionMetrics Compute(SessionRecordHeader header, IReadOnlyList<RecordedEvent> events,
                                         SessionMetricsOptions? options = null, int skippedLines = 0,
                                         DateTimeOffset? now = null)
    {
        options ??= new SessionMetricsOptions();
        var ordered = events.OrderBy(e => e.At).ToList();
        bool unified = header.Mode is "unified" or "commentary" || ordered.Any(e => e.Type is "turn" or "topic");

        DateTimeOffset start = ordered.FirstOrDefault(e => e.Type == "state" && e.State == "Running")?.At
                               ?? ordered.FirstOrDefault()?.At ?? header.StartedAt;
        DateTimeOffset end = ordered.LastOrDefault(e => e.Type == "state" && e.State is "Stopped" or "Faulted")?.At
                             ?? (ordered.Count > 0 ? ordered[^1].At : header.StartedAt);
        if (now is { } n && !ordered.Any(e => e.Type == "state" && e.State is "Stopped" or "Faulted") && n > end)
        {
            end = n; // 実行中の集計 (Studio の運用表示) は現在時刻までを対象にする
        }

        var incidents = new List<IncidentCase>();
        void Incident(DateTimeOffset at, string category, string? detail)
        {
            if (options.MaxCases > 0)
            {
                incidents.Add(new IncidentCase(at, category, detail ?? ""));
                incidents.Sort((left, right) => left.At.CompareTo(right.At));
                if (incidents.Count > options.MaxCases) incidents.RemoveAt(0);
            }
        }

        // ---- 発話の時刻 (沈黙の計算用) と本文 (繰り返しの計算用) ----
        var speechPoints = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        var spokenTexts = new List<(DateTimeOffset At, string Text)>();
        if (unified)
        {
            var open = new Dictionary<string, DateTimeOffset>();
            foreach (var e in ordered)
            {
                if (e.Type == "subtitle")
                {
                    open[$"{e.TurnId}#{e.Segment}"] = e.At;
                }
                else if (e.Type == "subtitle-end" && open.Remove($"{e.TurnId}#{e.Segment}", out var s))
                {
                    speechPoints.Add((s, e.At));
                }
            }
            speechPoints.AddRange(open.Values.Select(s => (s, s)));
            spokenTexts.AddRange(ordered.Where(e => e.Type == "turn" && !string.IsNullOrWhiteSpace(e.Text))
                                        .Select(e => (e.At, e.Text!)));
        }
        else
        {
            foreach (var e in ordered.Where(e => e.Type == "reply"))
            {
                speechPoints.Add((e.At, e.At));
                if (!string.IsNullOrWhiteSpace(e.Text))
                {
                    spokenTexts.Add((e.At, e.Text!));
                }
            }
        }
        speechPoints.Sort((a, b) => a.Start.CompareTo(b.Start));

        double? firstSpeech = speechPoints.Count > 0 ? Seconds(start, speechPoints[0].Start) : null;

        // ---- 沈黙: 開始 → 最初の発話、発話の終わり → 次の発話の始まり、最後の発話 → 終了 ----
        var gaps = new List<SilenceGap>();
        DateTimeOffset cursor = start;
        foreach (var (s, e) in speechPoints)
        {
            if (s > cursor)
            {
                gaps.Add(new SilenceGap(cursor, Seconds(cursor, s)));
            }
            if (e > cursor)
            {
                cursor = e;
            }
        }
        if (end > cursor)
        {
            gaps.Add(new SilenceGap(cursor, Seconds(cursor, end)));
        }
        double? longest = gaps.Count > 0 ? gaps.Max(g => g.Seconds) : null;
        var silences = gaps.Where(g => g.Seconds > options.SilenceThresholdSec).Take(options.MaxCases).ToList();

        // ---- ターン・遅延 ----
        var byKind = new Dictionary<string, int>(StringComparer.Ordinal);
        var byStatus = new Dictionary<string, int>(StringComparer.Ordinal);
        var latencies = new List<double>();
        int moderation = 0, timeouts = 0, failures = 0;
        var moderationReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        int turns = 0;

        if (unified)
        {
            var topicAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var firstAudio = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var e in ordered)
            {
                if (e.Type == "topic" && e.TurnId is { } t)
                {
                    topicAt.TryAdd(t, e.At);
                }
                else if (e.Type == "subtitle" && e.TurnId is { } u && TurnOf(u) is { } turnId)
                {
                    firstAudio.TryAdd(turnId, e.At);
                }
            }
            foreach (var e in ordered.Where(e => e.Type == "turn"))
            {
                turns++;
                Increment(byKind, e.Kind ?? "unknown");
                Increment(byStatus, e.Status ?? "unknown");
                switch (e.Status)
                {
                    case "rejected":
                        moderation++;
                        Increment(moderationReasons, ReasonKey(e.Detail));
                        Incident(e.At, "moderation", e.Detail);
                        break;
                    case "timeout":
                        timeouts++;
                        Incident(e.At, "timeout", e.Detail);
                        break;
                    case "failed":
                        failures++;
                        Incident(e.At, "failure", e.Detail);
                        break;
                    case "partial" when e.Category == "timeout":
                        timeouts++;
                        Incident(e.At, "timeout", e.Detail);
                        break;
                    case "partial" when e.Category == "failure":
                        failures++;
                        Incident(e.At, "failure", e.Detail);
                        break;
                }
                if (e.TurnId is { } id && topicAt.TryGetValue(id, out var picked) && firstAudio.TryGetValue(id, out var audio))
                {
                    latencies.Add(Seconds(picked, audio));
                }
            }
        }
        else
        {
            DateTimeOffset? pending = null;
            string? pendingKind = null;
            foreach (var e in ordered)
            {
                switch (e.Type)
                {
                    case "comments":
                    case "freetalk":
                        pending = e.At;
                        pendingKind = e.Type == "comments" ? "Comments" : "FreeTalk";
                        break;
                    case "reply":
                        turns++;
                        Increment(byKind, pendingKind ?? "unknown");
                        Increment(byStatus, "spoken");
                        if (pending is { } p)
                        {
                            latencies.Add(Seconds(p, e.At));
                        }
                        pending = null;
                        pendingKind = null;
                        break;
                    case "skip" when e.Category != "summary":
                        turns++;
                        Increment(byKind, pendingKind ?? "unknown");
                        string status = e.Category switch
                        {
                            "moderation" => "rejected",
                            "timeout" => "timeout",
                            "failure" => "failed",
                            _ => "other",
                        };
                        Increment(byStatus, status);
                        if (status == "rejected")
                        {
                            moderation++;
                            Increment(moderationReasons, ReasonKey(e.Detail));
                        }
                        else if (status == "timeout")
                        {
                            timeouts++;
                        }
                        else if (status == "failed")
                        {
                            failures++;
                        }
                        Incident(e.At, e.Category ?? "other", e.Detail);
                        pending = null;
                        pendingKind = null;
                        break;
                }
            }
        }

        // ---- 破棄・警告・故障 ----
        var discarded = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var e in ordered.Where(e => e.Type == "discarded"))
        {
            discarded.TryGetValue(e.Category ?? "other", out long c);
            discarded[e.Category ?? "other"] = c + (e.Count ?? 0);
        }
        int warnings = 0, errors = 0;
        foreach (var e in ordered.Where(e => e.Type == "notice"))
        {
            if (e.Level == "warn") { warnings++; Incident(e.At, "warn", e.Detail); }
            else if (e.Level == "error") { errors++; Incident(e.At, "error", e.Detail); }
        }
        if (!unified)
        {
            foreach (var e in ordered.Where(e => e.Type == "skip" && e.Category == "summary"))
            {
                Incident(e.At, "summary", e.Detail);
            }
        }
        int avatarErrors = ordered.Count(e => e.Type == "avatar" && e.State == "Error");
        bool faulted = ordered.Any(e => e.Type == "state" && e.State == "Faulted");
        if (faulted)
        {
            Incident(ordered.Last(e => e.Type == "state" && e.State == "Faulted").At, "faulted", "セッションが故障で停止しました");
        }

        // ---- 繰り返し ----
        var repetitions = new List<RepetitionCase>();
        for (int i = 1; i < spokenTexts.Count && repetitions.Count < options.MaxCases; i++)
        {
            for (int j = Math.Max(0, i - options.RepetitionWindow); j < i; j++)
            {
                double sim = TextSimilarity.Jaccard(spokenTexts[j].Text, spokenTexts[i].Text);
                if (sim >= options.RepetitionThreshold)
                {
                    repetitions.Add(new RepetitionCase(spokenTexts[i].At, Math.Round(sim, 2),
                        Excerpt(spokenTexts[j].Text), Excerpt(spokenTexts[i].Text)));
                    break;
                }
            }
        }

        var unmeasured = new List<string>
        {
            "キャラクターらしさ (soul.md の性格・口調との一致) — 運用者のレビューが必要",
            "視聴者の反応・面白さ — 記録しておらず数値では判定しない",
            "実際の音声出力・口パク・OBS 上の表示 — この記録には含まれない (StageCheck / 目視で確認)",
            "コメント本文の妥当な拾い方 — 本文を記録しないため件数と事例時刻のみ",
        };
        if (!unified)
        {
            unmeasured.Add("再生開始時刻 — 従来配信モードは発話終了時刻のみ記録 (遅延は再生時間を含む)");
            unmeasured.Add("字幕・表情と音声の同期 — 統合セッションのみ記録");
        }
        else
        {
            unmeasured.Add("字幕と音声の実際のずれ — 再生開始通知の時刻のみ (OBS・視聴側の遅延は含まない)");
        }
        if (!header.RecordsSpokenText)
        {
            unmeasured.Add("繰り返し — 発話本文を記録していない");
        }

        return new SessionMetrics
        {
            DurationSec = Seconds(start, end),
            LatencyBasis = unified ? "firstAudio" : "turnEnd",
            FirstSpeechSec = firstSpeech,
            ResponseLatency = LatencyStats.From(latencies),
            Turns = turns,
            TurnsByKind = byKind,
            TurnsByStatus = byStatus,
            Utterances = unified ? ordered.Count(e => e.Type == "subtitle") : ordered.Count(e => e.Type == "reply"),
            CommentsPicked = ordered.Where(e => e.Type == "comments").Sum(e => e.Count ?? 0),
            CommentsDiscarded = discarded,
            LongestSilenceSec = longest is null ? null : Math.Round(longest.Value, 2),
            Silences = silences,
            Repetitions = repetitions,
            ModerationRejects = moderation,
            ModerationReasons = moderationReasons,
            Timeouts = timeouts,
            Failures = failures,
            Warnings = warnings,
            Errors = errors,
            AvatarErrors = avatarErrors,
            Faulted = faulted,
            StreamNoteSaved = ordered.Any(e => e.Type == "note"),
            Incidents = incidents,
            SkippedLines = skippedLines,
            Unmeasured = unmeasured,
        };
    }

    public static SessionMetrics Compute(SessionRecord record, SessionMetricsOptions? options = null)
        => Compute(record.Header, record.Events, options, record.SkippedLines);

    // 発話 ID は "<turnId>-u"
    private static string? TurnOf(string utteranceId)
        => utteranceId.EndsWith("-u", StringComparison.Ordinal) ? utteranceId[..^2] : utteranceId;

    // 審査理由の分類キー ("禁止ワード: xxx" → "禁止ワード")。語そのものは集計キーにしない
    internal static string ReasonKey(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return "unknown";
        }
        int cut = detail.IndexOfAny([':', '：', '(', '（']);
        string key = (cut > 0 ? detail[..cut] : detail).Trim();
        return key.Length > 40 ? key[..40] : key;
    }

    private static double Seconds(DateTimeOffset from, DateTimeOffset to) => Math.Round(Math.Max(0, (to - from).TotalSeconds), 2);

    private static void Increment(Dictionary<string, int> map, string key)
    {
        map.TryGetValue(key, out int c);
        map[key] = c + 1;
    }

    private static string Excerpt(string text) => text.Length > 60 ? text[..60] + "…" : text;
}

/// <summary>発話どうしの類似度 (繰り返し検出用。意味ではなく表層の文字の重なり)。</summary>
public static class TextSimilarity
{
    /// <summary>空白・記号・感情タグを除いた文字 2-gram の Jaccard 係数 (0〜1)。</summary>
    public static double Jaccard(string a, string b)
    {
        var x = Bigrams(a);
        var y = Bigrams(b);
        if (x.Count == 0 || y.Count == 0)
        {
            return 0;
        }
        int inter = x.Count(y.Contains);
        return (double)inter / (x.Count + y.Count - inter);
    }

    private static HashSet<string> Bigrams(string text)
    {
        string stripped = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\[[a-zA-Z]+\]", "");
        var chars = stripped.Where(c => char.IsLetterOrDigit(c)).Select(char.ToLowerInvariant).ToArray();
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < chars.Length; i++)
        {
            set.Add(new string(chars, i, 2));
        }
        return set;
    }
}
