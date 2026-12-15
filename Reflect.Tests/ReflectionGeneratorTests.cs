using Medoz.AiTuber.Core;
using Medoz.Reflect;

namespace Medoz.Reflect.Tests;

public class ReflectionGeneratorTests : IDisposable
{
    private readonly string _promptDir;
    private readonly string _memoryPath;
    private static readonly DateTime Now = new(2026, 7, 15, 12, 0, 0);
    private static readonly string[] BannedWords = { "死ね", "殺す", "http://", "@" };

    public ReflectionGeneratorTests()
    {
        _promptDir = Path.Combine(Path.GetTempPath(), "reflect-prompts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_promptDir);
        File.WriteAllText(Path.Combine(_promptDir, "persona.json"),
            """{ "schemaVersion": 1, "name": "サンプル", "slug": "sample", "voice": { "speakerId": 3, "emotionStyles": {} } }""");
        File.WriteAllText(Path.Combine(_promptDir, "character.md"), "## 性格の核\nあなたはサンプルです。");
        File.WriteAllText(Path.Combine(_promptDir, "reflect_system.md"), "振り返りモードの指示。");
        _memoryPath = Path.Combine(_promptDir, "memory.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_promptDir))
        {
            Directory.Delete(_promptDir, recursive: true);
        }
    }

    private ReflectionGenerator CreateGenerator(FakeChatClient client)
    {
        var package = PersonaPackage.Load(_promptDir);
        var persona = new Persona(client, package, "reflect_system.md");
        var filter = new ModerationFilter(BannedWords);
        var memory = new SharedMemory(_memoryPath);
        return new ReflectionGenerator(persona, filter, memory, package.CharacterPrompt);
    }

    private static string Json(string add) =>
        $"{{\"observations\": [\"気づき\"], \"proposals\": [{{\"section\": \"性格の核\", \"add\": \"{add}\", \"reason\": \"根拠\"}}]}}";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProposalsTargetSoul_UseSelectedSnapshot_AndNeverModifyPersona(bool legacyOnly)
    {
        string legacy = File.ReadAllText(Path.Combine(_promptDir, "character.md"));
        if (!legacyOnly) { File.WriteAllText(Path.Combine(_promptDir, "soul.md"), "canonical personality"); }
        var filesBefore = Directory.GetFiles(_promptDir).ToDictionary(p => p, File.ReadAllBytes);
        var package = PersonaPackage.Load(_promptDir, "reflect_system.md", _ => { });
        var client = new FakeChatClient(Json("よく笑う"));
        var generator = new ReflectionGenerator(new Persona(client, package, "reflect_system.md"),
            new ModerationFilter(BannedWords), new SharedMemory(_memoryPath), package.SoulPrompt);

        var result = await generator.GenerateAsync(Now);

        Assert.NotNull(result);
        string context = client.LastMessages![0].Content;
        Assert.Contains("soul.md", context);
        Assert.DoesNotContain(legacyOnly ? legacy : "canonical personality", context);
        Assert.Contains(legacyOnly ? legacy : "canonical personality", client.LastSystem!);
        if (!legacyOnly) Assert.Empty(result!.Proposals);
        if (!legacyOnly) { Assert.DoesNotContain(legacy, context); }
        string markdown = ReflectionMessages.RenderMarkdown(result!, package.Manifest.Name, Now);
        Assert.Contains("手で soul.md に反映", markdown);
        Assert.Contains("soul.md を書き換えません", markdown);
        Assert.Equal(filesBefore.Keys.OrderBy(p => p), Directory.GetFiles(_promptDir)
            .Where(p => p != _memoryPath + ".lock" && p != Path.ChangeExtension(_memoryPath, ".sqlite3")).OrderBy(p => p));
        foreach (var (path, bytes) in filesBefore) { Assert.Equal(bytes, File.ReadAllBytes(path)); }
    }

    [Fact]
    public async Task TopicRecallReachesGeneratorWithoutViewerOrPrivateHistory()
    {
        var client = new FakeChatClient(Json("よく笑う"));
        var package = PersonaPackage.Load(_promptDir);
        var persona = new Persona(client, package, "reflect_system.md");
        var memory = new SharedMemory(_memoryPath, policy: new MemoryPolicy { ViewerMemoryEnabled = true, ViewerNotice = "yes", ViewerDeletionInstructions = "ask" });
        var store = memory.Store;
        void Add(string summary, MemoryAudience audience, ViewerIdentity? viewer = null)
        {
            var r = store.AddCandidate(summary, "s", "e", audience, viewer);
            store.Review(r.Id, r.Revision, r.Summary, audience, r.Certainty, true);
        }
        Add("nebula telescope milestone", MemoryAudience.Reflect);
        Add("nebula private operator", MemoryAudience.Operator);
        Add("nebula secret viewer", MemoryAudience.Live, new("twitch", "12345"));
        memory.AddStreamNote("tomatoes gardening harvest");
        var generator = new ReflectionGenerator(persona, new ModerationFilter(BannedWords), memory, package.SoulPrompt, topic: "nebula");
        Assert.NotNull(await generator.GenerateAsync(Now));
        string context = client.LastMessages![0].Content;
        Assert.Contains("telescope milestone", context);
        Assert.DoesNotContain("private operator", context);
        Assert.DoesNotContain("secret viewer", context);
        Assert.DoesNotContain("tomatoes", context);
    }

    [Fact]
    public async Task GenerateAsync_ReturnsResult_OnFirstSuccess()
    {
        var client = new FakeChatClient(Json("よく笑う"));
        var generator = CreateGenerator(client);

        ReflectionResult? result = await generator.GenerateAsync(Now);

        Assert.NotNull(result);
        Assert.Equal("よく笑う", result!.Proposals[0].Add);
        Assert.Equal(1, client.CallCount);
    }

    [Fact]
    public async Task GenerateAsync_AllowsEmptyProposals()
    {
        var client = new FakeChatClient("{\"observations\": [], \"proposals\": []}");
        var generator = CreateGenerator(client);

        ReflectionResult? result = await generator.GenerateAsync(Now);

        Assert.NotNull(result);
        Assert.Empty(result!.Proposals);
        Assert.Equal(1, client.CallCount); // 空提案は再生成しない(正当な「今回は無し」)
    }

    [Fact]
    public async Task GenerateAsync_Retries_WhenParseFails()
    {
        var client = new FakeChatClient("これはJSONじゃない", Json("2回目で成功"));
        var generator = CreateGenerator(client);

        ReflectionResult? result = await generator.GenerateAsync(Now);

        Assert.NotNull(result);
        Assert.Equal("2回目で成功", result!.Proposals[0].Add);
        Assert.Equal(2, client.CallCount);
    }

    [Fact]
    public async Task GenerateAsync_Retries_WhenProposalContainsBannedWord()
    {
        // "@" は禁止ワード。提案が character.md に入ると危ないので弾いて再生成
        var client = new FakeChatClient(Json("@メンションを多用する"), Json("安全な追記"));
        var generator = CreateGenerator(client);

        ReflectionResult? result = await generator.GenerateAsync(Now);

        Assert.NotNull(result);
        Assert.Equal("安全な追記", result!.Proposals[0].Add);
        Assert.Equal(2, client.CallCount);
    }

    [Fact]
    public async Task GenerateAsync_ReturnsNull_AfterThreeFailures()
    {
        var client = new FakeChatClient("ダメ1", "ダメ2", "ダメ3", Json("使われない"));
        var generator = CreateGenerator(client);

        ReflectionResult? result = await generator.GenerateAsync(Now);

        Assert.Null(result);
        Assert.Equal(3, client.CallCount);
    }
}
