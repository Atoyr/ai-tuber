using System.Globalization;
using Medoz.AiTuber.Core;
using Medoz.AiTuber.Core.Evaluation;
using Medoz.Live;
using Medoz.Live.Evaluation;
using Medoz.Studio.Settings;

namespace Medoz.Studio.Observability;

/// <summary>
/// Studio のセッション (配信・統合) に付ける観測 (TODO.md 第5段階「運用状態の可視化」)。
/// 実行中の観測値はメモリ上で常に計算し、記録ファイルは <c>SESSION_RECORD=1</c> のときだけ
/// <c>data/&lt;slug&gt;/sessions/</c> に書く (保存方針を決めてから有効にする運用のため既定は無効)。
/// </summary>
public static class StudioObservation
{
    public static SessionObservation Create(string mode, ActivityRuntime runtime, EffectiveSettings effective,
                                            string speechMode, string source, Action<LiveEvent> emit,
                                            params string[] modeFiles)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["commentBatchSec"] = effective.CommentBatchSec.ToString(CultureInfo.InvariantCulture),
            ["freetalkAfterSec"] = effective.FreetalkAfterSec.ToString(CultureInfo.InvariantCulture),
            ["freetalkEnabled"] = effective.FreetalkEnabled ? "true" : "false",
            ["speakerId"] = effective.SpeakerId.ToString(CultureInfo.InvariantCulture),
            ["historyTurns"] = runtime.Config.HistoryTurns.ToString(CultureInfo.InvariantCulture),
            ["streaming"] = runtime.Config.UseStreaming ? "true" : "false",
        };
        if (mode is "unified" or "commentary")
        {
            settings["captureIntervalSec"] = effective.CaptureIntervalSec.ToString(CultureInfo.InvariantCulture);
            settings["commentaryMaxTokens"] = runtime.Config.CommentaryMaxTokens.ToString(CultureInfo.InvariantCulture);
        }
        string model = string.IsNullOrWhiteSpace(effective.LlmModel) ? runtime.Config.LlmModel : effective.LlmModel;
        var header = SessionObservation.CreateHeader(mode, "studio", runtime.Package,
                                                     runtime.Config with { LlmProvider = effective.LlmProvider }, model,
                                                     speechMode, source, settings, modeFiles);
        string? path = SessionObservation.RecordingEnabledFromEnvironment()
            ? SessionObservation.DefaultRecordPath(runtime.Config.DataDir, header)
            : null;
        var observation = new SessionObservation(header, path);
        if (observation.RecordError is { } error)
        {
            emit(new SessionNotice(DateTimeOffset.Now, "warn", $"評価用の記録を開始できませんでした (配信は続行): {error}"));
        }
        else if (path is not null)
        {
            emit(new SessionNotice(DateTimeOffset.Now, "info",
                $"評価用の記録を保存します: {Path.GetFileName(path)} (視聴者の名前・本文は記録しません。保持 {SessionObservation.RetentionDaysFromEnvironment()} 日)"));
        }
        return observation;
    }

    /// <summary>/api/status 用の要約 (視聴者情報・本文・パスを含めない)。</summary>
    public static object? Summary(SessionObservation? observation)
    {
        if (observation is null)
        {
            return null;
        }
        SessionMetrics m = observation.Metrics();
        return new
        {
            sessionId = observation.Header.SessionId,
            mode = observation.Header.Mode,
            recording = observation.RecordPath is not null && observation.RecordError is null,
            recordFile = observation.RecordPath is { } p ? Path.GetFileName(p) : null,
            recordError = observation.RecordError,
            durationSec = m.DurationSec,
            droppedEvents = m.DroppedEvents,
            firstSpeechSec = m.FirstSpeechSec,
            latencyBasis = m.LatencyBasis,
            latencyP50Sec = m.ResponseLatency.P50,
            latencyP95Sec = m.ResponseLatency.P95,
            latencyCount = m.ResponseLatency.Count,
            longestSilenceSec = m.LongestSilenceSec,
            silences = m.Silences.Count,
            turns = m.Turns,
            turnsByStatus = m.TurnsByStatus,
            repetitions = m.Repetitions.Count,
            moderationRejects = m.ModerationRejects,
            moderationReasons = m.ModerationReasons,
            timeouts = m.Timeouts,
            failures = m.Failures,
            warnings = m.Warnings,
            errors = m.Errors,
            commentsPicked = m.CommentsPicked,
            commentsDiscarded = m.CommentsDiscarded,
            lastIncident = m.Incidents.Count > 0 ? m.Incidents[^1] : null,
        };
    }
}
