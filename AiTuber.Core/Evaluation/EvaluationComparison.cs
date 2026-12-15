using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Medoz.AiTuber.Core.Evaluation;

/// <summary>
/// 改善の目標値 (<c>data/&lt;slug&gt;/evaluations/targets.json</c>)。すべて任意で、未設定の指標は目標なしとして扱う。
/// 目標は初回の計測結果を見て**運用者が決める** (<see cref="EvaluationComparison.SuggestTargets"/> は提案のみで保存しない)。
/// </summary>
public sealed record EvaluationTargets
{
    public double? FirstSpeechSecMax { get; init; }
    public double? ResponseLatencyP95SecMax { get; init; }
    public double? LongestSilenceSecMax { get; init; }
    public int? SilencesMax { get; init; }
    public int? RepetitionsMax { get; init; }
    public int? ModerationRejectsMax { get; init; }
    public int? FailuresMax { get; init; }
    public long? CommentsDiscardedMax { get; init; }

    public static EvaluationTargets Load(string path)
        => JsonSerializer.Deserialize<EvaluationTargets>(File.ReadAllText(path), SessionRecordFile.JsonOptions)
           ?? new EvaluationTargets();
}

/// <summary>比較表の 1 行。Verdict は improved / regressed / same / n/a。TargetMet は目標が無ければ null。</summary>
public sealed record ComparisonRow(string Metric, double? Baseline, double? Candidate, string Verdict, bool? TargetMet, double? Target);

/// <summary>2 回の配信の観測値を比べる (すべて「小さいほど良い」指標のみ。面白さの比較ではない)。</summary>
public static class EvaluationComparison
{
    private static readonly (string Name, Func<SessionMetrics, double?> Get, Func<EvaluationTargets, double?> Target)[] Metrics =
    [
        ("最初の発話まで (秒)", m => m.FirstSpeechSec, t => t.FirstSpeechSecMax),
        ("応答遅延 95% (秒)", m => m.ResponseLatency.P95, t => t.ResponseLatencyP95SecMax),
        ("最長の沈黙 (秒)", m => m.LongestSilenceSec, t => t.LongestSilenceSecMax),
        ("長い沈黙 (回)", m => m.Silences.Count, t => t.SilencesMax),
        ("繰り返し候補 (組)", m => m.Repetitions.Count, t => t.RepetitionsMax),
        ("審査で不許可 (件)", m => m.ModerationRejects, t => t.ModerationRejectsMax),
        ("期限切れ+失敗 (件)", m => m.Timeouts + m.Failures + (m.Faulted ? 1 : 0), t => t.FailuresMax),
        ("破棄したコメント (件)", m => m.CommentsDiscarded.Values.Sum(), t => t.CommentsDiscardedMax),
    ];

    /// <summary>許容差 (これ以内の変化は same)。</summary>
    public const double Tolerance = 0.05;

    public static IReadOnlyList<ComparisonRow> Compare(SessionMetrics baseline, SessionMetrics candidate,
                                                       EvaluationTargets? targets = null)
    {
        var rows = new List<ComparisonRow>();
        foreach (var (name, get, target) in Metrics)
        {
            double? a = get(baseline);
            double? b = get(candidate);
            string verdict = a is null || b is null ? "n/a"
                : Math.Abs(b.Value - a.Value) <= Math.Max(Tolerance, Math.Abs(a.Value) * Tolerance) ? "same"
                : b < a ? "improved" : "regressed";
            double? goal = targets is null ? null : target(targets);
            bool? met = goal is null ? null : b is null ? false : b <= goal;
            rows.Add(new ComparisonRow(name, a, b, verdict, met, goal));
        }
        return rows;
    }

    /// <summary>
    /// 初回の観測値から目標の**提案**を作る (遅延・沈黙は 20% 短縮、件数は同じか減らす)。測定のない指標は提案しない。
    /// 実機の初回測定から運用者が採否を決めて targets.json に保存する。
    /// </summary>
    public static EvaluationTargets SuggestTargets(SessionMetrics baseline) => new()
    {
        FirstSpeechSecMax = Shrink(baseline.FirstSpeechSec),
        ResponseLatencyP95SecMax = Shrink(baseline.ResponseLatency.P95),
        LongestSilenceSecMax = Shrink(baseline.LongestSilenceSec),
        SilencesMax = baseline.Silences.Count,
        RepetitionsMax = baseline.Repetitions.Count,
        ModerationRejectsMax = baseline.ModerationRejects,
        FailuresMax = baseline.Timeouts + baseline.Failures + (baseline.Faulted ? 1 : 0),
        CommentsDiscardedMax = baseline.CommentsDiscarded.Values.Sum(),
    };

    public static string RenderMarkdown(string baselineName, string candidateName, IReadOnlyList<ComparisonRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 配信比較: {baselineName} → {candidateName}");
        sb.AppendLine();
        sb.AppendLine("> 小さいほど良い観測値のみ。面白さ・キャラクターらしさは各回の評価記録 (レビュー) で比べる。");
        sb.AppendLine();
        sb.AppendLine("| 指標 | 基準 | 今回 | 判定 | 目標 |");
        sb.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var r in rows)
        {
            string verdict = r.Verdict switch
            {
                "improved" => "改善",
                "regressed" => "悪化",
                "same" => "同等",
                _ => "比較不可 (測定なし)",
            };
            string target = r.Target is null ? "-" : $"≤ {Fmt(r.Target)} ({(r.TargetMet == true ? "達成" : "未達")})";
            sb.AppendLine($"| {r.Metric} | {Fmt(r.Baseline)} | {Fmt(r.Candidate)} | {verdict} | {target} |");
        }
        return sb.ToString();
    }

    private static double? Shrink(double? value) => value is { } v ? Math.Round(v * 0.8, 1) : null;

    private static string Fmt(double? value) => value is { } v ? v.ToString("0.##", CultureInfo.InvariantCulture) : "測定なし";
}
