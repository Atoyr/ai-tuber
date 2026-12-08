using Medoz.AiTuber.Core;
using Medoz.MultiLLMClient;

namespace Medoz.Live;

public static class MemoryContext
{
    /// <summary>Attach recall to a temporary request only, never to rolling history. Viewer facts cannot
    /// leak into later turns or another viewer's batch; ambiguous/multiple identities get generic recall.</summary>
    public static List<ChatMessage> ForTurn(SharedMemory memory, IReadOnlyList<ChatMessage> history, IReadOnlyList<Comment> comments)
    {
        var request = history.ToList();
        if (request.Count == 0) return request;
        if (memory.Store.Policy.ViewerMemoryEnabled) request = [request[^1]];
        if (comments.Count == 0) return request;
        ViewerIdentity? viewer = comments.Count == 1 && comments[0].Source is "twitch" or "youtube" && comments[0].ViewerId is { Length: > 0 } id
            ? new ViewerIdentity(comments[0].Source!, id) : null;
        // Viewer recall gets an isolated request: an assistant can repeat recalled private facts in its answer,
        // so prior assistant turns must not be forwarded when viewer memory is enabled.
        if (memory.Store.Policy.ViewerMemoryEnabled) request = [request[^1]];
        string context = memory.Store.RecallPrompt(new MemoryRecall(string.Join(" ", comments.Select(c => c.Message)), MemoryAudience.Live, viewer));
        if (context.Length > 0) request[^1] = request[^1] with { Content = request[^1].Content + context };
        return request;
    }

    public static string? ViewerNotice(SharedMemory memory) => memory.Store.Policy.ViewerMemoryEnabled
        ? memory.Store.Policy.ViewerNotice + " 削除: " + memory.Store.Policy.ViewerDeletionInstructions : null;
}
