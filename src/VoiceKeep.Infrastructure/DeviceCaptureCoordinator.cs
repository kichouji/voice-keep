using System.ComponentModel;
using System.Runtime.InteropServices;
using VoiceKeep.Core;

namespace VoiceKeep.Infrastructure;

internal interface ILoopbackDevice : IDisposable
{
    string Id { get; }
    string Name { get; }
    bool IsActive { get; }
    void Start();
    void Pump();
    void Complete(bool fillToNow);
}

internal interface ILoopbackDeviceProvider : IDisposable
{
    ILoopbackDevice OpenDefault(Action<float[]> emit);
    string? GetDefaultId();
}

internal sealed class DeviceUnavailableException(string message) : IOException(message);
internal sealed class CaptureQueueFullException() : IOException("音声処理が追いつかないため録音を停止しました。");

internal sealed class DeviceCaptureCoordinator(ILoopbackDeviceProvider provider, TimeProvider clock,
    Action<int> wait, Action<string, string> log)
{
    public void Run(Action<CaptureBlock> emit, Action<string> ready, CancellationToken cancellation)
    {
        ILoopbackDevice? current = null;
        long? recoverySince = null;
        long openedAt = 0, lastCheck = 0;
        bool started = false;
        bool reconnectingReported = false;
        Exception? lastFailure = null;

        void Finish(bool fill)
        {
            if (current is null) return;
            try { current.Complete(fill); }
            catch (Exception ex) { log("DeviceFinalizeWarning", ex.Message); }
            finally { current.Dispose(); current = null; }
        }

        void ReportReconnect()
        {
            if (!started || reconnectingReported) return;
            reconnectingReported = true;
            emit(new CaptureBlock(Array.Empty<float>(), "出力デバイスを切り替えています…", true));
        }

        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                if (recoverySince is not null && clock.GetElapsedTime(recoverySince.Value) >= TimeSpan.FromSeconds(5))
                    throw new IOException("音声出力デバイスを5秒以内に復旧できなかったため、録音を停止しました。", lastFailure);
                try
                {
                    if (current is null)
                    {
                        current = provider.OpenDefault(samples => emit(new CaptureBlock(samples)));
                        // FriendlyName can enumerate the Windows property store. Resolve it once
                        // before Start so display/log metadata cannot consume the capture buffer.
                        string name = current.Name;
                        current.Start();
                        openedAt = lastCheck = clock.GetTimestamp();
                        emit(new CaptureBlock(Array.Empty<float>(), name, true));
                        reconnectingReported = false;
                        if (!started) { ready(name); started = true; }
                        log("DeviceCaptureStarted", name);
                    }
                    if (clock.GetElapsedTime(lastCheck) >= TimeSpan.FromMilliseconds(200))
                    {
                        if (!current.IsActive || provider.GetDefaultId() != current.Id)
                        {
                            recoverySince ??= clock.GetTimestamp();
                            log("DeviceSwitch", "既定の出力デバイスへ切り替えます。");
                            Finish(false);
                            ReportReconnect();
                            continue;
                        }
                        lastCheck = clock.GetTimestamp();
                    }
                    current.Pump();
                    if (clock.GetElapsedTime(openedAt) >= TimeSpan.FromSeconds(1)) recoverySince = null;
                    wait(10);
                }
                catch (Exception ex) when (ex is COMException or Win32Exception or DeviceUnavailableException)
                {
                    recoverySince ??= clock.GetTimestamp();
                    lastFailure = ex;
                    log("DeviceRecovery", $"{ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}");
                    Finish(false);
                    ReportReconnect();
                    wait(50);
                }
            }
            // A normal stop must surface final capture/flush failures instead of silently succeeding.
            if (current is not null) current.Complete(true);
        }
        finally { Finish(false); }
    }
}
