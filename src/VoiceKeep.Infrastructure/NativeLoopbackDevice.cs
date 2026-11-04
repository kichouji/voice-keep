using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceKeep.Core;

namespace VoiceKeep.Infrastructure;

internal sealed class NativeLoopbackDeviceProvider(Action<string, string> log) : ILoopbackDeviceProvider
{
    public NativeLoopbackDeviceProvider() : this((_, _) => { }) { }
    private readonly MMDeviceEnumerator enumerator = new();
    public ILoopbackDevice OpenDefault(Action<float[]> emit) =>
        new NativeLoopbackDevice(enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia), emit, log);
    public string? GetDefaultId()
    {
        try { using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); return device.ID; }
        catch (COMException) { return null; }
    }
    public void Dispose() => enumerator.Dispose();
}

internal sealed class NativeLoopbackDevice : ILoopbackDevice
{
    private readonly MMDevice device;
    private AudioClient client = null!;
    private AudioCaptureClient capture = null!;
    private readonly WaveFormat format;
    private readonly PcmConverter converter;
    private readonly CapturePacketTimeline timeline;
    private long origin, lastPacketAt;
    private bool receivedPacket, started, completed;
    public string Id => device.ID;
    public string Name => device.FriendlyName;
    public bool IsActive => device.State == DeviceState.Active;

    public NativeLoopbackDevice(MMDevice device, Action<float[]> emit, Action<string, string> log)
    {
        this.device = device;
        try
        {
            client = device.AudioClient;
            format = client.MixFormat;
            converter = new PcmConverter(format, pcm => { if (!pcm.IsEmpty) emit(pcm.ToArray()); });
            timeline = new CapturePacketTimeline(format.SampleRate);
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 1_000_000, 0, format, Guid.Empty);
            capture = client.AudioCaptureClient;
            log("DeviceFormat", $"SampleRate={format.SampleRate}; Channels={format.Channels}; Bits={format.BitsPerSample}; Encoding={format.Encoding}; BufferFrames={client.BufferSize}");
        }
        catch { client?.Dispose(); device.Dispose(); throw; }
    }

    public void Start()
    {
        origin = lastPacketAt = Now100ns();
        client.Start();
        started = true;
    }

    public void Pump()
    {
        if (!IsActive) throw new DeviceUnavailableException("音声出力デバイスが切断されました。");
        Drain();
        long now = Now100ns();
        if (now - lastPacketAt > 2_500_000)
        {
            long horizon = (long)((now - origin - 2_500_000) * (double)format.SampleRate / 10_000_000);
            Silence(timeline.FillUntil(Math.Max(0, horizon)));
        }
    }

    private void Drain()
    {
        while (capture.GetNextPacketSize() > 0)
        {
            var pointer = capture.GetBuffer(out int frames, out var flags, out long devicePosition, out long qpc);
            long start;
            byte[] bytes;
            bool silent;
            try
            {
                if ((flags & AudioClientBufferFlags.TimestampError) != 0)
                    throw new InvalidDataException("音声パケットの時刻を取得できませんでした。");
                if (receivedPacket && (flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
                    throw new DeviceUnavailableException($"音声データの不連続を検出したため取得を再初期化します。 Flags=0x{(int)flags:X}; Frames={frames}; DevicePosition={devicePosition}");
                receivedPacket = true;
                start = (long)Math.Round((qpc - origin) * (double)format.SampleRate / 10_000_000);
                if (Math.Abs(start - (Now100ns() - origin) * (double)format.SampleRate / 10_000_000) > format.SampleRate * 2)
                    throw new InvalidDataException("音声パケットの時刻が実経過時間と一致しません。");
                silent = (flags & AudioClientBufferFlags.Silent) != 0;
                bytes = silent ? Array.Empty<byte>() : new byte[frames * format.BlockAlign];
                if (!silent) Marshal.Copy(pointer, bytes, 0, bytes.Length);
            }
            finally { capture.ReleaseBuffer(frames); }
            var placement = timeline.Place(devicePosition, start, frames);
            Silence(placement.Silence);
            if (placement.Count > 0)
                converter.Push(silent ? ReadOnlySpan<byte>.Empty : bytes.AsSpan(placement.Skip * format.BlockAlign), placement.Count, silent);
            lastPacketAt = Now100ns();
        }
    }

    private void Silence(long frames)
    {
        while (frames > 0)
        {
            int n = (int)Math.Min(frames, format.SampleRate / 10);
            converter.Push(ReadOnlySpan<byte>.Empty, n, true);
            frames -= n;
        }
    }

    public void Complete(bool fillToNow)
    {
        if (completed) return;
        completed = true;
        try
        {
            if (started)
            {
                Drain();
                if (fillToNow)
                {
                    long end = (long)((Now100ns() - origin) * (double)format.SampleRate / 10_000_000);
                    Silence(timeline.FillUntil(end));
                }
            }
        }
        finally
        {
            try { if (started) client.Stop(); }
            finally { converter.Complete(); }
        }
    }

    public void Dispose() { capture.Dispose(); client.Dispose(); device.Dispose(); }
    private static long Now100ns() => (long)(Stopwatch.GetTimestamp() * (10_000_000d / Stopwatch.Frequency));
}
