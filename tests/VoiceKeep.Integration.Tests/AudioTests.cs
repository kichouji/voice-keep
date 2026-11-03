using Concentus;
using Concentus.Oggfile;
using Concentus.Structs;
using System.Buffers.Binary;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public class AudioTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16000)]
    [InlineData(32513)]
    [InlineData(16000 * 18)]
    [InlineData(16000 * 26)]
    [InlineData(16000 * 65)]
    public void WritesDecodableOggWithFinalGranule(int sampleCount)
    {
        string path = Path.Combine(Path.GetTempPath(), $"voicekeep-test-{Guid.NewGuid():N}.opus");
        try
        {
            var samples = Enumerable.Range(0, sampleCount).Select(i => .15f * (float)Math.Sin(i * 2 * Math.PI * 440 / 16000)).ToArray();
            using (var writer = new OggOpusWriter(path))
            {
                for (int offset = 0; offset < sampleCount; offset += 512)
                    writer.Write(samples.AsSpan(offset, Math.Min(512, sampleCount - offset)));
            }
            Assert.Equal("OggS", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(path), 0, 4));
            AssertContainer(File.ReadAllBytes(path), sampleCount);
            using var file = File.OpenRead(path);
            var reader = new OpusOggReadStream(OpusCodecFactory.CreateDecoder(16000, 1), file);
            int decoded = 0;
            double energy = 0;
            while (reader.HasNextPacket)
            {
                var pcm = reader.DecodeNextPacket();
                if (pcm is null) break;
                decoded += pcm.Length;
                energy += pcm.Sum(s => (double)s * s);
            }
            Assert.True(string.IsNullOrEmpty(reader.LastError), reader.LastError);
            Assert.InRange(decoded, sampleCount, sampleCount + 1600);
            if (sampleCount >= 16000) Assert.True(energy > 100000);
            reader.Close();
        }
        finally { File.Delete(path); }
    }

    private static void AssertContainer(byte[] data, int inputSamples)
    {
        int offset = 0, sequence = 0, preSkip = 0;
        long decoded48k = 0, lastGranule = 0;
        bool ended = false;
        while (offset < data.Length)
        {
            Assert.False(ended, "Data after EOS");
            Assert.Equal("OggS", System.Text.Encoding.ASCII.GetString(data, offset, 4));
            int segments = data[offset + 26], payloadSize = 0;
            for (int i = 0; i < segments; i++) payloadSize += data[offset + 27 + i];
            int length = 27 + segments + payloadSize;
            var page = data.AsSpan(offset, length).ToArray();
            Assert.Equal((uint)sequence, BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(18)));
            uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(22));
            page.AsSpan(22, 4).Clear();
            uint crc = 0;
            foreach (byte value in page)
            {
                crc ^= (uint)value << 24;
                for (int bit = 0; bit < 8; bit++) crc = (crc << 1) ^ ((crc & 0x80000000) == 0 ? 0u : 0x04c11db7u);
            }
            Assert.Equal(checksum, crc);
            int payload = offset + 27 + segments;
            long granule = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset + 6));
            if (sequence == 0)
            {
                Assert.Equal("OpusHead", System.Text.Encoding.ASCII.GetString(data, payload, 8));
                preSkip = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(payload + 10));
                Assert.True(preSkip > 0);
            }
            else if (sequence >= 2)
            {
                int packetBytes = 0;
                for (int i = 0; i < segments; i++)
                {
                    int size = data[offset + 27 + i];
                    packetBytes += size;
                    if (size == 255) continue;
                    Assert.True(packetBytes > 0, "Zero-length Opus packet");
                    decoded48k += OpusPacketInfo.GetNumSamples(data.AsSpan(payload, packetBytes), 48000);
                    payload += packetBytes;
                    packetBytes = 0;
                }
                Assert.Equal(0, packetBytes);
                ended = (data[offset + 5] & 4) != 0;
                Assert.InRange(granule, lastGranule, decoded48k);
                if (!ended) Assert.Equal(decoded48k, granule);
            }
            lastGranule = granule;
            offset += length;
            sequence++;
        }
        Assert.True(ended, "Missing EOS on the final audio page");
        Assert.Equal(inputSamples * 3L, lastGranule - preSkip);
    }

    [Fact]
    public void ModelRunsOfflineAndResetIsDeterministic()
    {
        using var vad = new SileroVad();
        var silence = new float[512];
        float first = vad.Predict(silence);
        Assert.InRange(first, 0, .5f);
        for (int i = 0; i < 32; i++) Assert.InRange(vad.Predict(silence), 0, .5f);
        vad.Reset();
        Assert.Equal(first, vad.Predict(silence));
    }
}
