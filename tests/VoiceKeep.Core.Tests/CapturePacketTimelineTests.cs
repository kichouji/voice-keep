using VoiceKeep.Core;
using Xunit;

namespace VoiceKeep.Core.Tests;

public class CapturePacketTimelineTests
{
    [Fact]
    public void ClockJitterCannotInsertSilenceOrRemoveContinuousSamples()
    {
        var timeline = new CapturePacketTimeline(48000);
        const int packetSize = 480;
        for (int i = 0; i < 3000; i++)
        {
            long position = i * packetSize;
            // Alternate clock jitter for a 30-second recording; even multiple milliseconds
            // must not break samples the device reports as continuous.
            long clock = position + (i == 0 ? 0 : (i % 2 == 0 ? -192 : 192));
            Assert.Equal((0L, 0, packetSize), timeline.Place(position, clock, packetSize));
        }
        Assert.Equal(30 * 48000, timeline.Position);
    }

    [Fact]
    public void LongTermClockDriftDoesNotBreakContinuousAudio()
    {
        var timeline = new CapturePacketTimeline(48000);
        for (int i = 0; i < 720000; i++)
        {
            long position = i * 480L;
            long clock = (long)(position * 1.0001); // 100 ppm over 120 minutes.
            Assert.Equal((0L, 0, 480), timeline.Place(position, clock, 480));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResumesAfterPacketFreeSilenceWithoutDuplicatingSynthesizedAudio(bool deviceClockAdvanced)
    {
        var timeline = new CapturePacketTimeline(48000);
        Assert.Equal((0L, 0, 480), timeline.Place(1000, 0, 480));
        Assert.Equal(47520, timeline.FillUntil(48000));
        long devicePosition = deviceClockAdvanced ? 97000 : 1480;
        Assert.Equal((48000L, 0, 480), timeline.Place(devicePosition, 96000, 480));
        Assert.Equal((0L, 0, 480), timeline.Place(devicePosition + 480, 96481, 480));
        Assert.Equal(96960, timeline.Position);
    }

    [Fact]
    public void PreservesPacketOverlapHandlingAndSessionStartClipping()
    {
        var timeline = new CapturePacketTimeline(48000);
        Assert.Equal((0L, 20, 460), timeline.Place(1000, -20, 480));
        Assert.Equal((0L, 480, 0), timeline.Place(1000, -19, 480));
        Assert.Equal((0L, 0, 480), timeline.Place(1480, 461, 480));
    }
}
