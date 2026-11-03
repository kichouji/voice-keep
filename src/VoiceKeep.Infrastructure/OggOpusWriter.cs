using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;

namespace VoiceKeep.Infrastructure;

public sealed class OggOpusWriter : VoiceKeep.Core.IPcmAudioWriter
{
    private readonly FileStream stream;
    private readonly OpusOggWriteStream writer;
    private readonly int lookahead;
    private bool finished;
    public long SamplesWritten { get; private set; }

    public OggOpusWriter(string path)
    {
        // Managed codec keeps the Opus path independent of native libopus availability.
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
        var encoder = OpusCodecFactory.CreateEncoder(16000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        encoder.Bitrate = 32000;
        lookahead = encoder.Lookahead;
        stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            writer = new OpusOggWriteStream(encoder, stream, leaveOpen: true)
            {
                MaxAudioLengthPerPage = TimeSpan.FromSeconds(1)
            };
        }
        catch { stream.Dispose(); throw; }
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        if (finished) throw new InvalidOperationException("Already finalized.");
        var buffer = samples.ToArray();
        writer.WriteSamples(buffer, 0, buffer.Length);
        SamplesWritten += buffer.Length;
    }

    public void Dispose()
    {
        if (finished) return;
        finished = true;
        try
        {
            // Drain the encoder's delayed audio, then trim padding via the final granule.
            writer.WriteSamples(new short[lookahead], 0, lookahead);
            writer.Finish();
            OggOpusFinalizer.Complete(stream, SamplesWritten, checked(lookahead * 3));
        }
        finally { stream.Dispose(); }
    }
}
