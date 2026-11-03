namespace VoiceKeep.Core;

/// <summary>Determines gaps and overlaps on an integer source-sample timeline.</summary>
public sealed class SampleTimeline
{
    public long Position { get; private set; }

    public (long Silence, int Skip, int Count) Place(long start, int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        long gap = Math.Max(0, start - Position);
        int skip = (int)Math.Min(count, Math.Max(0, Position - start));
        int keep = count - skip;
        Position = Math.Max(Position, start + count);
        return (gap, skip, keep);
    }

    public long FillUntil(long end)
    {
        long gap = Math.Max(0, end - Position);
        Position += gap;
        return gap;
    }
}
