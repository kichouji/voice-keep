using VoiceKeep.Core;
using Xunit;

namespace VoiceKeep.Core.Tests;

public class SampleTimelineTests
{
    [Fact]
    public void FillsGapsWithoutDuplicatingLatePackets()
    {
        var timeline = new SampleTimeline();
        Assert.Equal((100L, 0, 100), timeline.Place(100, 100));
        Assert.Equal(100, timeline.FillUntil(300));
        Assert.Equal((0L, 50, 50), timeline.Place(250, 100));
        Assert.Equal((0L, 100, 0), timeline.Place(200, 100));
        Assert.Equal(350, timeline.Position);
        Assert.Equal(0, timeline.FillUntil(200));
    }

    [Fact]
    public void ClipsAudioBeforeSessionStart()
    {
        var timeline = new SampleTimeline();
        Assert.Equal((0L, 20, 80), timeline.Place(-20, 100));
        Assert.Equal(80, timeline.Position);
    }
}
