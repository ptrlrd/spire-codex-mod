using SpireCodex.Replay;
using Xunit;

namespace SpireCodex.Tests;

// A stand-in with the shape of Cairn Playback's CairnPlayback.PlaybackStatus (0.9.10+).
public static class FakePlaybackStatus
{
    public static bool IsReplaying { get; set; }
    public static event Action<string, int, string>? HandedOff;
    public static void HandOff(string path, int last, string reason) => HandedOff?.Invoke(path, last, reason);
}

public static class FakeStatusWithoutEvent
{
    public static bool IsReplaying => true;
}

public sealed class PlaybackLinkTests
{
    [Fact]
    public void ReadsIsReplayingAndForwardsHandOffs()
    {
        PlaybackLink.Reset();
        (string, int, string)? seen = null;
        Assert.True(PlaybackLink.Bind(typeof(FakePlaybackStatus), (p, i, r) => seen = (p, i, r)));
        FakePlaybackStatus.IsReplaying = true;
        Assert.True(PlaybackLink.IsReplaying(null));
        FakePlaybackStatus.IsReplaying = false;
        Assert.False(PlaybackLink.IsReplaying(null));
        FakePlaybackStatus.HandOff("tapes/X.spgn", 41, "the player took over");
        Assert.Equal(("tapes/X.spgn", 41, "the player took over"), seen);
        PlaybackLink.Reset();
    }

    [Fact]
    public void WithoutTheEventItStillReadsTheStatus()
    {
        PlaybackLink.Reset();
        Assert.True(PlaybackLink.Bind(typeof(FakeStatusWithoutEvent), (_, _, _) => { }));
        Assert.True(PlaybackLink.IsReplaying(null));
        PlaybackLink.Reset();
    }

    [Fact]
    public void ATypeWithoutTheStatusIsNotBound()
    {
        PlaybackLink.Reset();
        Assert.False(PlaybackLink.Bind(typeof(string), null));
        Assert.False(PlaybackLink.Bind(null, null));
        // Cairn Playback is not loaded in the test host: never replaying.
        Assert.False(PlaybackLink.IsReplaying(null));
    }
}
