using System.Text.Json;
using Medoz.AiTuber.Core;
using Medoz.AiTuber.Core.Evaluation;

// 配信評価ツール (TODO.md 第5段階 / docs/evaluation.md)。ローカルファイルのみを扱い、外部送信はしない。
//
//   dotnet run --project Evaluate -- --list                                  # 記録の一覧 (data/<slug>/sessions)
//   dotnet run --project Evaluate -- --report <record.jsonl> [--out <md>] [--force]
//                                                                           # 観測値 (*.metrics.json) と評価記録の下書きを作る
//   dotnet run --project Evaluate -- --check <evaluation.md>                # レビューの記入漏れを検査 (完了なら exit 0)
//   dotnet run --project Evaluate -- --compare <基準> <今回> [--targets <targets.json>] [--out <md>]
//                                                                           # 2 回の観測値を比べる (.jsonl / .metrics.json)
//   dotnet run --project Evaluate -- --suggest-targets <record>             # 初回から目標の提案を表示 (保存しない)
//   dotnet run --project Evaluate -- --purge [--older-than-days N] [--apply]
//                                                                           # 保持期間を過ぎた記録を一覧 (--apply で削除)
//   共通: --dir <sessions ディレクトリ> で保存先を指定 (既定は PERSONA_DIR の slug から data/<slug>/sessions)

try
{
    return Run(args);
}
catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException
                               or UnauthorizedAccessException or PersonaLoadException or KeyNotFoundException)
{
    Console.Error.WriteLine($"エラー: {ex.Message}");
    return 2;
}

static int Run(string[] args)
{
    if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
    {
        PrintUsage();
        return args.Length == 0 ? 1 : 0;
    }
    var commands = new Dictionary<string, string[]>
    {
        ["--list"] = ["--dir"], ["--report"] = ["--out", "--force"], ["--check"] = [],
        ["--compare"] = ["--targets", "--out"], ["--suggest-targets"] = [],
        ["--purge"] = ["--dir", "--older-than-days", "--apply"],
    };
    var selected = args.Where(commands.ContainsKey).ToArray();
    if (selected.Length != 1) throw new ArgumentException("操作を1つだけ指定してください。");
    var seen = new HashSet<string>();
    for (int i = 0; i < args.Length; i++)
    {
        string key = args[i];
        if (!seen.Add(key) || (key != selected[0] && !commands[selected[0]].Contains(key)))
            throw new ArgumentException("未知・重複または組み合わせ不可のオプションです。");
        int n = key switch { "--compare" => 2, "--list" or "--purge" or "--apply" or "--force" => 0, _ => 1 };
        for (int j = 0; j < n; j++)
            if (++i >= args.Length || args[i].StartsWith("--") || string.IsNullOrWhiteSpace(args[i]))
                throw new ArgumentException($"{key} の値が不足しています。");
    }
    string? Option(string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
    string SessionsDir()
    {
        if (Option("--dir") is { } dir)
        {
            return dir;
        }
        var config = AppConfig.LoadFromEnvironment();
        var package = PersonaPackage.Load(config.PersonaDir);
        Console.WriteLine($"人格 {package.Manifest.Slug} / 保存先 {config.DataDir}");
        return SessionRecordFile.SessionsDir(config.DataDir, package.Manifest.Slug);
    }
    int retention = int.TryParse(Environment.GetEnvironmentVariable("SESSION_RECORD_RETENTION_DAYS"), out int r) && r > 0 ? r : 30;

    if (args.Contains("--list"))
    {
        string dir = SessionsDir();
        var files = SessionRecordFile.List(dir);
        Console.WriteLine($"記録: {dir} ({files.Count} 件)");
        foreach (string file in files)
        {
            try
            {
                var record = SessionRecordFile.Read(file);
                var m = SessionMetricsCalculator.Compute(record);
                Console.WriteLine($"  {Path.GetFileName(file)}  {record.Header.Mode} {record.Header.Provider}/{record.Header.Model}" +
                                  $"  {m.DurationSec:0}秒 ターン{m.Turns} 不許可{m.ModerationRejects} 失敗{m.Failures + m.Timeouts}");
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Console.WriteLine($"  {Path.GetFileName(file)}  (読めません: {ex.Message})");
            }
        }
        return 0;
    }

    if (Option("--report") is { } reportPath)
    {
        var result = EvaluationWorkflow.WriteDraft(reportPath, Option("--out"), args.Contains("--force"), retention);
        Console.WriteLine($"観測値: {result.MetricsPath}");
        Console.WriteLine($"評価記録の下書き: {result.EvaluationPath}");
        Console.WriteLine("レビュー欄を録画・ログを見て記入し、--check で記入漏れを確認してください。");
        return 0;
    }

    if (Option("--check") is { } checkPath)
    {
        var check = EvaluationReport.Check(File.ReadAllText(checkPath));
        if (check.Complete)
        {
            Console.WriteLine(check.Status == "reviewed"
                ? "レビュー完了 (status: reviewed)。"
                : $"記入は揃っています。status を reviewed にし reviewer / reviewedAt を記入してください (現在: {check.Status})。");
            return check.Status == "reviewed" ? 0 : 1;
        }
        Console.WriteLine($"未完了の項目 ({check.Problems.Count} 件):");
        foreach (string problem in check.Problems)
        {
            Console.WriteLine($"  - {problem}");
        }
        return 1;
    }

    int compareIndex = Array.IndexOf(args, "--compare");
    if (compareIndex >= 0)
    {
        if (compareIndex + 2 >= args.Length)
        {
            Console.Error.WriteLine("--compare には 基準 と 今回 の 2 つのファイルを指定してください。");
            return 1;
        }
        var baseline = EvaluationWorkflow.LoadMetrics(args[compareIndex + 1]);
        var candidate = EvaluationWorkflow.LoadMetrics(args[compareIndex + 2]);
        EvaluationTargets? targets = Option("--targets") is { } t ? EvaluationTargets.Load(t) : null;
        var rows = EvaluationComparison.Compare(baseline.Metrics, candidate.Metrics, targets);
        string markdown = EvaluationComparison.RenderMarkdown(
            Path.GetFileName(args[compareIndex + 1]), Path.GetFileName(args[compareIndex + 2]), rows);
        if (baseline.Header.PersonaFingerprint != candidate.Header.PersonaFingerprint)
        {
            markdown += Environment.NewLine + "> 人格・モード指示の指紋が異なります (人格の変更を含む比較)。" + Environment.NewLine;
        }
        if (baseline.Header.Model != candidate.Header.Model || baseline.Header.Mode != candidate.Header.Mode)
        {
            markdown += Environment.NewLine + "> モデルまたはモードが異なります。差の原因を切り分けて解釈してください。" + Environment.NewLine;
        }
        if (Option("--out") is { } outPath)
        {
            SafeFile.WriteAllTextAtomic(outPath, markdown);
            Console.WriteLine($"比較を保存しました: {outPath}");
        }
        else
        {
            Console.WriteLine(markdown);
        }
        return 0;
    }

    if (Option("--suggest-targets") is { } suggestPath)
    {
        var (_, metrics) = EvaluationWorkflow.LoadMetrics(suggestPath);
        var suggestion = EvaluationComparison.SuggestTargets(metrics);
        Console.WriteLine("目標の提案 (保存はしません。採用する値を運用者が決めて evaluations/targets.json に保存してください):");
        Console.WriteLine(JsonSerializer.Serialize(suggestion, new JsonSerializerOptions(SessionRecordFile.JsonOptions) { WriteIndented = true }));
        return 0;
    }

    if (args.Contains("--purge"))
    {
        int days = retention;
        if (Option("--older-than-days") is { } raw && (!int.TryParse(raw, out days) || days is < 1 or > 36500))
            throw new ArgumentException("--older-than-days は 1〜36500 の整数を指定してください。");
        bool apply = args.Contains("--apply");
        string dir = SessionsDir();
        var targets = SessionRecordFile.Purge(dir, TimeSpan.FromDays(days), apply);
        Console.WriteLine($"{dir} の {days} 日より古い記録: {targets.Count} 件{(apply ? " を削除しました" : " (--apply で削除。評価記録 Markdown は対象外)")}");
        foreach (string file in targets)
        {
            Console.WriteLine($"  {Path.GetFileName(file)}");
        }
        return 0;
    }

    PrintUsage();
    return 1;
}

static void PrintUsage()
{
    Console.WriteLine("""
        配信評価ツール (ローカルのみ)
          --list                                     記録の一覧
          --report <record.jsonl> [--out <md>] [--force]  評価記録の下書きを作る
          --check <evaluation.md>                    レビューの記入漏れを検査
          --compare <基準> <今回> [--targets <json>] [--out <md>]  観測値を比べる
          --suggest-targets <record>                 目標の提案を表示 (保存しない)
          --purge [--older-than-days N] [--apply]    保持期間を過ぎた記録を削除
          --dir <dir>                                記録ディレクトリ (既定 data/<slug>/sessions)
        """);
}
