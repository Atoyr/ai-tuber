using Xunit;
using Medoz.Studio.Settings;

namespace Medoz.Studio.Tests;

/// <summary>設定値の検証と、壊れた studio.json を黙って上書きしないこと。</summary>
public class StudioSettingsValidationTests : IDisposable
{
    private readonly string _dir;
    private string JsonPath => Path.Combine(_dir, "studio.json");

    public StudioSettingsValidationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "studio-validate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void 範囲内の値は通る()
    {
        var patch = new SettingsPatch
        {
            Immediate = new ImmediatePatch
            {
                CommentBatchSec = 4, FreetalkAfterSec = 45, SpeakerId = 3,
                CaptureIntervalSec = 12, CommentaryAfterSpeechSec = 0, CommentaryTimingMode = "afterSpeech",
            },
            NextSession = new NextSessionPatch
            {
                Source = "Twitch", Target = "", OutputDevice = "CABLE Input",
                LlmProvider = "claude", LlmModel = "claude-sonnet-4-6",
            },
        };

        Assert.Empty(StudioSettingsValidator.Validate(patch));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1000.0)]
    public void 範囲外や非数の秒数は拒否する(double value)
    {
        var errors = StudioSettingsValidator.Validate(new SettingsPatch
        {
            Immediate = new ImmediatePatch { CommentBatchSec = value },
        });

        Assert.Single(errors);
        Assert.Contains("commentBatchSec", errors[0]);
    }

    [Fact]
    public void 不正な文字列設定をまとめて報告する()
    {
        var errors = StudioSettingsValidator.Validate(new SettingsPatch
        {
            Immediate = new ImmediatePatch { SpeakerId = -1, CommentaryTimingMode = "random" },
            NextSession = new NextSessionPatch
            {
                Source = "niconico",
                OutputDevice = " ",
                LlmProvider = "unknown",
                LlmModel = "model; rm -rf /",
                Target = new string('x', 500),
                PersonaDir = Path.Combine(_dir, "does-not-exist"),
            },
        });

        Assert.Equal(8, errors.Count);
    }

    [Fact]
    public void personaDirは有効な人格パッケージのみ()
    {
        string persona = Path.Combine(_dir, "persona");
        Directory.CreateDirectory(persona);
        Assert.NotNull(StudioSettingsValidator.ValidatePersonaDir(persona)); // persona.json 無し
        File.WriteAllText(Path.Combine(persona, "persona.json"), "{}");
        Assert.NotNull(StudioSettingsValidator.ValidatePersonaDir(persona)); // manifest 不正
        File.WriteAllText(Path.Combine(persona, "persona.json"),
            """{"schemaVersion":1,"name":"sample","slug":"sample","voice":{"speakerId":3,"emotionStyles":{}}}""");
        Assert.Contains("soul.md", StudioSettingsValidator.ValidatePersonaDir(persona));
        File.WriteAllText(Path.Combine(persona, "soul.md"), "canonical personality");
        Assert.Null(StudioSettingsValidator.ValidatePersonaDir(persona));
        File.Move(Path.Combine(persona, "soul.md"), Path.Combine(persona, "character.md"));
        Assert.Null(StudioSettingsValidator.ValidatePersonaDir(persona)); // v1 互換
        Assert.NotNull(StudioSettingsValidator.ValidatePersonaDir("bad\u0001dir"));
    }

    [Fact]
    public void 壊れたstudio_jsonは保存前に退避し黙って上書きしない()
    {
        File.WriteAllText(JsonPath, "{ broken json");
        var store = new StudioSettingsStore(JsonPath);

        Assert.NotNull(store.LoadError);
        Assert.Equal("{ broken json", File.ReadAllText(JsonPath)); // 読み込んだだけでは書き換えない

        store.Update(d => d.SpeakerId = 8);

        Assert.NotNull(store.CorruptBackupPath);
        Assert.Equal("{ broken json", File.ReadAllText(store.CorruptBackupPath!));
        Assert.Contains("\"speakerId\": 8", File.ReadAllText(JsonPath));
    }

    [Fact]
    public void 読み込んだ範囲外の値は無視して警告する()
    {
        File.WriteAllText(JsonPath, """{ "commentBatchSec": 0, "speakerId": 2, "llmProvider": "evil", "freetalkAfterSec": 60 }""");

        var store = new StudioSettingsStore(JsonPath);
        var data = store.Current();

        Assert.Null(store.LoadError);
        Assert.Null(data.CommentBatchSec);
        Assert.Null(data.LlmProvider);
        Assert.Equal(2, data.SpeakerId);
        Assert.Equal(60, data.FreetalkAfterSec);
        Assert.Equal(2, store.LoadWarnings.Count);
    }

    [Fact]
    public void 保存は一時ファイルを残さない()
    {
        var store = new StudioSettingsStore(JsonPath);
        store.Update(d => d.SpeakerId = 1);
        store.Update(d => d.SpeakerId = 2);

        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Equal(2, new StudioSettingsStore(JsonPath).Current().SpeakerId);
    }
}
