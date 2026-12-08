using Medoz.AiTuber.Core;
using Medoz.GameCommentary;
using Medoz.MultiLLMClient;

namespace Medoz.GameCommentary.Tests;

/// <summary>実況ループの期限・用途別審査 (第1段階)。</summary>
public class CommentaryLoopSafetyTests : IDisposable
{
    private readonly string _dir;

    public CommentaryLoopSafetyTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "gamecommentary-safe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "persona.json"),
            """{ "schemaVersion": 1, "name": "ぽとふ", "slug": "potofu", "voice": { "speakerId": 3, "emotionStyles": {} } }""");
        File.WriteAllText(Path.Combine(_dir, "character.md"), "あなたはぽとふです。");
        File.WriteAllText(Path.Combine(_dir, "game_system.md"), "実況モードの指示。");
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private Persona MakePersona(IChatClient client) => new(client, PersonaPackage.Load(_dir), "game_system.md");

    [Fact]
    public async Task 生成が期限を超えたら発話せずnullを返しループは続けられる()
    {
        var logs = new List<string>();
        var speaker = new FakeSpeaker();
        var loop = new CommentaryLoop(new FakeWindowCapture(), MakePersona(new HangingChatClient()),
            new ModerationFilter(Array.Empty<string>()), speaker, log: logs.Add,
            generationTimeout: TimeSpan.FromMilliseconds(100));

        string? result = await loop.RunOnceAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(result);
        Assert.Empty(speaker.Spoken);
        Assert.Contains(logs, m => m.StartsWith("[error]") && m.Contains("期限"));
    }

    [Fact]
    public async Task 停止要求のキャンセルは例外として伝わる()
    {
        var loop = new CommentaryLoop(new FakeWindowCapture(), MakePersona(new HangingChatClient()),
            new ModerationFilter(Array.Empty<string>()), new FakeSpeaker(), log: _ => { });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.RunOnceAsync(cts.Token));
    }

    [Fact]
    public async Task 発話が期限を超えても実況ループは止まらない()
    {
        var logs = new List<string>();
        var loop = new CommentaryLoop(new FakeWindowCapture(), MakePersona(new FakeChatClient("敵だ!")),
            new ModerationFilter(Array.Empty<string>()), new HangingSpeaker(), log: logs.Add,
            speakTimeout: TimeSpan.FromMilliseconds(100));

        string? result = await loop.RunOnceAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("敵だ!", result);
        Assert.Contains(logs, m => m.Contains("発話が期限"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("電話は 090-1234-5678")]
    public async Task 空や個人情報を含む実況は発話しない(string reply)
    {
        var logs = new List<string>();
        var speaker = new FakeSpeaker();
        var loop = new CommentaryLoop(new FakeWindowCapture(), MakePersona(new FakeChatClient(reply)),
            new ModerationFilter(Array.Empty<string>()), speaker, log: logs.Add, onSpeaking: _ => { });

        Assert.Null(await loop.RunOnceAsync());
        Assert.Empty(speaker.Spoken);
        Assert.Empty(loop.History);
        Assert.Contains(logs, m => m.StartsWith("[skip]"));
    }

    [Fact]
    public void 実況依頼は画面内の文字を参照データとして扱うよう明記する()
    {
        Assert.Contains("参照データ", CommentaryMessages.CommentaryRequest);
    }

    private sealed class HangingChatClient : IChatClient
    {
        public async Task<string> GenerateWithImageAsync(string system, ImageContent image, string text,
                                                         int maxTokens = 150, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        }

        public Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages, int maxTokens = 300,
                                          CancellationToken ct = default) => throw new NotSupportedException();
        public IAsyncEnumerable<string> GenerateStreamAsync(string system, IReadOnlyList<ChatMessage> messages,
                                                            int maxTokens = 300, CancellationToken ct = default)
            => throw new NotSupportedException();
        public void SetModel(string model) { }
        public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetModelsAsync() => Task.FromResult<IEnumerable<string>>(Array.Empty<string>());
    }

    private sealed class HangingSpeaker : ISpeaker
    {
        public Task SpeakAsync(string text, CancellationToken ct = default) => Task.Delay(Timeout.Infinite, ct);
    }
}
