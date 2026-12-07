using Medoz.AiTuber.Core.Evaluation;

namespace Medoz.GameCommentary.Tests;

public sealed class CommentaryRecordTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "commentary-record-" + Guid.NewGuid().ToString("N"));
    private static SessionRecordHeader Header => new() { Mode = "commentary", PersonaSlug = "test", PersonaName = "test" };
    public CommentaryRecordTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void CliRecordRoundTripsPlaybackTimingAndPartialFailureWithoutSecrets()
    {
        var header = Header;
        string path = Path.Combine(_dir, SessionRecordFile.FileNameFor(header));
        using (var o = new CommentaryObservation(header, path, new LogRedactor(["fixture-secret"])))
        {
            o.State("Running", header.StartedAt);
            o.TurnStarted("a", header.StartedAt.AddSeconds(1));
            o.PlaybackStarted("a", header.StartedAt.AddSeconds(3), "fixture-secret safe words");
            o.PlaybackEnded("a", header.StartedAt.AddSeconds(4), "failed");
            o.TurnCompleted("a", header.StartedAt.AddSeconds(4), "partial", "fixture-secret safe words", "device failed", "failure");
            o.State("Stopped", header.StartedAt.AddSeconds(5));
            var metrics = o.Metrics();
            Assert.Equal(2, metrics.ResponseLatency.P50);
            Assert.Equal(1, metrics.Failures);
            Assert.Equal(3, metrics.FirstSpeechSec);
        }
        var record = SessionRecordFile.Read(path);
        Assert.Equal("commentary", record.Header.Mode);
        Assert.Equal(1, SessionMetricsCalculator.Compute(record).TurnsByStatus["partial"]);
        Assert.DoesNotContain("fixture-secret", File.ReadAllText(path));
    }

    [Fact]
    public void UnobservedTurnsProduceNoSpeechTimingAndDefaultHasNoFile()
    {
        var h = Header;
        using var o = new CommentaryObservation(h);
        o.TurnStarted("a", h.StartedAt);
        o.TurnCompleted("a", h.StartedAt.AddSeconds(1), "unobserved", null, null, null);
        var m = o.Metrics();
        Assert.Null(m.FirstSpeechSec);
        Assert.Equal(0, m.ResponseLatency.Count);
        Assert.Equal(1, m.TurnsByStatus["unobserved"]);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void RecordingFailurePreservesExistingFileAndReportsOnlyErrorType()
    {
        string path = Path.Combine(_dir, "existing.jsonl");
        File.WriteAllText(path, "user contents");
        using var o = new CommentaryObservation(Header, path);
        Assert.NotNull(o.RecordError);
        Assert.DoesNotContain(_dir, o.RecordError!);
        o.TurnStarted("a", DateTimeOffset.Now);
        o.TurnCompleted("a", DateTimeOffset.Now, "failed", null, null, "failure");
        Assert.Equal(1, o.Metrics().Failures);
        Assert.Equal("user contents", File.ReadAllText(path));
    }

    [Fact]
    public void ObservationWindowIsBoundedAndClosedObserverIgnoresLateEvents()
    {
        var h = Header;
        var o = new CommentaryObservation(h);
        for (int i = 0; i < CommentaryObservation.MaxEvents + 2; i++) o.TurnStarted(i.ToString(), h.StartedAt);
        Assert.Equal(2, o.Metrics().DroppedEvents);
        o.Dispose();
        o.TurnCompleted("late", h.StartedAt, "spoken", "late", null, null);
        Assert.Equal(0, o.Metrics().Turns);
    }
}
