using System.IO;

namespace Medoz.Setup.Services;

/// <summary>
/// 設定の永続化: ユーザー環境変数 への書き込みを行う。
/// ユーザー環境変数は次回以降に起動されたプロセスから見える (現在の PowerShell/CMD セッションからは見えない)。
/// </summary>
public static class SetupStore
{
    private const EnvironmentVariableTarget Target = EnvironmentVariableTarget.User;

    /// <summary>現在の環境変数から可能な限り値を読み込む。</summary>
    public static SetupSettings LoadCurrent()
    {
        var s = new SetupSettings
        {
            YouTubeApiKey = Env("YOUTUBE_API_KEY") ?? "",
            CubismSdkDir = Env("CUBISM_WEB_SDK_DIR") ?? "",
        };

        s.LlmProvider = Env("LLM_PROVIDER") ?? s.LlmProvider;
        s.AnthropicApiKey = Env("ANTHROPIC_API_KEY") ?? "";
        s.ClaudeModel = Env("CLAUDE_MODEL") ?? s.ClaudeModel;
        s.GeminiApiKey = Env("GEMINI_API_KEY") ?? "";
        s.GeminiModel = Env("GEMINI_MODEL") ?? s.GeminiModel;
        s.OpenAIApiKey = Env("OPENAI_API_KEY") ?? "";
        s.OpenAIModel = Env("OPENAI_MODEL") ?? s.OpenAIModel;

        s.PersonaDir = Env("PERSONA_DIR") ?? "";

        s.VoicevoxUrl = Env("VOICEVOX_URL") ?? s.VoicevoxUrl;
        if (int.TryParse(Env("VOICEVOX_SPEAKER_ID"), out int sid)) s.SpeakerId = sid;
        s.OutputDeviceName = Env("VOICEVOX_OUTPUT_DEVICE") ?? s.OutputDeviceName;

        s.VoicevoxExePath = Env("VOICEVOX_EXE_PATH") ?? "";
        s.PurupuruPath = Env("PURUPURU_PATH") ?? "";

        // PostX の旧キーをボット用に自動転記しない
        s.XConsumerKey = Env("X_API_KEY") ?? "";
        s.XConsumerSecret = Env("X_API_SECRET") ?? "";
        s.XAccessToken = Env("X_ACCESS_TOKEN") ?? "";
        s.XAccessTokenSecret = Env("X_ACCESS_SECRET") ?? "";

        return s;
    }

    public sealed record SaveOptions(bool SaveLlm, bool SavePersona, bool SaveVoicevox, bool SaveApps, bool SaveX);

    public sealed record SaveReport(IReadOnlyList<string> Messages, IReadOnlyList<string> Errors)
    {
        public bool HasErrors => Errors.Count > 0;
    }

    /// <summary>選択されたセクションを保存する。</summary>
    public static SaveReport Save(SetupSettings s, SaveOptions opts, SetupSettings? original = null,
                                  Action<string, string?>? write = null)
    {
        write ??= (name, value) => Environment.SetEnvironmentVariable(name, value, Target);

        void SetEnvIfNotEmpty(string name, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) write(name, value);
        }

        void SaveChanged(string name, string? previous, string next)
        {
            if (previous == next || (previous is null && string.IsNullOrWhiteSpace(next))) return;
            write(name, string.IsNullOrWhiteSpace(next) ? null : next);
        }

        var messages = new List<string>();
        var errors = new List<string>();

        try
        {
            if (opts.SaveLlm)
            {
                SaveChanged("YOUTUBE_API_KEY", original?.YouTubeApiKey, s.YouTubeApiKey);
                write("LLM_PROVIDER", s.LlmProvider);
                SetEnvIfNotEmpty("ANTHROPIC_API_KEY", s.AnthropicApiKey);
                write("CLAUDE_MODEL", s.ClaudeModel);
                SetEnvIfNotEmpty("GEMINI_API_KEY", s.GeminiApiKey);
                write("GEMINI_MODEL", s.GeminiModel);
                SetEnvIfNotEmpty("OPENAI_API_KEY", s.OpenAIApiKey);
                write("OPENAI_MODEL", s.OpenAIModel);
                messages.Add("LLM 設定を保存しました (ユーザー環境変数)");
            }

            if (opts.SavePersona)
            {
                SetEnvIfNotEmpty("PERSONA_DIR", s.PersonaDir);
                messages.Add(string.IsNullOrWhiteSpace(s.PersonaDir)
                    ? "PERSONA_DIR は空欄のため変更しませんでした"
                    : "ペルソナ設定を保存しました (ユーザー環境変数)");
            }

            if (opts.SaveVoicevox)
            {
                if (original?.VoicevoxUrl != s.VoicevoxUrl) write("VOICEVOX_URL", s.VoicevoxUrl);
                if (original?.SpeakerId != s.SpeakerId)
                    write("VOICEVOX_SPEAKER_ID", s.SpeakerId?.ToString());
                if (original?.OutputDeviceName != s.OutputDeviceName) write("VOICEVOX_OUTPUT_DEVICE", s.OutputDeviceName);
                messages.Add("VOICEVOX 設定を保存しました (ユーザー環境変数)");
            }

            if (opts.SaveApps)
            {
                SaveChanged("CUBISM_WEB_SDK_DIR", original?.CubismSdkDir, s.CubismSdkDir);
                SetEnvIfNotEmpty("VOICEVOX_EXE_PATH", s.VoicevoxExePath);
                SetEnvIfNotEmpty("PURUPURU_PATH", s.PurupuruPath);
                messages.Add("外部アプリのパスを保存しました (ユーザー環境変数)");
            }

            if (opts.SaveX)
            {
                // PostX is an independent interactive client. Never rewrite its .env or aliases.
                SaveChanged("X_API_KEY", original?.XConsumerKey, s.XConsumerKey);
                SaveChanged("X_API_SECRET", original?.XConsumerSecret, s.XConsumerSecret);
                SaveChanged("X_ACCESS_TOKEN", original?.XAccessToken, s.XAccessToken);
                SaveChanged("X_ACCESS_SECRET", original?.XAccessTokenSecret, s.XAccessTokenSecret);
                messages.Add("X 認証情報を保存しました (ユーザー環境変数)");
            }
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
        }

        return new SaveReport(messages, errors);
    }

    private static string? Env(string name)
    {
        // User → Process → Machine の順で調べる (User が最優先)
        var v = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        if (!string.IsNullOrEmpty(v)) return v;
        v = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Process);
        if (!string.IsNullOrEmpty(v)) return v;
        v = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);
        return string.IsNullOrEmpty(v) ? null : v;
    }

    /// <summary>実行時 CWD から親ディレクトリを辿って .sln があるフォルダを探す。</summary>
    internal static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir is not null)
        {
            if (dir.GetFiles("*.sln").Length > 0) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
