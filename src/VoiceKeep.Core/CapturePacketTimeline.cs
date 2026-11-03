namespace VoiceKeep.Core;

/// <summary>
/// Uses the device sample position for continuous packets. QPC anchors wall-clock time
/// at the beginning of a stream or after an actual packet-free interval, never per packet.
/// </summary>
public sealed class CapturePacketTimeline
{
    private readonly SampleTimeline timeline = new();
    private long? deviceOffset;
    private bool filledIdleSilence;
    public long Position => timeline.Position;

    public CapturePacketTimeline(int sampleRate)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
    }

    public (long Silence, int Skip, int Count) Place(long devicePosition, long clockPosition, int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (devicePosition < 0) throw new ArgumentOutOfRangeException(nameof(devicePosition));
        if (deviceOffset is null || filledIdleSilence)
            deviceOffset = clockPosition - devicePosition;
        filledIdleSilence = false;
        var result = timeline.Place(devicePosition + deviceOffset.Value, count);
        return result;
    }

    public long FillUntil(long end)
    {
        long added = timeline.FillUntil(end);
        if (added > 0) filledIdleSilence = true;
        return added;
    }
}
