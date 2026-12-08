using System.Text.Json;

namespace Medoz.AiTuber.Core.Evaluation;

/// <summary>
/// 評価の作業手順 (記録 → 観測値 → 評価記録の下書き → レビュー → 比較) のファイル操作 (Evaluate CLI から使う)。
/// すべてローカルファイルのみを扱い、外部送信はしない。人がレビューした評価記録は上書きしない。
/// </summary>
public static class EvaluationWorkflow
{
    public sealed record DraftResult(string EvaluationPath, string MetricsPath, SessionMetrics Metrics);

    /// <summary>記録の隣 (<c>data/&lt;slug&gt;/sessions</c> の兄弟) の evaluations ディレクトリ。</summary>
    public static string DefaultEvaluationsDir(string recordPath)
    {
        string sessionsDir = Path.GetDirectoryName(Path.GetFullPath(recordPath))!;
        string parent = Path.GetDirectoryName(sessionsDir) ?? sessionsDir;
        return Path.Combine(parent, "evaluations");
    }

    /// <summary>
    /// 記録から観測値 (*.metrics.json) と評価記録の下書き (Markdown) を作る。
    /// 既存の評価記録は force なしでは上書きせず、status が draft 以外 (レビュー済み・記入中) なら force でも上書きしない。
    /// </summary>
    public static DraftResult WriteDraft(string recordPath, string? evaluationPath = null, bool force = false,
                                         int retentionDays = 30, SessionMetricsOptions? options = null)
    {
        SessionRecord record = SessionRecordFile.Read(recordPath);
        SessionMetrics metrics = SessionMetricsCalculator.Compute(record, options);
        string baseName = Path.GetFileNameWithoutExtension(recordPath);
        evaluationPath ??= Path.Combine(DefaultEvaluationsDir(recordPath), baseName + ".md");
        string metricsPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(recordPath))!,
                                          baseName + SessionRecordFile.MetricsExtension);
        if (SamePath(evaluationPath, recordPath) || SamePath(evaluationPath, metricsPath))
            throw new IOException("評価記録の保存先が入力・観測値と重複しています。");

        (SessionRecordHeader Header, SessionMetrics Metrics)? previous = null;
        if (File.Exists(metricsPath))
        {
            if (!force) throw new IOException($"観測値が既にあります (上書きしません): {metricsPath}");
            try { previous = LoadMetrics(metricsPath); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException)
            { throw new IOException("既存の観測値の所有を確認できないため上書きしません。", ex); }
            if (previous.Value.Header.SessionId != record.Header.SessionId || previous.Value.Header.Format != record.Header.Format)
                throw new IOException("別セッションの観測値は上書きしません。");
        }

        if (File.Exists(evaluationPath))
        {
            var existing = EvaluationReport.Check(File.ReadAllText(evaluationPath));
            if (!force)
            {
                throw new IOException($"評価記録が既にあります (上書きしません): {evaluationPath}");
            }
            if (existing.Status != "draft" || previous is null ||
                File.ReadAllText(evaluationPath) != EvaluationReport.RenderDraft(previous.Value.Header,
                    previous.Value.Metrics, Path.GetFileName(recordPath), retentionDays))
            {
                throw new IOException($"レビューの記入がある評価記録は --force でも上書きしません: {evaluationPath}");
            }
        }

        SafeFile.WriteAllTextAtomic(metricsPath, JsonSerializer.Serialize(new { header = record.Header, metrics },
            new JsonSerializerOptions(SessionRecordFile.JsonOptions) { WriteIndented = true }));
        string markdown = EvaluationReport.RenderDraft(record.Header, metrics, Path.GetFileName(recordPath), retentionDays);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(evaluationPath))!);
        SafeFile.WriteAllTextAtomic(evaluationPath, markdown);
        return new DraftResult(evaluationPath, metricsPath, metrics);
    }

    /// <summary>*.jsonl (記録) または *.metrics.json (算出済み) から観測値を読む。</summary>
    public static (SessionRecordHeader Header, SessionMetrics Metrics) LoadMetrics(string path)
    {
        if (path.EndsWith(SessionRecordFile.MetricsExtension, StringComparison.OrdinalIgnoreCase))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var header = doc.RootElement.GetProperty("header").Deserialize<SessionRecordHeader>(SessionRecordFile.JsonOptions)!;
            var metrics = doc.RootElement.GetProperty("metrics").Deserialize<SessionMetrics>(SessionRecordFile.JsonOptions)!;
            if (header is null || metrics is null) throw new InvalidDataException("観測値の見出しまたは本文がありません。");
            return (header, metrics);
        }
        SessionRecord record = SessionRecordFile.Read(path);
        return (record.Header, SessionMetricsCalculator.Compute(record));
    }

    private static bool SamePath(string left, string right) => string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
