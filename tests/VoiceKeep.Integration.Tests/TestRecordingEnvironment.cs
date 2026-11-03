using VoiceKeep.Infrastructure;

namespace VoiceKeep.Integration.Tests;

internal static class TestRecordingEnvironment
{
    public static RecordingEnvironment Create() => new()
    {
        AvailableBytes = _ => long.MaxValue,
        PreventSleep = () => new ActionLease(() => { }),
        Log = (_, _, _) => { }
    };
}

internal sealed class ActionLease(Action release) : IDisposable
{
    private int disposed;
    public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) release(); }
}

internal sealed class ManualClock : TimeProvider
{
    private long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref ticks);
    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 11, 3, 0, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());
    public void Advance(TimeSpan duration) => Interlocked.Add(ref ticks, duration.Ticks);
}
