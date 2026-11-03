using System.Buffers.Binary;
using NAudio.Wave;
using VoiceKeep.Core;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public class CaptureWaveformTests
{
    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void JitteredPacketTimestampsProduceTheSameWaveformAsContinuousInput(int rate)
    {
        int count = rate * 2, packetSize = rate / 100;
        var bytes = new byte[count * 4];
        for (int i = 0; i < count; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), .4f * (float)Math.Sin(2 * Math.PI * 1700 * i / rate));

        var expected = new List<float>();
        var reference = new PcmConverter(WaveFormat.CreateIeeeFloatWaveFormat(rate, 1), s => expected.AddRange(s.ToArray()));
        reference.Push(bytes, count, false);
        reference.Complete();

        var actual = new List<float>();
        var converter = new PcmConverter(WaveFormat.CreateIeeeFloatWaveFormat(rate, 1), s => actual.AddRange(s.ToArray()));
        var timeline = new CapturePacketTimeline(rate);
        for (int i = 0; i < count / packetSize; i++)
        {
            int offset = i * packetSize;
            int jitter = i == 0 ? 0 : (i % 2 == 0 ? -24 : 24);
            var (silence, skip, keep) = timeline.Place(offset, offset + jitter, packetSize);
            if (silence > 0) converter.Push(ReadOnlySpan<byte>.Empty, checked((int)silence), true);
            if (keep > 0) converter.Push(bytes.AsSpan((offset + skip) * 4, keep * 4), keep, false);
        }
        converter.Complete();
        Assert.Equal(expected.Count, actual.Count);
        double rms = Math.Sqrt(expected.Zip(actual, (a, b) => Math.Pow(a - b, 2)).Average());
        Assert.True(rms < 1e-5, $"Packet timestamp jitter altered the audio: RMS={rms:G6}");
    }
}
