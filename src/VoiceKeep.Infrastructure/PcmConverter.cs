using System.Buffers.Binary;
using NAudio.Dsp;
using NAudio.Wave;
using VoiceKeep.Core;

namespace VoiceKeep.Infrastructure;

public sealed class PcmConverter
{
    private readonly WaveFormat format;
    private readonly bool isFloat;
    private readonly WdlResampler resampler = new();
    private readonly PcmSink sink;
    private long inputSamples, outputSamples;

    public PcmConverter(WaveFormat format, PcmSink sink)
    {
        this.format = format;
        this.sink = sink;
        var encoding = format.Encoding;
        if (format is WaveFormatExtensible ext)
        {
            if (ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71")) encoding = WaveFormatEncoding.IeeeFloat;
            else if (ext.SubFormat == new Guid("00000001-0000-0010-8000-00aa00389b71")) encoding = WaveFormatEncoding.Pcm;
        }
        isFloat = encoding == WaveFormatEncoding.IeeeFloat;
        if (!(isFloat && format.BitsPerSample == 32) && !(encoding == WaveFormatEncoding.Pcm && format.BitsPerSample is 16 or 24 or 32))
            throw new NotSupportedException($"未対応の音声形式です: {format}");
        if (format.Channels is < 1 or > 32) throw new NotSupportedException("未対応のチャンネル数です。");
        resampler.SetMode(true, 2, false);
        resampler.SetFeedMode(true);
        resampler.SetRates(format.SampleRate, 16000);
    }

    public void Push(ReadOnlySpan<byte> bytes, int frames, bool silent)
    {
        if (frames == 0) return;
        var mono = new float[frames];
        if (!silent)
        {
            int stride = format.BitsPerSample / 8;
            if (bytes.Length < frames * format.BlockAlign) throw new InvalidDataException("音声パケットが短すぎます。");
            for (int i = 0; i < frames; i++)
            {
                double sum = 0;
                for (int c = 0; c < format.Channels; c++)
                {
                    var value = bytes.Slice(i * format.BlockAlign + c * stride, stride);
                    float sample = isFloat ? BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(value)) :
                        stride switch
                        {
                            2 => BinaryPrimitives.ReadInt16LittleEndian(value) / 32768f,
                            3 => ((value[0] | value[1] << 8 | value[2] << 16) << 8 >> 8) / 8388608f,
                            _ => BinaryPrimitives.ReadInt32LittleEndian(value) / 2147483648f
                        };
                    if (!float.IsFinite(sample)) sample = 0;
                    sum += sample;
                }
                mono[i] = (float)Math.Clamp(sum / format.Channels, -1, 1);
            }
        }
        inputSamples += frames;
        if (format.SampleRate == 16000) { sink(mono); outputSamples += frames; return; }
        int wanted = resampler.ResamplePrepare(frames, 1, out float[] input, out int offset);
        if (wanted != frames) throw new InvalidOperationException("リサンプラーの入力長が一致しません。");
        mono.CopyTo(input, offset);
        // Bound each pull by the cumulative rational sample count. Pulling all available
        // data lets WDL step beyond a chunk boundary and loses the inter-chunk phase.
        int available = checked((int)(inputSamples * 16000 / format.SampleRate - outputSamples));
        var output = new float[available];
        int produced = resampler.ResampleOut(output, 0, frames, output.Length, 1);
        outputSamples += produced;
        sink(output.AsSpan(0, produced));
    }

    public void Complete()
    {
        if (format.SampleRate == 16000) return;
        int remaining = checked((int)(inputSamples * 16000 / format.SampleRate - outputSamples));
        if (remaining <= 0) return;
        resampler.ResamplePrepare(256, 1, out _, out _);
        var output = new float[remaining];
        int produced = resampler.ResampleOut(output, 0, 0, output.Length, 1);
        sink(output.AsSpan(0, Math.Min(produced, remaining)));
        // Filter tail is bounded; preserve duration if the resampler retains a final fractional sample.
        if (produced < remaining) sink(new float[remaining - produced]);
    }
}
