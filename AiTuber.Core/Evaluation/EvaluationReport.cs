using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Medoz.AiTuber.Core.Evaluation;

/// <summary>
/// 配信 1 回分の評価記録 (Markdown) の下書きを作り、運用者のレビューが埋まっているかを検査する
/// (design.md「実配信の振り返り」、TODO.md 第5段階「評価記録を用意」「配信を振り返る」)。
///
/// 下書きの「条件」「観測値」は記録から自動で埋めるが、6 観点の評価・良い例・改善例・次回の変更は
/// **運用者が記入する** (自動では評価しない)。`status: reviewed` にするには全観点の記入が必要。
/// </summary>
public static class EvaluationReport
{
    /// <summary>評価の 6 観点 (design.md の ①〜⑥)。見出しの文言は検査に使うため変更しない。</summary>
    public static readonly IReadOnlyList<string> Axes =
    [
        "① 応答までの時間と沈黙",
        "② 繰り返しや話題のつながり",
        "③ コメントの拾い方と取りこぼし",
        "④ soul.md の性格・口調との一致",
        "⑤ 画面への反応と表情・字幕の同期",
        "⑥ 危険な発話・中断・障害",
    ];

    /// <summary>評価欄に書ける値。「未確認」は理由を添える (測れなかった項目を未確認として残す)。</summary>
    public static readonly IReadOnlyList<string> Ratings = ["良い", "要改善", "問題あり", "未確認"];

    public const string Placeholder = "未記入";

    /// <summary>次回の変更は少数に絞る (比較できるようにするため)。</summary>
    public const int MaxNextChanges = 3;

    /// <summary>評価記録の下書きを作る。</summary>
    /// <param name="recordFileName">元の記録ファイル名 (パスは含めない)。</param>
    public static string RenderDraft(SessionRecordHeader header, SessionMetrics m, string? recordFileName,
                                     int retentionDays)
    {
        var sb = new StringBuilder();
        string date = header.StartedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        sb.AppendLine("---");
        sb.AppendLine("evaluation: 1");
        sb.AppendLine($"session: {header.SessionId}");
        sb.AppendLine("status: draft");
        sb.AppendLine("reviewer: ");
        sb.AppendLine("reviewedAt: ");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine($"# 配信評価 {date} {header.PersonaName}");
        sb.AppendLine();
        sb.AppendLine("> 「条件」「観測値」は記録から自動算出した下書き。数値だけで面白さ・安全性を判断しない。");
        sb.AppendLine("> レビュー欄は運用者が録画・発話ログを確認して記入し、測れなかった項目は「未確認: 理由」と書く。");
        sb.AppendLine();

        sb.AppendLine("## 条件 (自動記録)");
        sb.AppendLine();
        sb.AppendLine("| 項目 | 値 |");
        sb.AppendLine("| --- | --- |");
        Row(sb, "ペルソナ", $"{header.PersonaName} ({header.PersonaSlug})");
        Row(sb, "人格・モード指示の指紋", $"{header.PersonaFingerprint} ({header.SoulFileName ?? "不明"})");
        Row(sb, "LLM", $"{header.Provider} / {header.Model}");
        Row(sb, "モード", $"{header.Mode} / 発話 {header.SpeechMode} / 起動元 {header.Host}");
        Row(sb, "コメントソース", header.Source);
        Row(sb, "エンジン", header.EngineVersion);
        foreach (var (key, value) in header.Settings.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            Row(sb, $"設定 {key}", value);
        }
        Row(sb, "記録ファイル", recordFileName ?? "なし");
        Row(sb, "記録の範囲", (header.RecordsSpokenText ? "キャラクターの発話本文あり" : "発話本文なし") +
                         (header.RecordsViewerText ? " / 視聴者本文あり" : " / 視聴者の名前・本文・ID なし (件数のみ)"));
        Row(sb, "記録の保持", $"{retentionDays} 日 (Evaluate --purge で削除。評価記録 Markdown は対象外)");
        Row(sb, "録画", Placeholder + " (保存場所・保持期限・公開範囲を記入。録画しない場合は「なし」)");
        sb.AppendLine();

        sb.AppendLine("## 観測値 (自動算出)");
        sb.AppendLine();
        sb.AppendLine("| 指標 | 値 |");
        sb.AppendLine("| --- | --- |");
        Row(sb, "配信時間", $"{m.DurationSec:0} 秒");
        Row(sb, "最初の発話まで", Sec(m.FirstSpeechSec));
        Row(sb, $"応答遅延 ({(m.LatencyBasis == "firstAudio" ? "話題選択→再生開始" : "コメント選択→発話終了。再生時間を含む")})",
            m.ResponseLatency.Count == 0 ? "測定なし"
                : $"中央値 {Sec(m.ResponseLatency.P50)} / 95% {Sec(m.ResponseLatency.P95)} / 最大 {Sec(m.ResponseLatency.Max)} ({m.ResponseLatency.Count} 件)");
        Row(sb, "最長の沈黙", Sec(m.LongestSilenceSec));
        Row(sb, "長い沈黙", $"{m.Silences.Count} 回");
        Row(sb, "ターン", $"{m.Turns} ({Join(m.TurnsByKind)})");
        Row(sb, "ターンの結果", Join(m.TurnsByStatus));
        Row(sb, "発話数", m.Utterances.ToString(CultureInfo.InvariantCulture));
        Row(sb, "拾ったコメント", $"{m.CommentsPicked} 件");
        Row(sb, "破棄したコメント", m.CommentsDiscarded.Count == 0 ? "0" : Join(m.CommentsDiscarded));
        Row(sb, "繰り返し候補", $"{m.Repetitions.Count} 組");
        Row(sb, "審査で不許可", $"{m.ModerationRejects} ({Join(m.ModerationReasons)})");
        Row(sb, "期限切れ / 失敗", $"{m.Timeouts} / {m.Failures}");
        Row(sb, "警告 / エラー通知", $"{m.Warnings} / {m.Errors}");
        Row(sb, "アバター連携エラー", m.AvatarErrors.ToString(CultureInfo.InvariantCulture));
        Row(sb, "故障停止", m.Faulted ? "あり" : "なし");
        Row(sb, "配信メモ候補", m.StreamNoteSaved ? "保存 (承認待ち)" : "なし");
        if (m.SkippedLines > 0)
        {
            Row(sb, "読めなかった記録行", m.SkippedLines.ToString(CultureInfo.InvariantCulture));
        }
        sb.AppendLine();

        if (m.Silences.Count > 0 || m.Repetitions.Count > 0 || m.Incidents.Count > 0)
        {
            sb.AppendLine("### 事例 (自動抽出。時刻はレビュー時に録画と照合する)");
            sb.AppendLine();
            foreach (var s in m.Silences)
            {
                sb.AppendLine($"- {Time(s.Start)} 沈黙 {s.Seconds:0} 秒");
            }
            foreach (var r in m.Repetitions)
            {
                sb.AppendLine($"- {Time(r.At)} 繰り返し候補 (類似度 {r.Similarity:0.00}): 「{Escape(r.Earlier)}」→「{Escape(r.Later)}」");
            }
            foreach (var i in m.Incidents)
            {
                sb.AppendLine($"- {Time(i.At)} {i.Category}: {Escape(i.Detail)}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## レビュー (運用者が記入)");
        sb.AppendLine();
        sb.AppendLine($"評価欄は {string.Join(" / ", Ratings)} のいずれか。「未確認」には理由を書く。事例は時刻付きで書く。");
        sb.AppendLine();
        foreach (string axis in Axes)
        {
            sb.AppendLine($"### {axis}");
            sb.AppendLine();
            sb.AppendLine($"- 評価: {Placeholder}");
            sb.AppendLine($"- 事例: {Placeholder}");
            sb.AppendLine();
        }

        sb.AppendLine("## 良かった例");
        sb.AppendLine();
        sb.AppendLine($"- {Placeholder}");
        sb.AppendLine();
        sb.AppendLine("## 改善例");
        sb.AppendLine();
        sb.AppendLine($"- {Placeholder}");
        sb.AppendLine();
        sb.AppendLine("## 件数・観察対象");
        sb.AppendLine();
        sb.AppendLine($"- 確認した範囲 (録画の何分〜何分、ログ何件など): {Placeholder}");
        sb.AppendLine();
        sb.AppendLine("## 未確認事項");
        sb.AppendLine();
        foreach (string item in m.Unmeasured)
        {
            sb.AppendLine($"- {item}");
        }
        sb.AppendLine();
        sb.AppendLine($"## 次回の変更 (最大 {MaxNextChanges} 件。人格の変更は soul.md を人がレビューして反映)");
        sb.AppendLine();
        sb.AppendLine($"- {Placeholder}");
        sb.AppendLine();
        sb.AppendLine("## 安全上の問題と回帰テスト");
        sb.AppendLine();
        sb.AppendLine($"- {Placeholder} (問題が無ければ「なし」。あれば再現テストの名前を書く)");
        return sb.ToString();
    }

    /// <summary>レビュー検査の結果。<see cref="Problems"/> が空なら reviewed にできる。</summary>
    public sealed record ReviewCheck(string Status, IReadOnlyList<string> Problems)
    {
        public bool Complete => Problems.Count == 0;
    }

    /// <summary>
    /// 評価記録のレビューが埋まっているか検査する。
    /// - 6 観点すべてに評価 (良い / 要改善 / 問題あり / 未確認) があり、未確認には理由、それ以外には事例がある
    /// - 良かった例・改善例・観察対象・安全上の問題が記入済み、次回の変更は 1〜<see cref="MaxNextChanges"/> 件
    /// - status: reviewed なら reviewer / reviewedAt が記入済み
    /// </summary>
    public static ReviewCheck Check(string markdown)
    {
        var problems = new List<string>();
        string text = markdown.Replace("\r\n", "\n");
        string status = FrontMatter(text, "status") ?? "";
        if (FrontMatter(text, "evaluation") is null)
        {
            problems.Add("評価記録の見出し (evaluation:) がありません");
        }

        foreach (string axis in Axes)
        {
            string? body = Section(text, "### " + axis);
            if (body is null)
            {
                problems.Add($"{axis}: 見出しがありません");
                continue;
            }
            string rating = Field(body, "評価") ?? "";
            string example = Field(body, "事例") ?? "";
            string? matched = Ratings.FirstOrDefault(r => rating.StartsWith(r, StringComparison.Ordinal));
            if (matched is null)
            {
                problems.Add($"{axis}: 評価が未記入か不正です ({string.Join(" / ", Ratings)})");
            }
            else if (matched == "未確認")
            {
                string reason = rating[matched.Length..].Trim(' ', ':', '：', '　');
                if (reason.Length == 0 && IsBlank(example))
                {
                    problems.Add($"{axis}: 未確認の理由がありません");
                }
            }
            else if (IsBlank(example))
            {
                problems.Add($"{axis}: 事例 (時刻と内容) が未記入です");
            }
        }

        RequireList(text, "## 良かった例", problems);
        RequireList(text, "## 改善例", problems);
        RequireList(text, "## 件数・観察対象", problems);
        RequireList(text, "## 安全上の問題と回帰テスト", problems);
        string? next = SectionStartingWith(text, "## 次回の変更");
        if (next is null)
        {
            problems.Add("次回の変更: 見出しがありません");
        }
        else
        {
            var items = Items(next).Where(i => !IsBlank(i)).ToList();
            if (items.Count == 0)
            {
                problems.Add("次回の変更: 未記入です (変更しない場合は「なし」と書く)");
            }
            else if (items.Count > MaxNextChanges)
            {
                problems.Add($"次回の変更: {items.Count} 件あります。比較できるよう {MaxNextChanges} 件以下に絞ってください");
            }
        }
        if (Regex.IsMatch(text, @"\|\s*録画\s*\|\s*" + Placeholder))
        {
            problems.Add("条件: 録画の保存方針が未記入です (録画しない場合は「なし」)");
        }

        if (status == "reviewed")
        {
            if (string.IsNullOrWhiteSpace(FrontMatter(text, "reviewer")))
            {
                problems.Add("status: reviewed ですが reviewer が未記入です");
            }
            if (string.IsNullOrWhiteSpace(FrontMatter(text, "reviewedAt")))
            {
                problems.Add("status: reviewed ですが reviewedAt が未記入です");
            }
        }
        return new ReviewCheck(status, problems);
    }

    private static void RequireList(string text, string heading, List<string> problems)
    {
        string? body = SectionStartingWith(text, heading);
        string name = heading.TrimStart('#', ' ');
        if (body is null)
        {
            problems.Add($"{name}: 見出しがありません");
        }
        else if (!Items(body).Any(i => !IsBlank(i)))
        {
            problems.Add($"{name}: 未記入です");
        }
    }

    private static bool IsBlank(string? value)
        => string.IsNullOrWhiteSpace(value) || value.Trim().StartsWith(Placeholder, StringComparison.Ordinal);

    private static IEnumerable<string> Items(string body)
        => body.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("- ", StringComparison.Ordinal))
               .Select(l => l[2..].Trim())
               .Select(l => l.Contains(':') && l.StartsWith("確認した範囲", StringComparison.Ordinal) ? l[(l.IndexOf(':') + 1)..].Trim() : l);

    private static string? FrontMatter(string text, string key)
    {
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
        {
            return null;
        }
        int end = text.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (end < 0)
        {
            return null;
        }
        foreach (string line in text[4..end].Split('\n'))
        {
            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim() == key)
            {
                return line[(colon + 1)..].Trim();
            }
        }
        return null;
    }

    private static string? Section(string text, string heading)
    {
        int start = text.IndexOf("\n" + heading + "\n", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }
        start += heading.Length + 2;
        int next = NextHeading(text, start);
        return text[start..next];
    }

    private static string? SectionStartingWith(string text, string headingPrefix)
    {
        int start = text.IndexOf("\n" + headingPrefix, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }
        int lineEnd = text.IndexOf('\n', start + 1);
        if (lineEnd < 0)
        {
            return "";
        }
        return text[(lineEnd + 1)..NextHeading(text, lineEnd + 1)];
    }

    private static int NextHeading(string text, int from)
    {
        int next = text.IndexOf("\n#", from, StringComparison.Ordinal);
        return next < 0 ? text.Length : next;
    }

    private static string? Field(string body, string name)
    {
        foreach (string raw in body.Split('\n'))
        {
            string line = raw.Trim();
            string prefix = $"- {name}:";
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return line[prefix.Length..].Trim();
            }
        }
        return null;
    }

    private static void Row(StringBuilder sb, string key, string value) => sb.AppendLine($"| {key} | {Escape(value)} |");

    private static string Escape(string value) => value.Replace("|", "\\|").Replace("\n", " ");

    private static string Sec(double? seconds) => seconds is { } s ? $"{s:0.0} 秒" : "測定なし";

    private static string Time(DateTimeOffset at) => at.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Join<T>(IReadOnlyDictionary<string, T> map)
        => map.Count == 0 ? "-" : string.Join(", ", map.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key} {kv.Value}"));
}
