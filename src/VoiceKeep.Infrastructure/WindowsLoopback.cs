using VoiceKeep.Core;

namespace VoiceKeep.Infrastructure;

public sealed class WindowsLoopback : IAudioCapture
{
    private readonly Action<string, string> log;
    public WindowsLoopback() : this((_, _) => { }) { }
    internal WindowsLoopback(Action<string, string> log) => this.log = log;

    // Only called by an explicit recording operation. No microphone endpoint is opened.
    public void Run(Action<CaptureBlock> emit, Action<string> ready, CancellationToken cancellation)
    {
        using var provider = new NativeLoopbackDeviceProvider(log);
        var coordinator = new DeviceCaptureCoordinator(provider, TimeProvider.System,
            milliseconds => cancellation.WaitHandle.WaitOne(milliseconds), log);
        coordinator.Run(emit, ready, cancellation);
    }
}
