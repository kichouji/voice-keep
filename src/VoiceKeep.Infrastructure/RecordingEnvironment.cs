using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("VoiceKeep.Integration.Tests")]
[assembly: InternalsVisibleTo("VoiceKeep.Smoke")]

namespace VoiceKeep.Infrastructure;

internal sealed record RecordingPolicy
{
    public TimeSpan MaximumDuration { get; init; } = TimeSpan.FromMinutes(120);
    public long MinimumFreeBytes { get; init; } = 64L * 1024 * 1024;
    public TimeSpan CapacityCheckInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MonitorInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public int QueueCapacity { get; init; } = 128;
}

internal sealed record RecordingEnvironment
{
    public RecordingPolicy Policy { get; init; } = new();
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public Func<string, long> AvailableBytes { get; init; } = WindowsRecordingGuards.AvailableBytes;
    public Func<IDisposable> PreventSleep { get; init; } = () => new WindowsRecordingGuards.SleepRequest();
    public Func<string, VoiceKeep.Core.IPcmAudioWriter> CreateWriter { get; init; } = path => new OggOpusWriter(path);
    public Func<VoiceKeep.Core.IVoiceActivityDetector> CreateVad { get; init; } = () => new SileroVad();
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    public Action<Guid, string, string> Log { get; init; } = LocalRecordingLog.Write;
}
