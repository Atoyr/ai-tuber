using Medoz.AiTuber.Core;

namespace Medoz.Studio.Settings;

/// <summary>Studio の明示設定を共通の活動開始処理に渡す。設定ストアは開始時に1度だけ読む。</summary>
public sealed record StudioActivityRuntime(ActivityRuntime Runtime, EffectiveSettings Effective)
{
    public static StudioActivityRuntime Load(AppConfig config, StudioSettingsData studio,
                                            string modeFile, Action<string>? onWarning = null)
    {
        // personaDir/provider を先に選び、その人格の設定を適用してから UI の明示値を重ねる。
        config = config with
        {
            PersonaDir = studio.PersonaDir ?? config.PersonaDir,
            LlmProvider = studio.LlmProvider ?? config.LlmProvider,
        };
        var runtime = ActivityRuntime.Load(config, modeFile, onWarning);
        return new(runtime, SettingsMerger.Merge(runtime.Config, studio));
    }
}