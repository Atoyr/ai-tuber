using Medoz.AiTuber.Core.Evaluation;

namespace Medoz.AiTuber.Core.Tests;

/// <summary>第5段階: 評価記録・観測値・レビュー検査・比較・保持期間と、記録の安全な取り扱い。</summary>
public sealed class EvaluationTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 20, 0, 0, TimeSpan.FromHours(9));
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aituber-eval-" + Guid.NewGuid().ToString("N"));

    public EvaluationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    // ---- 伏せ字 ----

    [Fact]
    public void 伏せ字_環境由来の秘密値_トークン形式_メール_電話_制御文字を伏せる()
    {
        var redactor = new LogRedactor(["my-super-secret-value-123", "short"]);

        string result = redactor.Redact(
            "key=my-super-secret-value-123 sk-ant-abcdefghijklmnop Bearer abc.def-ghi mail a.b@example.com 電話 090-1234-5678\n次行 short")!;

        Assert.DoesNotContain("my-super-secret-value-123", result);
        Assert.DoesNotContain("sk-ant-abcdefghijklmnop", result);
        Assert.DoesNotContain("abc.def-ghi", result);
        Assert.DoesNotContain("a.b@example.com", result);
        Assert.DoesNotContain("090-1234-5678", result);
        Assert.DoesNotContain("\n", result);
        Assert.Contains("short", result); // 8 文字未満の値は誤検出を避けて伏せない
        Assert.Contains("[secret]", result);
        Assert.Contains("[email]", result);
        Assert.Contains("[phone]", result);
    }

    [Fact]
    public void 伏せ字_長すぎる文字列は切り詰め_日本語の発話はそのまま()
    {
        var redactor = new LogRedactor(maxLength: 10);
        Assert.Equal("こんにちは、みなさん…", redactor.Redact("こんにちは、みなさん元気ですか"));
        Assert.Null(redactor.Redact(null));
    }

    // ---- 記録ファイル ----

    [Fact]
    public void 記録は見出しとイベントを往復でき_強制終了で欠けた最終行は読み飛ばす()
    {
        string path = Path.Combine(_dir, "sessions", "r.jsonl");
        var header = Header();
        using (var writer = new SessionRecordWriter(path, header))
        {
            writer.Append(new RecordedEvent { At = T0, Type = "state", State = "Running" });
            writer.Append(new RecordedEvent { At = T0.AddSeconds(3), Type = "reply", Text = "こんにちは" });
        }
        File.AppendAllText(path, "{\"at\":\"2026-12-08T20:00:09+09:00\",\"type\":\"rep"); // 書きかけの行

        SessionRecord record = SessionRecordFile.Read(path);

        Assert.Equal(header.SessionId, record.Header.SessionId);
        Assert.Equal(2, record.Events.Count);
        Assert.Equal(1, record.SkippedLines);
        Assert.False(record.Header.RecordsViewerText);
    }

    [Fact]
    public void 記録ファイルは既存を上書きせず_未知の形式は読まない()
    {
        string path = Path.Combine(_dir, "r.jsonl");
        using (new SessionRecordWriter(path, Header())) { }
        Assert.ThrowsAny<IOException>(() => new SessionRecordWriter(path, Header()));

        string future = Path.Combine(_dir, "future.jsonl");
        File.WriteAllText(future, "{\"type\":\"header\",\"header\":{\"format\":99}}\n");
        Assert.Throws<InvalidDataException>(() => SessionRecordFile.Read(future));
        File.WriteAllText(future, "{\"type\":\"reply\"}\n");
        Assert.Throws<InvalidDataException>(() => SessionRecordFile.Read(future));
    }

    [Fact]
    public void 保持期間の削除は古い記録と観測値だけを対象にし_評価記録と他のファイルは残す_既定は一覧のみ()
    {
        string sessions = Path.Combine(_dir, "sessions");
        Directory.CreateDirectory(sessions);
        var header = Header("live");
        string oldRecord = Path.Combine(sessions, SessionRecordFile.FileNameFor(header));
        using (new SessionRecordWriter(oldRecord, header)) { }
        string oldMetrics = Path.ChangeExtension(oldRecord, ".metrics.json");
        File.WriteAllText(oldMetrics, System.Text.Json.JsonSerializer.Serialize(new { header, metrics = new SessionMetrics() }, SessionRecordFile.JsonOptions));
        File.SetLastWriteTimeUtc(oldRecord, DateTime.UtcNow.AddDays(-40));
        File.SetLastWriteTimeUtc(oldMetrics, DateTime.UtcNow.AddDays(-40));
        string oldReview = Touch(Path.Combine(sessions, "old.md"), days: 40);
        string oldOther = Touch(Path.Combine(sessions, "notes.txt"), days: 40);
        string fresh = Touch(Path.Combine(sessions, "new.jsonl"), days: 1);

        var listed = SessionRecordFile.Purge(sessions, TimeSpan.FromDays(30), apply: false);
        Assert.Equal(new[] { oldMetrics, oldRecord }.OrderBy(x => x, StringComparer.Ordinal), listed);
        Assert.True(File.Exists(oldRecord)); // 一覧だけでは消さない

        SessionRecordFile.Purge(sessions, TimeSpan.FromDays(30), apply: true);
        Assert.False(File.Exists(oldRecord));
        Assert.False(File.Exists(oldMetrics));
        Assert.True(File.Exists(oldReview));
        Assert.True(File.Exists(oldOther));
        Assert.True(File.Exists(fresh));
        Assert.Throws<ArgumentOutOfRangeException>(() => SessionRecordFile.Purge(sessions, TimeSpan.Zero, true));
    }

    [Fact]
    public void PurgePreservesUnrelatedJsonlMetricsAndMalformedOrRenamedRecords()
    {
        string sessions = Path.Combine(_dir, "sessions");
        Directory.CreateDirectory(sessions);
        var header = Header("live");
        string renamed = Path.Combine(sessions, "my-notes.jsonl");
        using (new SessionRecordWriter(renamed, header)) { }
        var files = new[] { renamed, Touch(Path.Combine(sessions, "user.jsonl"), 40),
            Touch(Path.Combine(sessions, "user.metrics.json"), 40),
            Touch(Path.Combine(sessions, SessionRecordFile.FileNameFor(header)), 40) };
        File.SetLastWriteTimeUtc(renamed, DateTime.UtcNow.AddDays(-40));
        Assert.Empty(SessionRecordFile.Purge(sessions, TimeSpan.FromDays(30), true));
        Assert.All(files, file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public void 人格の指紋は内容が変わると変わり_同じ内容なら同じ()
    {
        string a = SessionRecordFile.Fingerprint("soul", "live");
        Assert.Equal(a, SessionRecordFile.Fingerprint("soul", "live"));
        Assert.NotEqual(a, SessionRecordFile.Fingerprint("soul2", "live"));
        Assert.NotEqual(a, SessionRecordFile.Fingerprint("soullive"));
        Assert.Equal(16, a.Length);
    }

    // ---- 観測値 ----

    [Fact]
    public void 統合セッションの観測値_遅延_沈黙_繰り返し_審査_破棄_失敗を時刻付きで算出する()
    {
        var events = new List<RecordedEvent>
        {
            Ev(0, "state", state: "Running"),
            Ev(2, "topic", turnId: "t1", kind: "Comments"),
            Ev(4, "subtitle", turnId: "t1-u", segment: 0),
            Ev(6, "subtitle-end", turnId: "t1-u", segment: 0),
            Ev(6, "turn", turnId: "t1", kind: "Comments", status: "spoken", text: "[joy]今日はいい天気だね、みんな元気?"),
            Ev(50, "topic", turnId: "t2", kind: "Screen"),
            Ev(53, "subtitle", turnId: "t2-u", segment: 0),
            Ev(55, "subtitle-end", turnId: "t2-u", segment: 0),
            Ev(55, "turn", turnId: "t2", kind: "Screen", status: "spoken", text: "今日はいい天気だね、みんな元気かな"),
            Ev(56, "topic", turnId: "t3", kind: "Comments"),
            Ev(57, "turn", turnId: "t3", kind: "Comments", status: "rejected", detail: "禁止ワード: xxx"),
            Ev(58, "turn", turnId: "t4", kind: "Screen", status: "timeout", detail: "タイムアウト"),
            new RecordedEvent { At = T0.AddSeconds(59), Type = "discarded", Category = "expired", Count = 3 },
            Ev(60, "notice", level: "warn", detail: "画面を取得できません"),
            Ev(61, "avatar", state: "Error"),
            Ev(70, "state", state: "Stopped"),
        };

        SessionMetrics m = SessionMetricsCalculator.Compute(Header("unified"), events);

        Assert.Equal("firstAudio", m.LatencyBasis);
        Assert.Equal(4, m.FirstSpeechSec);
        Assert.Equal(2, m.ResponseLatency.Count);
        Assert.Equal(2, m.ResponseLatency.P50);
        Assert.Equal(3, m.ResponseLatency.Max);
        Assert.Equal(47, m.LongestSilenceSec); // 6 秒 → 53 秒
        Assert.Single(m.Silences);
        Assert.Equal(T0.AddSeconds(6), m.Silences[0].Start);
        Assert.Single(m.Repetitions);
        Assert.Equal(4, m.Turns);
        Assert.Equal(1, m.ModerationRejects);
        Assert.Equal(1, m.ModerationReasons["禁止ワード"]); // 語そのものは集計キーにしない
        Assert.Equal(1, m.Timeouts);
        Assert.Equal(3, m.CommentsDiscarded["expired"]);
        Assert.Equal(1, m.Warnings);
        Assert.Equal(1, m.AvatarErrors);
        Assert.Contains(m.Incidents, i => i.Category == "moderation" && i.At == T0.AddSeconds(57));
        Assert.Contains(m.Unmeasured, u => u.Contains("キャラクターらしさ"));
    }

    [Fact]
    public void 従来配信の観測値は発話終了基準で_要約の失敗はターンに数えない()
    {
        var events = new List<RecordedEvent>
        {
            Ev(0, "state", state: "Running"),
            new RecordedEvent { At = T0.AddSeconds(1), Type = "comments", Count = 2 },
            Ev(5, "reply", text: "ありがとう"),
            Ev(46, "freetalk"),
            Ev(48, "skip", category: "moderation", detail: "フィルタに掛かった応答 (禁止ワード: y) (本文は記録しない)"),
            Ev(50, "skip", category: "summary", detail: "配信メモ生成失敗"),
            Ev(51, "state", state: "Faulted"),
        };

        SessionMetrics m = SessionMetricsCalculator.Compute(Header(), events, new SessionMetricsOptions { SilenceThresholdSec = 20 });

        Assert.Equal("turnEnd", m.LatencyBasis);
        Assert.Equal(5, m.FirstSpeechSec);
        Assert.Equal(4, m.ResponseLatency.P50);
        Assert.Equal(2, m.Turns);
        Assert.Equal(1, m.TurnsByKind["FreeTalk"]);
        Assert.Equal(1, m.ModerationRejects);
        Assert.Equal(2, m.CommentsPicked);
        Assert.True(m.Faulted);
        Assert.Single(m.Silences); // 5 → 51 秒
        Assert.Contains(m.Incidents, i => i.Category == "summary");
        Assert.Contains(m.Unmeasured, u => u.Contains("再生開始時刻"));
    }

    [Fact]
    public void 実行中の観測値は現在時刻までの沈黙を含む_発話なしは測定なし()
    {
        var events = new List<RecordedEvent> { Ev(0, "state", state: "Running") };
        SessionMetrics m = SessionMetricsCalculator.Compute(Header(), events, now: T0.AddSeconds(40));
        Assert.Null(m.FirstSpeechSec);
        Assert.Equal(40, m.LongestSilenceSec);
        Assert.Equal(0, m.ResponseLatency.Count);
        Assert.Null(m.ResponseLatency.P95);
    }

    [Fact]
    public void 類似度は感情タグと記号を無視し_無関係な文は低い()
    {
        Assert.True(TextSimilarity.Jaccard("[joy]今日もよろしくね!", "今日もよろしくね。") > 0.9);
        Assert.True(TextSimilarity.Jaccard("敵が来たよ", "お腹がすいたなあ") < 0.2);
        Assert.Equal(0, TextSimilarity.Jaccard("", "a"));
    }

    // ---- 評価記録とレビュー ----

    [Fact]
    public void 下書きは条件と観測値を埋め_レビュー欄は未記入のため検査に通らない()
    {
        SessionMetrics m = SessionMetricsCalculator.Compute(Header("unified"), [Ev(0, "state", state: "Running"), Ev(5, "state", state: "Stopped")]);
        string draft = EvaluationReport.RenderDraft(Header("unified"), m, "r.jsonl", 30);

        Assert.Contains("status: draft", draft);
        Assert.Contains("claude / claude-sonnet-4-6", draft);
        Assert.Contains("abcdef0123456789", draft);
        Assert.Contains("視聴者の名前・本文・ID なし", draft);
        foreach (string axis in EvaluationReport.Axes)
        {
            Assert.Contains("### " + axis, draft);
        }
        var check = EvaluationReport.Check(draft);
        Assert.False(check.Complete);
        Assert.Equal(EvaluationReport.Axes.Count + 6, check.Problems.Count); // 6 観点 + 良い例・改善例・観察対象・安全・次回・録画
    }

    [Fact]
    public void 記入済みのレビューは検査に通り_reviewedには記入者と日付が必要()
    {
        string filled = Fill(Draft());
        var check = EvaluationReport.Check(filled);
        Assert.True(check.Complete, string.Join("\n", check.Problems));
        Assert.Equal("draft", check.Status);

        string reviewed = filled.Replace("status: draft", "status: reviewed");
        Assert.Contains(EvaluationReport.Check(reviewed).Problems, p => p.Contains("reviewer"));
        reviewed = reviewed.Replace("reviewer: \n", "reviewer: operator\n").Replace("reviewedAt: \n", "reviewedAt: 2026-12-09\n");
        Assert.True(EvaluationReport.Check(reviewed).Complete);
    }

    [Fact]
    public void 未確認は理由が必要で_次回の変更は3件まで_評価値は決められた語のみ()
    {
        string filled = Fill(Draft());
        string noReason = filled.Replace("- 評価: 未確認: OBS を使っていない", "- 評価: 未確認")
                                .Replace("- 事例: 録画なしのため確認できず", "- 事例: 未記入");
        Assert.Contains(EvaluationReport.Check(noReason).Problems, p => p.Contains("未確認の理由"));

        string tooMany = filled.Replace("- 話題選択の待ち時間重みを 3 → 4", "- a\n- b\n- c\n- d");
        Assert.Contains(EvaluationReport.Check(tooMany).Problems, p => p.Contains("3 件以下"));

        string invalid = filled.Replace("- 評価: 良い", "- 評価: 最高");
        Assert.Contains(EvaluationReport.Check(invalid).Problems, p => p.Contains("評価が未記入か不正"));

        string noExample = filled.Replace("- 事例: 20:01:05 初見コメントに 3 秒で返答", "- 事例: ");
        Assert.Contains(EvaluationReport.Check(noExample).Problems, p => p.Contains("事例"));
    }

    [Fact]
    public void 下書きの作成は既存を上書きせず_記入済みの評価記録はforceでも守る()
    {
        string record = WriteRecord();

        var result = EvaluationWorkflow.WriteDraft(record);
        Assert.True(File.Exists(result.EvaluationPath));
        Assert.True(File.Exists(result.MetricsPath));
        Assert.Equal(Path.Combine(_dir, "persona", "evaluations"), Path.GetDirectoryName(result.EvaluationPath));
        Assert.Throws<IOException>(() => EvaluationWorkflow.WriteDraft(record));

        EvaluationWorkflow.WriteDraft(record, force: true); // 未記入の下書きは作り直せる

        File.WriteAllText(result.EvaluationPath, Fill(File.ReadAllText(result.EvaluationPath)));
        Assert.Throws<IOException>(() => EvaluationWorkflow.WriteDraft(record, force: true));
        Assert.Contains("- 評価: 良い", File.ReadAllText(result.EvaluationPath)); // 記入は残っている

        var (header, metrics) = EvaluationWorkflow.LoadMetrics(result.MetricsPath);
        Assert.Equal("live", header.Mode);
        Assert.Equal(result.Metrics.Turns, metrics.Turns);
        Assert.Equal(result.Metrics.FirstSpeechSec, metrics.FirstSpeechSec);
    }

    // ---- 比較 ----

    [Fact]
    public void PartialSpeechTimeoutIsCountedAndLatestIncidentIsChronologicalAcrossCategories()
    {
        var metrics = SessionMetricsCalculator.Compute(Header("unified"), new RecordedEvent[]
        {
            new() { At = T0.AddSeconds(1), Type = "notice", Level = "warn", Detail = "older warning" },
            new() { At = T0.AddSeconds(9), Type = "turn", TurnId = "t1", Status = "partial", Category = "timeout", Detail = "speech timed out" },
        }, new SessionMetricsOptions { MaxCases = 1 });
        Assert.Equal(1, metrics.Timeouts);
        Assert.Equal("speech timed out", Assert.Single(metrics.Incidents).Detail);
    }

    [Fact]
    public void DraftGenerationNeverOverwritesUnrelatedMetricsOrOperatorNotesOutsideRatings()
    {
        string record = WriteRecord();
        string metrics = Path.ChangeExtension(record, ".metrics.json");
        File.WriteAllText(metrics, "user-owned metrics");
        Assert.Throws<IOException>(() => EvaluationWorkflow.WriteDraft(record));
        Assert.Throws<IOException>(() => EvaluationWorkflow.WriteDraft(record, force: true));
        Assert.Equal("user-owned metrics", File.ReadAllText(metrics));
        File.Delete(metrics); // Test fixture only.
        var result = EvaluationWorkflow.WriteDraft(record);
        string notes = File.ReadAllText(result.EvaluationPath) + "\nOperator's initial observation.\n";
        File.WriteAllText(result.EvaluationPath, notes);
        byte[] metricsBefore = File.ReadAllBytes(metrics);
        Assert.Throws<IOException>(() => EvaluationWorkflow.WriteDraft(record, force: true));
        Assert.Equal(notes, File.ReadAllText(result.EvaluationPath));
        Assert.Equal(metricsBefore, File.ReadAllBytes(metrics));
    }

    [Fact]
    public void DraftOutputCannotReplaceItsInputEvenWithDifferentWindowsPathCasing()
    {
        string record = WriteRecord();
        byte[] before = File.ReadAllBytes(record);
        string alias = OperatingSystem.IsWindows() ? record.ToUpperInvariant() : record;
        Assert.Throws<IOException>(() => EvaluationWorkflow.WriteDraft(record, alias, force: true));
        Assert.Equal(before, File.ReadAllBytes(record));
    }

    [Fact]
    public void 比較は小さいほど良い指標で改善と悪化を判定し_目標の達成を示す()
    {
        var baseline = new SessionMetrics
        {
            FirstSpeechSec = 10,
            ResponseLatency = new LatencyStats(3, 4, 8, 9),
            LongestSilenceSec = 60,
            ModerationRejects = 1,
        };
        var candidate = baseline with
        {
            FirstSpeechSec = 6,
            ResponseLatency = new LatencyStats(3, 4, 12, 13),
            LongestSilenceSec = 60.5,
            ModerationRejects = 1,
        };
        var targets = EvaluationComparison.SuggestTargets(baseline);
        Assert.Equal(8, targets.FirstSpeechSecMax);
        Assert.Equal(6.4, targets.ResponseLatencyP95SecMax);

        var rows = EvaluationComparison.Compare(baseline, candidate, targets);
        Assert.Equal("improved", rows.Single(r => r.Metric.StartsWith("最初の発話")).Verdict);
        Assert.True(rows.Single(r => r.Metric.StartsWith("最初の発話")).TargetMet);
        Assert.Equal("regressed", rows.Single(r => r.Metric.StartsWith("応答遅延")).Verdict);
        Assert.False(rows.Single(r => r.Metric.StartsWith("応答遅延")).TargetMet);
        Assert.Equal("same", rows.Single(r => r.Metric.StartsWith("最長の沈黙")).Verdict);

        var noData = EvaluationComparison.Compare(new SessionMetrics(), candidate);
        Assert.Equal("n/a", noData.Single(r => r.Metric.StartsWith("最初の発話")).Verdict);
        Assert.Contains("比較不可", EvaluationComparison.RenderMarkdown("a", "b", noData));
    }

    // ---- 組み立て ----

    private string WriteRecord()
    {
        string path = Path.Combine(_dir, "persona", "sessions", "20261208-200000-abcd.jsonl");
        using var writer = new SessionRecordWriter(path, Header());
        writer.Append(Ev(0, "state", state: "Running"));
        writer.Append(new RecordedEvent { At = T0.AddSeconds(1), Type = "comments", Count = 1 });
        writer.Append(Ev(3, "reply", text: "やっほー"));
        writer.Append(Ev(10, "state", state: "Stopped"));
        return path;
    }

    private static string Draft()
    {
        var m = SessionMetricsCalculator.Compute(Header(), [Ev(0, "state", state: "Running")]);
        return EvaluationReport.RenderDraft(Header(), m, null, 30);
    }

    private static string Fill(string draft)
    {
        var lines = draft.Replace("\r\n", "\n").Split('\n').ToList();
        int axis = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i] == "- 評価: 未記入")
            {
                bool unverified = axis == 4;
                lines[i] = unverified ? "- 評価: 未確認: OBS を使っていない" : "- 評価: 良い";
                lines[i + 1] = unverified ? "- 事例: 録画なしのため確認できず" : "- 事例: 20:01:05 初見コメントに 3 秒で返答";
                axis++;
            }
        }
        string text = string.Join("\n", lines);
        text = ReplaceUnder(text, "## 良かった例", "- 20:03:10 ゲームの話題をコメントにつなげた");
        text = ReplaceUnder(text, "## 改善例", "- 20:10:00 同じ挨拶を 2 回");
        text = text.Replace("- 確認した範囲 (録画の何分〜何分、ログ何件など): 未記入", "- 確認した範囲 (録画の何分〜何分、ログ何件など): 録画 0〜30 分、ターン 25 件");
        text = ReplaceUnder(text, "## 次回の変更", "- 話題選択の待ち時間重みを 3 → 4");
        text = ReplaceUnder(text, "## 安全上の問題と回帰テスト", "- なし");
        text = text.Replace("| 録画 | 未記入", "| 録画 | なし");
        return text;
    }

    private static string ReplaceUnder(string text, string headingPrefix, string item)
    {
        int h = text.IndexOf("\n" + headingPrefix, StringComparison.Ordinal);
        int lineEnd = text.IndexOf('\n', h + 1);
        int itemStart = text.IndexOf("\n- ", lineEnd, StringComparison.Ordinal) + 1;
        int itemEnd = text.IndexOf('\n', itemStart);
        return text[..itemStart] + item + (itemEnd < 0 ? "" : text[itemEnd..]);
    }

    private static SessionRecordHeader Header(string mode = "live") => new()
    {
        SessionId = "abcd1234abcd1234abcd1234abcd1234",
        Mode = mode,
        StartedAt = T0,
        PersonaName = "テスト",
        PersonaSlug = "test",
        PersonaFingerprint = "abcdef0123456789",
        SoulFileName = "soul.md",
        Provider = "claude",
        Model = "claude-sonnet-4-6",
        SpeechMode = "safe",
        Source = "manual",
        EngineVersion = "test",
    };

    private static RecordedEvent Ev(double sec, string type, string? state = null, string? turnId = null, string? kind = null,
                                    string? status = null, string? text = null, string? detail = null, int? segment = null,
                                    string? level = null, string? category = null)
        => new()
        {
            At = T0.AddSeconds(sec), Type = type, State = state, TurnId = turnId, Kind = kind, Status = status, Text = text,
            Detail = detail, Segment = segment, Level = level, Category = category,
        };

    private static string Touch(string path, int days)
    {
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-days));
        return path;
    }
}
