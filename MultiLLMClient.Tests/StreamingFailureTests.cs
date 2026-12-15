using System.Net;
using System.Text;

namespace Medoz.MultiLLMClient.Tests;

public sealed class StreamingFailureTests
{
    [Theory]
    [InlineData("claude", "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"partial\"}}\n\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"private payload\"}}\n", LlmErrorKind.ServerError)]
    [InlineData("claude", "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"partial\"}}\n", LlmErrorKind.Network)]
    [InlineData("gemini", "data: {\"error\":{\"code\":429,\"message\":\"private payload\"}}\n", LlmErrorKind.RateLimited)]
    [InlineData("gemini", "data: {\"candidates\":[{\"finishReason\":\"SAFETY\"}]}\n", LlmErrorKind.InvalidRequest)]
    [InlineData("gemini", "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"partial\"}]}}]}\n", LlmErrorKind.Network)]
    public async Task EmbeddedErrorsAndTruncationFailInsteadOfReturningSuccessfulPartialText(string provider, string sse, LlmErrorKind expected)
    {
        var client = Client(provider, sse);
        var ex = await Assert.ThrowsAsync<LlmProviderException>(async () =>
        {
            await foreach (var _ in client.GenerateStreamAsync("system", [new ChatMessage("user", "hello")])) { }
        });
        Assert.Equal(expected, LlmErrorClassifier.Classify(ex));
        Assert.DoesNotContain("private payload", ex.Message);
    }

    [Theory]
    [InlineData("claude", "data: {\"type\":\"message_stop\"}\n")]
    [InlineData("gemini", "data: {\"candidates\":[{\"finishReason\":\"STOP\"}]}\n")]
    public async Task StreamingUsesOnlyAsynchronousReads(string provider, string sse)
    {
        var client = Client(provider, sse);
        await foreach (var _ in client.GenerateStreamAsync("system", [new ChatMessage("user", "hello")])) { }
    }

    private static IChatClient Client(string provider, string sse)
    {
        var http = new HttpClient(new Handler(sse));
        return provider == "claude" ? new ClaudeClient("fake", "model", http) : new GeminiClient("fake", "model", http);
    }
    private sealed class Handler(string text) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new AsyncOnlyStream(Encoding.UTF8.GetBytes(text))) });
    }
    private sealed class AsyncOnlyStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous stream read is forbidden.");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _inner.ReadAsync(buffer, offset, count, ct);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _inner.ReadAsync(buffer, ct);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
}
