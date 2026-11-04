using VoiceKeep.Core;
using Xunit;

namespace VoiceKeep.Core.Tests;

public class SilenceTrimmerTests
{
    [Theory]
    [InlineData(10, 10)]
    [InlineData(20, 20)]
    [InlineData(29.99, 29.99)]
    [InlineData(30, 1)]
    [InlineData(30.01, 1)]
    [InlineData(60, 1)]
    [InlineData(600, 1)]
    public void KeepsShortSilenceAndCutsLongSilence(double seconds, double expected)
    {
        long written = 0;
        var trimmer = new SilenceTrimmer(16000, s => written += s.Length);
        trimmer.Push(new float[] { -1 }, true);
        int remaining = (int)(seconds * 16000);
        var frame = new float[512];
        while (remaining > 0)
        {
            int n = Math.Min(remaining, frame.Length);
            trimmer.Push(frame.AsSpan(0, n), false);
            remaining -= n;
        }
        trimmer.Complete();
        trimmer.Complete();
        Assert.Equal(1 + (long)(expected * 16000), written);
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
        trimmer.Push(new float[20000], false);
        trimmer.Push(new float[100], true);
        trimmer.Push(new float[20000], false);
        trimmer.Complete();
        Assert.Equal(40101, written);
        Assert.Equal(0, trimmer.CutSamples);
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
        var pause = Enumerable.Range(0, 20000).Select(i => (float)i).ToArray();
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
