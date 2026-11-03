using System.Buffers.Binary;
using NAudio.Wave;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public class PcmConverterTests
{
    [Theory]
    [InlineData(44100, 441)]
    [InlineData(48000, 480)]
    [InlineData(48000, 997)]
    [InlineData(96000, 997)]
    public void ChunkBoundariesDoNotChangeTheWaveform(int rate, int blockSize)
    {
        int count = rate * 2;
        var bytes = new byte[count * 4];
        for (int i = 0; i < count; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), .4f * (float)Math.Sin(2 * Math.PI * 1700 * i / rate));

        float[] Convert(int chunk)
        {
            var result = new List<float>();
            var converter = new PcmConverter(WaveFormat.CreateIeeeFloatWaveFormat(rate, 1), s => result.AddRange(s.ToArray()));
            for (int offset = 0; offset < count; offset += chunk)
            {
                int n = Math.Min(chunk, count - offset);
                converter.Push(bytes.AsSpan(offset * 4, n * 4), n, false);
            }
            converter.Complete();
            return result.ToArray();
        }

        var reference = Convert(count);
        var streaming = Convert(blockSize);
        double error = reference.Zip(streaming, (a, b) => Math.Pow(a - b, 2)).Average();
        Assert.True(error < 1e-10, $"Chunk-dependent waveform error: RMS={Math.Sqrt(error):G6}");
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(96000)]
    [InlineData(16000)]
    public void ResamplesIncrementalFloatStereoWithoutDurationDrift(int rate)
    {
        var output = new List<float>();
        var converter = new PcmConverter(WaveFormat.CreateIeeeFloatWaveFormat(rate, 2), s => output.AddRange(s.ToArray()));
        int count = rate * 2 + 123;
        var bytes = new byte[count * 8];
        for (int i = 0; i < count; i++)
        {
            float value = .2f * (float)Math.Sin(2 * Math.PI * 440 * i / rate);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8), value);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8 + 4), value);
        }
        for (int offset = 0; offset < count; offset += 997)
        {
            int n = Math.Min(997, count - offset);
            converter.Push(bytes.AsSpan(offset * 8, n * 8), n, false);
        }
        converter.Complete();
        Assert.Equal((long)count * 16000 / rate, output.Count);
        Assert.All(output, s => Assert.True(float.IsFinite(s)));
        Assert.InRange(output.Max(), .15f, .25f);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void ConvertsSignedIntegerStereoAndSilence(int bits)
    {
        var output = new List<float>();
        var converter = new PcmConverter(new WaveFormat(16000, bits, 2), s => output.AddRange(s.ToArray()));
        var bytes = new byte[bits / 8 * 2];
        bytes[bits / 8 - 1] = 0x40; // Left channel = +0.5, right = zero; mono = +0.25.
        converter.Push(bytes, 1, false);
        converter.Push(ReadOnlySpan<byte>.Empty, 5, true);
        converter.Complete();
        Assert.Equal(new float[] { .25f, 0, 0, 0, 0, 0 }, output);
    }
}
