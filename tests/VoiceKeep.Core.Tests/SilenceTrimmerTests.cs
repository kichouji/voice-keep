using VoiceKeep.Core;
using Xunit;

namespace VoiceKeep.Core.Tests;

public class SilenceTrimmerTests
{
    [Theory]
    [InlineData(5, 79999, 79999)]
    [InlineData(5, 80000, 16000)]
    [InlineData(5, 80001, 16000)]
    [InlineData(10, 159999, 159999)]
    [InlineData(10, 160000, 16000)]
    [InlineData(10, 160001, 16000)]
    [InlineData(30, 160000, 160000)]
    [InlineData(30, 320000, 320000)]
    [InlineData(30, 479999, 479999)]
    [InlineData(30, 480000, 16000)]
    [InlineData(30, 480001, 16000)]
    [InlineData(30, 960000, 16000)]
    [InlineData(30, 9600000, 16000)]
    public void KeepsShortSilenceAndCutsLongSilence(int threshold, int remaining, int expectedSamples)
    {
        long written = 0;
        var trimmer = new SilenceTrimmer(16000, s => written += s.Length, threshold);
        trimmer.Push(new float[] { -1 }, true);
        var frame = new float[512];
        while (remaining > 0)
        {
            int n = Math.Min(remaining, frame.Length);
            trimmer.Push(frame.AsSpan(0, n), false);
            remaining -= n;
        }
        trimmer.Complete();
        trimmer.Complete();
        Assert.Equal(1 + expectedSamples, written);
        Assert.Equal(trimmer.InputSamples - written, trimmer.CutSamples);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(37)]
    [InlineData(512)]
    [InlineData(40000)]
    public void RetainsExactHeadAndTailAcrossArbitraryInputSplits(int blockSize)
    {
        var result = new List<float>();
        var trimmer = new SilenceTrimmer(1000, s => result.AddRange(s.ToArray()));
        var silence = Enumerable.Range(0, 60037).Select(i => (float)i).ToArray();
        trimmer.Push(new float[] { -1, -2 }, true);
        for (int offset = 0; offset < silence.Length; offset += blockSize)
            trimmer.Push(silence.AsSpan(offset, Math.Min(blockSize, silence.Length - offset)), false);
        trimmer.Push(new float[] { -3 }, true);
        trimmer.Complete();
        var expected = new float[] { -1, -2 }.Concat(silence.Take(500))
            .Concat(silence.TakeLast(500)).Append(-3);
        Assert.Equal(expected, result);
        Assert.Throws<InvalidOperationException>(() => trimmer.Push(new float[1], true));
    }

    [Fact]
    public void ShortPausesDoNotAccumulateAcrossSpeech()
    {
        int written = 0;
        var trimmer = new SilenceTrimmer(1000, s => written += s.Length);
        trimmer.Push(new float[] { -1 }, true);
        trimmer.Push(new float[4000], false);
        trimmer.Push(new float[100], true);
        trimmer.Push(new float[4000], false);
        trimmer.Complete();
        Assert.Equal(8101, written);
        Assert.Equal(0, trimmer.CutSamples);
    }

    [Fact]
    public void DefaultCutsAtFiveSeconds()
    {
        var trimmer = new SilenceTrimmer(1000, _ => { });
        trimmer.Push(new float[] { -1 }, true);
        trimmer.Push(new float[5000], false);
        trimmer.Complete();
        Assert.Equal(4000, trimmer.CutSamples);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(999)]
    [InlineData(1000)]
    [InlineData(1001)]
    [InlineData(10000)]
    [InlineData(29999)]
    [InlineData(30000)]
    [InlineData(60037)]
    public void LeadingSilenceKeepsOnlyTheLastSecondBeforeSpeechOrStop(int length)
    {
        foreach (int split in new[] { 1, 37, 512, 40000 })
        foreach (bool speech in new[] { false, true })
        {
            var output = new List<float>();
            var trim = new SilenceTrimmer(1000, s => output.AddRange(s.ToArray()));
            var input = Enumerable.Range(0, length).Select(i => (float)i).ToArray();
            for (int offset = 0; offset < input.Length; offset += split)
            {
                trim.Push(input.AsSpan(offset, Math.Min(split, input.Length - offset)), false);
                Assert.Equal(Math.Max(0, trim.InputSamples - 1000), trim.CutSamples);
                Assert.Empty(output);
            }
            // Empty speech input must not disable leading trimming or claim speech.
            trim.Push(ReadOnlySpan<float>.Empty, true);
            Assert.False(trim.HasSpeech);
            if (speech) trim.Push(new float[] { -1 }, true);
            trim.Complete();
            trim.Complete();
            var expected = input.TakeLast(1000);
            if (speech) expected = expected.Append(-1);
            Assert.Equal(expected, output);
            Assert.Equal(speech, trim.HasSpeech);
            Assert.Equal(trim.InputSamples - output.Count, trim.CutSamples);
        }
    }

    [Fact]
    public void SegmentBoundaryDoesNotRestartLeadingTrimmingAfterSpeech()
    {
        var output = new List<float>();
        var trim = new SilenceTrimmer(1000, s => output.AddRange(s.ToArray()));
        trim.Push(new float[] { -1 }, true);
        trim.FlushSegment();
        var pause = Enumerable.Range(0, 4000).Select(i => (float)i).ToArray();
        trim.Push(pause, false);
        trim.Complete();
        Assert.Equal(new float[] { -1 }.Concat(pause), output);
        Assert.Equal(0, trim.CutSamples);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LeadingSegmentsDoNotJoinAudioAcrossUnavailablePeriods(bool nextSegmentHasAudio)
    {
        var output = new List<float>();
        var trim = new SilenceTrimmer(1000, s => output.AddRange(s.ToArray()));
        var first = Enumerable.Range(0, 2000).Select(i => (float)i).ToArray();
        trim.Push(first, false);
        trim.FlushSegment();
        trim.FlushSegment();
        trim.Push(ReadOnlySpan<float>.Empty, false);
        if (nextSegmentHasAudio)
        {
            trim.Push(new float[] { -2, -3 }, false);
            trim.Push(new float[] { -1 }, true);
        }
        trim.Complete();
        Assert.Equal(nextSegmentHasAudio ? new float[] { -2, -3, -1 } : first.TakeLast(1000), output);
        Assert.Equal(trim.InputSamples - output.Count, trim.CutSamples);
    }
}
