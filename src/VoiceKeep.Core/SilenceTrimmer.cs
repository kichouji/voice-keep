namespace VoiceKeep.Core;

public delegate void PcmSink(ReadOnlySpan<float> samples);

/// <summary>Single-consumer, bounded-memory silence trimming on the PCM sample timeline.</summary>
public sealed class SilenceTrimmer
{
    private readonly PcmSink sink;
    private readonly float[] pending;
    private readonly float[] tail;
    private readonly float[] leadingTail;
    private int pendingCount, tailPosition;
    private int leadingCount, leadingPosition;
    private bool extended, completed, leadingSegmentBoundary;
    public bool HasSpeech { get; private set; }
    public long InputSamples { get; private set; }
    public long OutputSamples { get; private set; }
    public long CutSamples => InputSamples - OutputSamples -
        (!HasSpeech ? leadingCount : extended ? tail.Length : pendingCount);

    public SilenceTrimmer(int sampleRate, PcmSink sink, int silenceThresholdSeconds = SilenceThreshold.DefaultSeconds)
    {
        if (sampleRate <= 0 || sampleRate % 2 != 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        SilenceThreshold.Validate(silenceThresholdSeconds);
        this.sink = sink;
        pending = new float[checked(sampleRate * silenceThresholdSeconds)];
        tail = new float[sampleRate / 2];
        leadingTail = new float[sampleRate];
    }

    public void Push(ReadOnlySpan<float> samples, bool isSpeech)
    {
        if (completed) throw new InvalidOperationException("Already finalized.");
        if (samples.IsEmpty) return;
        // Never carry pre-roll from an old device into the first audio of a new segment.
        // If no more audio arrives, Complete still preserves the last acquired second.
        if (leadingSegmentBoundary)
        {
            leadingCount = leadingPosition = 0;
            leadingSegmentBoundary = false;
        }
        InputSamples += samples.Length;
        if (isSpeech)
        {
            FlushSilence();
            HasSpeech = true;
            Write(samples);
            return;
        }
        if (!HasSpeech)
        {
            BufferLeadingSilence(samples);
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
        if (!HasSpeech)
        {
            leadingSegmentBoundary = true;
            return;
        }
        FlushSilence();
    }

    private void BufferLeadingSilence(ReadOnlySpan<float> samples)
    {
        if (samples.Length >= leadingTail.Length)
        {
            samples[^leadingTail.Length..].CopyTo(leadingTail);
            leadingCount = leadingTail.Length;
            leadingPosition = 0;
            return;
        }
        int first = Math.Min(samples.Length, leadingTail.Length - leadingPosition);
        samples[..first].CopyTo(leadingTail.AsSpan(leadingPosition));
        samples[first..].CopyTo(leadingTail);
        leadingPosition = (leadingPosition + samples.Length) % leadingTail.Length;
        leadingCount = Math.Min(leadingTail.Length, leadingCount + samples.Length);
    }

    private void FlushSilence()
    {
        if (!HasSpeech)
        {
            if (leadingCount == leadingTail.Length)
            {
                Write(leadingTail.AsSpan(leadingPosition));
                Write(leadingTail.AsSpan(0, leadingPosition));
            }
            else Write(leadingTail.AsSpan(0, leadingCount));
            leadingCount = leadingPosition = 0;
            return;
        }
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
