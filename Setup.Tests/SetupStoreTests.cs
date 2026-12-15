using Medoz.Setup.Services;

namespace Medoz.Setup.Tests;

public class SetupStoreTests
{
    [Fact]
    public void UpdatingOneTokenDoesNotWriteUnchangedVoiceOrLegacySettings()
    {
        var original = new SetupSettings { SpeakerId = 8, XConsumerSecret = "existing" };
        var next = new SetupSettings { SpeakerId = 8, XConsumerSecret = "existing", XAccessToken = "changed" };
        var writes = new Dictionary<string, string?>();
        var report = SetupStore.Save(next, new(false, false, true, false, true), original, writes.Add);
        Assert.False(report.HasErrors);
        Assert.Equal("X_ACCESS_TOKEN", Assert.Single(writes).Key);
        Assert.Equal("changed", writes["X_ACCESS_TOKEN"]);
    }

    [Fact]
    public void ClearingSpeakerAndTokenOnlyRemovesExplicitOverrides()
    {
        var original = new SetupSettings { SpeakerId = 8, XAccessToken = "old" };
        var writes = new Dictionary<string, string?>();
        var report = SetupStore.Save(new(), new(false, false, true, false, true), original, writes.Add);
        Assert.False(report.HasErrors);
        Assert.Equal(2, writes.Count);
        Assert.Null(writes["VOICEVOX_SPEAKER_ID"]);
        Assert.Null(writes["X_ACCESS_TOKEN"]);
    }
}
