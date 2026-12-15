using System.Text.Json;
using Medoz.AiTuber.Core;
using Medoz.MultiLLMClient;

namespace Medoz.Live.Tests;

public sealed class MemoryContextTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aituber-recall-" + Guid.NewGuid().ToString("N"));
    private SharedMemory Memory(bool viewers = false) => new(Path.Combine(_dir, "memory.json"), policy: new MemoryPolicy
    {
        ViewerMemoryEnabled = viewers, ViewerNotice = "Memory enabled", ViewerDeletionInstructions = "Ask operator",
    });
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
    private static void Approve(SharedMemory memory, string summary, ViewerIdentity? viewer = null)
    {
        var r = memory.Store.AddCandidate(summary, "session1", "event1", MemoryAudience.Live, viewer);
        memory.Store.Review(r.Id, r.Revision, r.Summary, r.Audience, r.Certainty, true);
    }

    [Fact]
    public void GenericRecallIsRelevantBoundedAndNeverWrittenBackToRollingHistory()
    {
        var memory = Memory(); Approve(memory, "nebula telescope milestone");
        var history = new List<ChatMessage> { new("user", "nebula topic") };
        var result = MemoryContext.ForTurn(memory, history, [new("display-name", "nebula topic")]);
        Assert.Contains("nebula telescope milestone", result.Single().Content);
        Assert.DoesNotContain("milestone", history.Single().Content);
        Assert.DoesNotContain("milestone", MemoryContext.ForTurn(memory, [new("user", "cooking")], [new("display-name", "cooking")]).Single().Content);
    }

    [Fact]
    public void ViewerRecallRequiresSingleExactProviderIdentityAndRemovesEarlierTurns()
    {
        var memory = Memory(true); Approve(memory, "nebula Alice preference", new("twitch", "12345"));
        var history = new List<ChatMessage> { new("user", "previous private prompt"), new("assistant", "previous viewer answer"), new("user", "nebula") };
        var alice = new Comment("same-name", "nebula") { Source = "twitch", ViewerId = "12345" };
        var bob = alice with { ViewerId = "67890" };
        var correct = MemoryContext.ForTurn(memory, history, [alice]);
        Assert.Single(correct); Assert.Contains("Alice preference", correct[0].Content);
        Assert.DoesNotContain("previous", correct[0].Content);
        foreach (var comments in new IReadOnlyList<Comment>[] { [bob], [alice, bob], [alice with { ViewerId = null }], [alice with { Source = "manual" }], [] })
        {
            var result = MemoryContext.ForTurn(memory, history, comments);
            Assert.Single(result); Assert.DoesNotContain("Alice preference", result[0].Content); Assert.DoesNotContain("previous", result[0].Content);
        }
        Assert.Equal(3, history.Count);
        Assert.DoesNotContain("Alice preference", string.Join(" ", history.Select(h => h.Content)));
    }

    [Fact]
    public void DefaultViewerOptOutHasNoNoticeAndEnabledPolicySuppliesBothNoticeAndDeletion()
    {
        Assert.Null(MemoryContext.ViewerNotice(Memory()));
        string notice = MemoryContext.ViewerNotice(Memory(true))!;
        Assert.Contains("Memory enabled", notice); Assert.Contains("Ask operator", notice);
    }

    [Fact]
    public void ProviderStableIdIsMetadataAndNeverSerializedWithPublicComment()
    {
        Assert.True(TwitchCommentSource.TryParseComment("@display-name=Same;user-id=12345;id=message1 :login!login@host PRIVMSG #channel :nebula", out var comment));
        Assert.Equal("12345", comment.ViewerId);
        Assert.Equal("Same", comment.Author);
        string json = JsonSerializer.Serialize(comment);
        Assert.DoesNotContain("12345", json); Assert.DoesNotContain("ViewerId", json);
        Assert.True(TwitchCommentSource.TryParseComment("@display-name=Same :login!login@host PRIVMSG #channel :nebula", out var noIdentity));
        Assert.Null(noIdentity.ViewerId);
    }
}
