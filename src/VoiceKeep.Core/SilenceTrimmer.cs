namespace VoiceKeep.Core;

public delegate void PcmSink(ReadOnlySpan<float> samples);

/// <summary>Single-consumer, bounded-memory silence trimming on the PCM sample timeline.</summary>
public sealed class SilenceTrimmer
{
    private readonly PcmSink sink;
    private readonly float[] pending;
    private readonly float[] tail;
    private int pendingCount, tailPosition;
    private bool extended, completed;
    public long InputSamples { get; private set; }
    public long OutputSamples { get; private set; }
    public long CutSamples => InputSamples - OutputSamples - (extended ? tail.Length : pendingCount);

    public SilenceTrimmer(int sampleRate, PcmSink sink)
    {
        if (sampleRate <= 0 || sampleRate % 2 != 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        this.sink = sink;
        pending = new float[checked(sampleRate * 30)];
        tail = new float[sampleRate / 2];
    }

    public void Push(ReadOnlySpan<float> samples, bool isSpeech)
    {
        if (completed) throw new InvalidOperationException("Already finalized.");
        InputSamples += samples.Length;
        if (isSpeech)
        {
            FlushSilence();
            Write(samples);
            return;
        }
        while (!samples.IsEmpty)
        {
            if (!extended)
            {
                int count = Math.Min(samples.Length, pending.Length - pendingCount);
                samples[..count].CopyTo(pending.AsSpan(pendingCount));
                samples = samples[count..];
                pendingCount += count;
                if (pendingCount == pending.Length)
                {
                    Write(pending.AsSpan(0, tail.Length));
                    pending.AsSpan(pending.Length - tail.Length).CopyTo(tail);
                    pendingCount = 0;
                    tailPosition = 0;
                    extended = true;
                }
            }
            else
            {
                int count = Math.Min(samples.Length, tail.Length - tailPosition);
                samples[..count].CopyTo(tail.AsSpan(tailPosition));
                tailPosition = (tailPosition + count) % tail.Length;
                samples = samples[count..];
            }
        }
    }

    public void Complete()
    {
        if (completed) return;
        FlushSilence();
        completed = true;
    }

    public void FlushSegment()
    {
        if (completed) throw new InvalidOperationException("Already finalized.");
        FlushSilence();
    }

    private void FlushSilence()
    {
        if (extended)
        {
            Write(tail.AsSpan(tailPosition));
            Write(tail.AsSpan(0, tailPosition));
        }
        else Write(pending.AsSpan(0, pendingCount));
        extended = false;
        pendingCount = 0;
        tailPosition = 0;
    }

    private void Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return;
        sink(samples);
        OutputSamples += samples.Length;
    }
}
