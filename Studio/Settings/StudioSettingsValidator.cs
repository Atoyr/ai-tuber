using System.Text.RegularExpressions;
using Medoz.AiTuber.Core;
using Medoz.Studio.Commentary;

namespace Medoz.Studio.Settings;

/// <summary>
/// Studio 設定値の検証 (TODO.md 第1段階「パスと設定の検証」)。
/// - <see cref="Validate"/>: PUT /api/settings の変更内容を検証し、エラー一覧を返す (1件でもあれば何も保存しない)
/// - <see cref="Sanitize"/>: 読み込んだ studio.json の不正値を未設定 (null) に戻し、警告を返す
///   (不正値で配信ループを壊さない。ファイル自体は次の保存まで書き換えない)
/// 範囲は運用で意味のある値に限る (0 秒バッチや負の秒数でループが空回りするのを防ぐ)。
/// </summary>
public static class StudioSettingsValidator
{
    public const double MinCommentBatchSec = 0.5, MaxCommentBatchSec = 60;
    public const double MinFreetalkAfterSec = 5, MaxFreetalkAfterSec = 3600;
    public const int MinSpeakerId = 0, MaxSpeakerId = 100_000;
    public const double MinCaptureIntervalSec = 1, MaxCaptureIntervalSec = 3600;
    public const double MinAfterSpeechSec = 0, MaxAfterSpeechSec = 600;
    public const int MaxTextLength = 200;
    public const int MaxPathLength = 260;

    private static readonly string[] Sources = { "manual", "twitch", "youtube" };
    private static readonly string[] Providers = { "claude", "gemini", "openai" };
    private static readonly Regex ModelPattern = new(@"^[A-Za-z0-9._:/\-]{1,100}$", RegexOptions.CultureInvariant);

    /// <summary>変更内容を検証する。エラーが無ければ空。</summary>
    public static IReadOnlyList<string> Validate(SettingsPatch patch)
    {
        var errors = new List<string>();
        if (patch.Immediate is { } im)
        {
            CheckRange(errors, "commentBatchSec", im.CommentBatchSec, MinCommentBatchSec, MaxCommentBatchSec);
            CheckRange(errors, "freetalkAfterSec", im.FreetalkAfterSec, MinFreetalkAfterSec, MaxFreetalkAfterSec);
            if (im.SpeakerId is int id && (id < MinSpeakerId || id > MaxSpeakerId))
            {
                errors.Add($"speakerId は {MinSpeakerId}〜{MaxSpeakerId} にしてください: {id}");
            }
            CheckRange(errors, "captureIntervalSec", im.CaptureIntervalSec, MinCaptureIntervalSec, MaxCaptureIntervalSec);
            CheckRange(errors, "commentaryAfterSpeechSec", im.CommentaryAfterSpeechSec, MinAfterSpeechSec, MaxAfterSpeechSec);
            if (im.CommentaryTimingMode is { } mode &&
                !string.Equals(mode, CommentaryTiming.Interval, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(mode, CommentaryTiming.AfterSpeech, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"commentaryTimingMode は {CommentaryTiming.Interval} / {CommentaryTiming.AfterSpeech} のいずれかです: {mode}");
            }
        }
        if (patch.NextSession is { } next)
        {
            if (next.Source is { } source && !Sources.Contains(source.ToLowerInvariant()))
            {
                errors.Add($"source は {string.Join(" / ", Sources)} のいずれかです: {source}");
            }
            CheckText(errors, "target", next.Target, allowEmpty: true);
            CheckText(errors, "outputDevice", next.OutputDevice, allowEmpty: false);
            if (next.LlmProvider is { } provider && !Providers.Contains(provider.ToLowerInvariant()))
            {
                errors.Add($"llmProvider は {string.Join(" / ", Providers)} のいずれかです: {provider}");
            }
            if (next.LlmModel is { } model && !ModelPattern.IsMatch(model))
            {
                errors.Add("llmModel は英数字と . _ : / - の 100 文字以内にしてください。");
            }
            if (next.PersonaDir is { } dir && ValidatePersonaDir(dir) is { } dirError)
            {
                errors.Add(dirError);
            }
        }
        return errors;
    }

    /// <summary>ペルソナディレクトリの検証。問題が無ければ null。</summary>
    public static string? ValidatePersonaDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || dir.Length > MaxPathLength ||
            dir.Any(char.IsControl) || dir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return $"personaDir が不正です (空・{MaxPathLength} 文字超・制御文字は不可)。";
        }
        try
        {
            string full = Path.GetFullPath(dir);
            if (!Directory.Exists(full))
            {
                return $"personaDir のディレクトリが見つかりません: {full}";
            }
            if (!File.Exists(Path.Combine(full, "persona.json")))
            {
                return $"personaDir に persona.json がありません: {full}";
            }
            PersonaPackage.Load(full, onWarning: _ => { });
        }
        catch (Exception ex) when (ex is PersonaLoadException or IOException or UnauthorizedAccessException
                                  or ArgumentException or NotSupportedException)
        {
            return $"personaDir が不正です: {ex.Message}";
        }
        return null;
    }

    /// <summary>読み込んだ設定の不正値を null に戻す。戻した項目の警告を返す。</summary>
    public static IReadOnlyList<string> Sanitize(StudioSettingsData data)
    {
        var warnings = new List<string>();
        data.CommentBatchSec = KeepInRange(warnings, "commentBatchSec", data.CommentBatchSec, MinCommentBatchSec, MaxCommentBatchSec);
        data.FreetalkAfterSec = KeepInRange(warnings, "freetalkAfterSec", data.FreetalkAfterSec, MinFreetalkAfterSec, MaxFreetalkAfterSec);
        if (data.SpeakerId is int id && (id < MinSpeakerId || id > MaxSpeakerId))
        {
            warnings.Add($"studio.json の speakerId が範囲外のため無視しました: {id}");
            data.SpeakerId = null;
        }
        data.CaptureIntervalSec = KeepInRange(warnings, "captureIntervalSec", data.CaptureIntervalSec, MinCaptureIntervalSec, MaxCaptureIntervalSec);
        data.CommentaryAfterSpeechSec = KeepInRange(warnings, "commentaryAfterSpeechSec", data.CommentaryAfterSpeechSec, MinAfterSpeechSec, MaxAfterSpeechSec);
        if (data.Source is { } source && !Sources.Contains(source.ToLowerInvariant()))
        {
            warnings.Add($"studio.json の source が不正なため無視しました: {source}");
            data.Source = null;
        }
        if (data.LlmProvider is { } provider && !Providers.Contains(provider.ToLowerInvariant()))
        {
            warnings.Add($"studio.json の llmProvider が不正なため無視しました: {provider}");
            data.LlmProvider = null;
        }
        if (data.LlmModel is { } model && !ModelPattern.IsMatch(model))
        {
            warnings.Add("studio.json の llmModel が不正なため無視しました");
            data.LlmModel = null;
        }
        if (data.PersonaDir is { } dir && (string.IsNullOrWhiteSpace(dir) || dir.Length > MaxPathLength || dir.Any(char.IsControl)))
        {
            warnings.Add("studio.json の personaDir が不正なため無視しました");
            data.PersonaDir = null;
        }
        return warnings;
    }

    private static void CheckRange(List<string> errors, string name, double? value, double min, double max)
    {
        if (value is double v && (double.IsNaN(v) || double.IsInfinity(v) || v < min || v > max))
        {
            errors.Add($"{name} は {min}〜{max} にしてください: {v}");
        }
    }

    private static double? KeepInRange(List<string> warnings, string name, double? value, double min, double max)
    {
        if (value is double v && (double.IsNaN(v) || double.IsInfinity(v) || v < min || v > max))
        {
            warnings.Add($"studio.json の {name} が範囲外のため無視しました: {v}");
            return null;
        }
        return value;
    }

    private static void CheckText(List<string> errors, string name, string? value, bool allowEmpty)
    {
        if (value is null)
        {
            return;
        }
        if (!allowEmpty && string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{name} を空にはできません。");
        }
        else if (value.Length > MaxTextLength || value.Any(char.IsControl))
        {
            errors.Add($"{name} は制御文字を含まない {MaxTextLength} 文字以内にしてください。");
        }
    }
}
