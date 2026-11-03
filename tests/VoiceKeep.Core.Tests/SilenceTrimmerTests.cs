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
        Assert.Equal((long)(expected * 16000), written);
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
        trimmer.Push(new float[20000], false);
        trimmer.Push(new float[100], true);
        trimmer.Push(new float[20000], false);
        trimmer.Complete();
        Assert.Equal(40100, written);
        Assert.Equal(0, trimmer.CutSamples);
    }
}
