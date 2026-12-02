using System.Threading.Channels;
using System.Diagnostics;
using System.Text.Json;
using VoiceKeep.Core;

namespace VoiceKeep.Infrastructure;

public sealed record RecordingResult(string? FilePath, TimeSpan Elapsed, TimeSpan Saved, TimeSpan Cut, string? Error)
{
    public Guid SessionId { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset EndedAt { get; init; }
    public long FileSize { get; init; }
    public RecordingOutcome Outcome { get; init; }
    public int? ScheduledStopMinutes { get; init; }
    public bool NoSpeechDetected { get; init; }
    public RecordingHistoryEntry ToHistoryEntry() => new(SessionId, StartedAt, EndedAt, Elapsed, Saved, Cut,
        FilePath ?? throw new InvalidOperationException("ファイルが確定していません。"), FileSize, Outcome, Error);
}

/// <summary>One bounded recording pipeline, with an independent time/capacity watchdog.</summary>
public sealed class RecordingSession
{
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string folder;
    private readonly IAudioCapture? captureSource;
    private readonly RecordingEnvironment environment;
    private readonly int silenceThresholdSeconds;
    private readonly Guid sessionId = Guid.NewGuid();
    private BufferedRecordingLog log = null!;
    private string deviceName = "";
    private float level;
    private long cutSamples, startTimestamp, endTimestamp = -1;
    private int captureStarted;
    private readonly object scheduleLock = new();
    private int? scheduledStopMinutes;
    public Task<RecordingResult> Completion { get; private set; } = null!;
    public string DeviceName => Volatile.Read(ref deviceName);
    public Guid SessionId => sessionId;
    public TimeSpan Elapsed => Volatile.Read(ref captureStarted) == 0 ? TimeSpan.Zero : environment.Clock.GetElapsedTime(
        Interlocked.Read(ref startTimestamp), Interlocked.Read(ref endTimestamp) is var end && end >= 0 ? end : environment.Clock.GetTimestamp());
    public TimeSpan Cut => TimeSpan.FromSeconds(Interlocked.Read(ref cutSamples) / 16000d);
    public float Level => Volatile.Read(ref level);

    private RecordingSession(string folder, IAudioCapture? source, RecordingEnvironment environment, int? scheduledMinutes, int silenceThresholdSeconds)
    {
        this.folder = folder;
        captureSource = source;
        this.environment = environment;
        scheduledStopMinutes = scheduledMinutes;
        this.silenceThresholdSeconds = silenceThresholdSeconds;
    }

    public static Task<RecordingSession> StartAsync(string folder, IAudioCapture? captureSource = null, int? scheduledMinutes = null,
        int silenceThresholdSeconds = SilenceThreshold.DefaultSeconds) =>
        StartAsync(folder, captureSource, new RecordingEnvironment(), scheduledMinutes, silenceThresholdSeconds);

    internal static async Task<RecordingSession> StartAsync(string folder, IAudioCapture? source, RecordingEnvironment environment,
        int? scheduledMinutes = null, int silenceThresholdSeconds = SilenceThreshold.DefaultSeconds)
    {
        ValidateSchedule(scheduledMinutes);
        SilenceThreshold.Validate(silenceThresholdSeconds);
        var session = new RecordingSession(folder, source, environment, scheduledMinutes, silenceThresholdSeconds);
        session.Completion = Task.Run(session.RunAsync);
        try { await session.ready.Task; }
        catch { await session.Completion; throw; }
        return session;
    }

    private static void ValidateSchedule(int? minutes)
    {
        if (minutes is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(minutes), "終了予約は1～120分で指定してください。");
    }

    // The caller must explicitly confirm an elapsed deadline. Recheck on every application.
    public bool TrySetScheduledStop(int? minutes, bool confirmElapsed = false)
    {
        ValidateSchedule(minutes);
        lock (scheduleLock)
        {
            if (stop.IsCancellationRequested) return false;
            if (minutes is int value && Elapsed >= TimeSpan.FromMinutes(value) && !confirmElapsed) return false;
            scheduledStopMinutes = minutes;
            return true;
        }
    }

    internal void RequestStop()
    {
        try { stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task<RecordingResult> StopAsync()
    {
        RequestStop();
        return await Completion;
    }

    private void Log(string operation, string message)
    {
        try { log.Write(operation, message); }
        catch (Exception) { }
    }

    private void CheckCapacity()
    {
        if (environment.AvailableBytes(folder) < environment.Policy.MinimumFreeBytes)
            throw new IOException($"保存先の空き容量が{environment.Policy.MinimumFreeBytes / (1024 * 1024)} MB未満のため、録音できません。");
    }

    private async Task<RecordingResult> RunAsync()
    {
        await using var sessionLog = new BufferedRecordingLog(sessionId, environment.Clock, environment.Log);
        log = sessionLog;
        string? partial = null, final = null;
        Exception? error = null, monitorError = null;
        IPcmAudioWriter? writer = null;
        IVoiceActivityDetector? vad = null;
        SilenceTrimmer? trimmer = null;
        SpeechProtection? protection = null;
        IDisposable? sleep = null;
        Task? producer = null, monitor = null;
        var channel = Channel.CreateBounded<CaptureBlock>(new BoundedChannelOptions(environment.Policy.QueueCapacity)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        var pending = new float[512];
        int count = 0;
        DateTimeOffset startedAt = environment.Clock.GetLocalNow();
        bool automaticStop = false;
        int? stoppedAtScheduledMinutes = null;
        long fileSize = 0;

        async Task MonitorAsync()
        {
            long lastCapacityCheck = environment.Clock.GetTimestamp();
            long lastPerformanceLog = lastCapacityCheck;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    lock (scheduleLock)
                    {
                        if (Elapsed >= environment.Policy.MaximumDuration ||
                            scheduledStopMinutes is int minutes && Elapsed >= TimeSpan.FromMinutes(minutes))
                        {
                            automaticStop = true;
                            stoppedAtScheduledMinutes = scheduledStopMinutes;
                            Log("AutomaticStop", scheduledStopMinutes is null ? "最大実経過時間に達しました。" : $"終了予約の{scheduledStopMinutes}分に達しました。");
                            stop.Cancel();
                            return;
                        }
                    }
                    if (environment.Clock.GetElapsedTime(lastCapacityCheck) >= environment.Policy.CapacityCheckInterval)
                    {
                        CheckCapacity();
                        lastCapacityCheck = environment.Clock.GetTimestamp();
                    }
                    if (environment.Clock.GetElapsedTime(lastPerformanceLog) >= TimeSpan.FromMinutes(1))
                    {
                        try
                        {
                            using var process = Process.GetCurrentProcess();
                            Log("Performance", JsonSerializer.Serialize(new { ElapsedSeconds = Elapsed.TotalSeconds,
                                PrivateBytes = process.PrivateMemorySize64, WorkingSetBytes = process.WorkingSet64,
                                ManagedBytes = GC.GetTotalMemory(false), CpuSeconds = process.TotalProcessorTime.TotalSeconds }));
                        }
                        catch (Exception) { }
                        lastPerformanceLog = environment.Clock.GetTimestamp();
                    }
                    await environment.Delay(environment.Policy.MonitorInterval, stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { monitorError = ex; Log("MonitorError", ex.Message); stop.Cancel(); }
        }

        void FlushPendingFrame(bool uncertain)
        {
            if (count == 0 || protection is null || vad is null) return;
            float probability = 1;
            if (!uncertain)
            {
                try { probability = vad.Predict(pending); }
                catch (Exception ex) { error ??= ex; Log("VadFinalizationError", ex.Message); }
            }
            protection.Push(pending.AsSpan(0, count).ToArray(), probability);
            pending = new float[512];
            count = 0;
        }

        try
        {
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("保存先フォルダーが存在しません。");
            CheckCapacity();
            vad = environment.CreateVad();
            sleep = environment.PreventSleep();
            string stem = environment.Clock.GetLocalNow().ToString("yyyyMMdd_HHmmss");
            for (int suffix = 0; ; suffix++)
            {
                final = Path.Combine(folder, stem + (suffix == 0 ? "" : $"_{suffix}") + ".opus");
                partial = final + ".partial";
                if (File.Exists(final) || File.Exists(partial)) continue;
                try { writer = environment.CreateWriter(partial); break; }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 80 or 183) { }
            }
            trimmer = new SilenceTrimmer(16000, writer.Write, silenceThresholdSeconds);
            protection = new SpeechProtection(trimmer);
            producer = Task.Run(() =>
            {
                Exception? failure = null;
                try
                {
                    var source = captureSource ?? new WindowsLoopback(Log);
                    source.Run(block =>
                    {
                        if (!channel.Writer.TryWrite(block)) throw new CaptureQueueFullException();
                    }, name =>
                    {
                        Volatile.Write(ref deviceName, name);
                        if (Volatile.Read(ref captureStarted) != 0) return;
                        startedAt = environment.Clock.GetLocalNow();
                        Interlocked.Exchange(ref startTimestamp, environment.Clock.GetTimestamp());
                        Volatile.Write(ref captureStarted, 1);
                        monitor = Task.Run(MonitorAsync);
                        Log("RecordingStarted", name);
                        ready.TrySetResult();
                    }, stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception ex) { failure = ex; ready.TrySetException(ex); }
                finally
                {
                    Interlocked.Exchange(ref endTimestamp, environment.Clock.GetTimestamp());
                    stop.Cancel();
                    ready.TrySetException(new IOException("音声取得を開始できませんでした。"));
                    channel.Writer.TryComplete(failure);
                }
            });

            await foreach (var block in channel.Reader.ReadAllAsync())
            {
                if (block.StartsNewSegment)
                {
                    FlushPendingFrame(true);
                    protection.FlushSegment();
                    vad.Reset();
                    if (block.DeviceName is not null) Volatile.Write(ref deviceName, block.DeviceName);
                    Log("AudioSegment", block.DeviceName ?? "音声取得を再初期化しました。");
                }
                var samples = block.Samples;
                float peak = 0;
                foreach (float sample in samples) peak = Math.Max(peak, Math.Abs(sample));
                Volatile.Write(ref level, peak);
                int offset = 0;
                while (offset < samples.Length)
                {
                    int n = Math.Min(samples.Length - offset, 512 - count);
                    samples.AsSpan(offset, n).CopyTo(pending.AsSpan(count));
                    offset += n;
                    count += n;
                    if (count == 512)
                    {
                        protection.Push(pending, vad.Predict(pending));
                        pending = new float[512];
                        count = 0;
                    }
                }
                Interlocked.Exchange(ref cutSamples, trimmer.CutSamples);
            }
        }
        catch (Exception ex) { error = ex; ready.TrySetException(ex); Log("RecordingError", ex.Message); }
        finally
        {
            stop.Cancel();
            if (producer is not null) await producer;
            if (monitor is not null) await monitor;
            error ??= monitorError;
            try { FlushPendingFrame(error is not null); protection?.Complete(); }
            catch (Exception ex) { error ??= ex; Log("AudioFinalizeError", ex.Message); }
            if (trimmer is not null) Interlocked.Exchange(ref cutSamples, trimmer.CutSamples);
            try
            {
                writer?.Dispose();
                if (writer is not null && partial is not null && final is not null)
                {
                    if (Volatile.Read(ref captureStarted) == 0)
                    {
                        File.Delete(partial); // No capture ever started; remove only our newly-created empty temporary file.
                        final = null;
                    }
                    else
                    {
                        fileSize = new FileInfo(partial).Length;
                        File.Move(partial, final, false);
                    }
                }
                else final = null;
            }
            catch (Exception ex) { error ??= ex; final = null; Log("FileFinalizeError", ex.Message); }
            finally
            {
                vad?.Dispose();
                try { sleep?.Dispose(); }
                catch (Exception ex) { error ??= ex; Log("SleepReleaseError", ex.Message); }
                stop.Dispose();
            }
        }

        var result = new RecordingResult(final, Elapsed, TimeSpan.FromSeconds((trimmer?.OutputSamples ?? 0) / 16000d),
            TimeSpan.FromSeconds((trimmer?.CutSamples ?? 0) / 16000d), error?.Message)
        {
            SessionId = sessionId, StartedAt = startedAt, EndedAt = environment.Clock.GetLocalNow(), FileSize = final is null ? 0 : fileSize,
            ScheduledStopMinutes = stoppedAtScheduledMinutes,
            NoSpeechDetected = error is null && final is not null && trimmer is { HasSpeech: false, InputSamples: > 0 },
            Outcome = error is not null ? RecordingOutcome.Error : automaticStop ? RecordingOutcome.AutomaticStop : RecordingOutcome.ManualStop
        };
        Log("RecordingFinished", $"Outcome={result.Outcome}; Elapsed={result.Elapsed}; Saved={result.Saved}; Cut={result.Cut}; Bytes={result.FileSize}");
        return result;
    }
}
