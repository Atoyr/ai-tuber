using Medoz.MultiLLMClient;

namespace Medoz.AiTuber.Core;

/// <summary>
/// CLI / Studio 共通の活動開始時スナップショット。
/// 呼び出し側の明示設定を解決してから Load し、同じ人格・モード・審査・保存先を使う。
/// </summary>
public sealed class ActivityRuntime
{
    public AppConfig Config { get; }
    public PersonaPackage Package { get; }
    public string ModeFile { get; }

    private ActivityRuntime(AppConfig config, PersonaPackage package, string modeFile)
    {
        Config = config.ApplyPersona(package.Manifest);
        Package = package;
        ModeFile = modeFile;
    }

    public static ActivityRuntime Load(AppConfig config, string modeFile, Action<string>? onWarning = null)
        => new(config, PersonaPackage.Load(config.PersonaDir, modeFile, onWarning), modeFile);

    public IChatClient CreateChatClient(string? model = null)
        => LLMClientFactory.CreateChatClient(Config.LlmProvider, Config.LlmApiKey, model ?? Config.LlmModel);

    public Persona CreatePersona(IChatClient client, string? knowledgeName = null)
        => new(client, Package, ModeFile, knowledgeName);

    public ModerationFilter CreateFilter() => new(Config.BannedWords);

    public SharedMemory CreateMemory()
    {
        var memory = new SharedMemory(Config.MemoryPathFor(Package.Manifest.Slug), Config.RecentTweetsKeep,
            Package.Manifest.Slug, Config.Memory, CreateFilter());
        return memory;
    }
}
