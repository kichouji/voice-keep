using VoiceKeep.Core;
using Xunit;

namespace VoiceKeep.Core.Tests;

public class SpeechProtectionTests
{
    [Fact]
    public void ProtectsSpeechOnsetAndHangoverBetweenLongPauses()
    {
        long written = 0;
        var trim = new SilenceTrimmer(16000, s => written += s.Length);
        var guard = new SpeechProtection(trim);
        for (int i = 0; i < 1000; i++) guard.Push(new float[512], .01f);
        guard.Push(new float[512], .9f);
        for (int i = 0; i < 1000; i++) guard.Push(new float[512], .01f);
        guard.Complete();
        // Two shortened pauses, seven pre-roll frames, one speech frame, ten hangover frames.
        Assert.Equal(32000 + 18 * 512, written);
        Assert.Equal(2001L * 512 - written, trim.CutSamples);
    }

    [Fact]
    public void HysteresisRetainsUncertainSpeechAndFlushesFinalShortFrame()
    {
        var result = new List<float>();
        var trim = new SilenceTrimmer(16000, s => result.AddRange(s.ToArray()));
        var guard = new SpeechProtection(trim);
        guard.Push(Enumerable.Repeat(.1f, 512).ToArray(), .7f);
        for (int i = 0; i < 20; i++) guard.Push(Enumerable.Repeat(.2f, 512).ToArray(), .4f);
        guard.Push(new float[] { .3f }, .01f);
        guard.Complete();
        Assert.Equal(21 * 512 + 1, result.Count);
        Assert.Equal(.3f, result[^1]);
        Assert.Equal(0, trim.CutSamples);
    }
}
