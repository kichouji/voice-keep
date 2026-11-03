namespace VoiceKeep.Core;

/// <summary>Conservative hysteresis with 224 ms look-behind and 320 ms hangover at 16 kHz.</summary>
public sealed class SpeechProtection
{
    private readonly Queue<(float[] Pcm, bool Speech)> frames = new();
    private readonly SilenceTrimmer trimmer;
    private bool speaking;
    private int hangover;

    public SpeechProtection(SilenceTrimmer trimmer) => this.trimmer = trimmer;

    public void Push(float[] frame, float probability)
    {
        if (!float.IsFinite(probability)) throw new ArgumentOutOfRangeException(nameof(probability));
        bool detected = probability >= (speaking ? .35f : .5f);
        if (detected)
        {
            // Retrospectively protect pending audio at speech onset.
            if (!speaking)
            {
                while (frames.TryDequeue(out var prior)) trimmer.Push(prior.Pcm, true);
            }
            speaking = true;
            hangover = 10;
        }
        else if (hangover > 0) hangover--;
        else speaking = false;
        frames.Enqueue((frame, speaking));
        if (frames.Count > 7)
        {
            var ready = frames.Dequeue();
            trimmer.Push(ready.Pcm, ready.Speech);
        }
    }

    public void Complete()
    {
        while (frames.TryDequeue(out var frame)) trimmer.Push(frame.Pcm, frame.Speech);
        trimmer.Complete();
    }

    public void FlushSegment()
    {
        while (frames.TryDequeue(out var frame)) trimmer.Push(frame.Pcm, frame.Speech);
        trimmer.FlushSegment();
        speaking = false;
        hangover = 0;
    }
}
