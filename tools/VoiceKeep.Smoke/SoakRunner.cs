using System.Diagnostics;
using System.Text.Json;
using VoiceKeep.Core;
using VoiceKeep.Infrastructure;

internal static class SoakRunner
{
    // Exercises 120 minutes of PCM through the real model and encoder, without opening an audio device.
    // The sample clock is accelerated; this is deliberately distinct from a 120-minute wall-clock test.
    public static async Task RunAsync(string mode, string outputDirectory)
    {
        if (mode is not ("silence" or "speech" or "mixed")) throw new ArgumentException("Mode: silence, speech, mixed");
        string folder = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(folder);
        using var processed = new SemaphoreSlim(0, 1);
        var clock = new SampleClock();
        var observations = new List<object>();
        using var process = Process.GetCurrentProcess();
        var wall = Stopwatch.StartNew();
        TimeSpan cpuStart = process.TotalProcessorTime;
        long peakPrivate = 0, peakWorkingSet = 0, peakManaged = 0;
        int sleepReleased = 0;
        IDisposable? sleep = null;
        var environment = new RecordingEnvironment
        {
            Clock = clock,
            CreateVad = () => new PacedVad(mode, clock, processed),
            PreventSleep = () => { sleep = new WindowsRecordingGuards.SleepRequest(); return new Lease(() => { sleep.Dispose(); sleepReleased++; }); },
            Log = entry =>
            {
                if (entry.Operation.Contains("Error", StringComparison.Ordinal)) Console.Error.WriteLine(entry.Operation + ": " + entry.Message);
            }
        };
        // Keep the watchdog responsive in an accelerated run; application defaults remain unchanged.
        environment = environment with { Delay = (_, cancellation) => Task.Delay(1, cancellation) };
        var session = await RecordingSession.StartAsync(folder, new GeneratedSource(mode, clock, processed), environment);
        while (!session.Completion.IsCompleted)
        {
            process.Refresh();
            long managed = GC.GetTotalMemory(false);
            peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
            peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);
            peakManaged = Math.Max(peakManaged, managed);
            observations.Add(new { WallSeconds = wall.Elapsed.TotalSeconds, AudioSeconds = session.Elapsed.TotalSeconds,
                PrivateBytes = process.PrivateMemorySize64, WorkingSetBytes = process.WorkingSet64, ManagedBytes = managed });
            await Task.WhenAny(session.Completion, Task.Delay(250));
        }
        var result = await session.Completion;
        wall.Stop();
        process.Refresh();
        double cpuSeconds = (process.TotalProcessorTime - cpuStart).TotalSeconds;
        bool lengthCorrect = mode switch
        {
            "silence" => Math.Abs(result.Saved.TotalSeconds - 1) < .001,
            "speech" => Math.Abs(result.Saved.TotalSeconds - 7200) < .001,
            _ => result.Saved.TotalSeconds is > 2400 and < 2700 && result.Cut > TimeSpan.Zero
        };
        bool success = result.Error is null && result.Outcome == RecordingOutcome.AutomaticStop &&
            Math.Abs(result.Elapsed.TotalSeconds - 7200) < .001 && lengthCorrect && sleepReleased == 1 && peakPrivate < 512L * 1024 * 1024;
        var summary = new
        {
            Success = success, Mode = mode, AcceleratedSampleClock = true, AudioInputSeconds = 7200,
            ModelInference = "Real Silero VAD; deterministic speech labels for synthetic stress input",
            WallSeconds = wall.Elapsed.TotalSeconds, CpuSeconds = cpuSeconds,
            CpuPercentOfMachine = 100 * cpuSeconds / (wall.Elapsed.TotalSeconds * Environment.ProcessorCount),
            PeakPrivateBytes = peakPrivate, PeakWorkingSetBytes = peakWorkingSet, PeakManagedBytes = peakManaged,
            SleepRequestsReleased = sleepReleased, Result = result, Observations = observations
        };
        string report = Path.Combine(folder, "soak-report.json");
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(new { Success = success, Mode = mode, WallSeconds = wall.Elapsed.TotalSeconds,
            CpuSeconds = cpuSeconds, PeakPrivateMiB = peakPrivate / 1048576d, SavedSeconds = result.Saved.TotalSeconds,
            CutSeconds = result.Cut.TotalSeconds, FileBytes = result.FileSize, Report = report, Output = result.FilePath }));
        if (!success) throw new InvalidOperationException("Accelerated soak verification failed. See " + report);
    }

    private sealed class SampleClock : TimeProvider
    {
        private long samples;
        private readonly DateTimeOffset origin = DateTimeOffset.UtcNow;
        public long Samples => Interlocked.Read(ref samples);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Samples * 625; // 16 kHz exactly divides 10,000,000 ticks.
        public override DateTimeOffset GetUtcNow() => origin.AddTicks(GetTimestamp());
        public void AdvanceFrame() => Interlocked.Add(ref samples, 512);
    }

    private sealed class PacedVad(string mode, SampleClock clock, SemaphoreSlim processed) : IVoiceActivityDetector
    {
        private readonly SileroVad vad = new();
        public float Predict(ReadOnlySpan<float> frame)
        {
            try
            {
                _ = vad.Predict(frame);
                long frameStart = clock.Samples - 512;
                bool speech = mode == "speech" || mode == "mixed" && frameStart / 16000 % 90 < 30;
                return speech ? 1f : 0f;
            }
            finally { processed.Release(); }
        }
        public void Reset() => vad.Reset();
        public void Dispose() => vad.Dispose();
    }

    private sealed class GeneratedSource(string mode, SampleClock clock, SemaphoreSlim processed) : IAudioCapture
    {
        public void Run(Action<CaptureBlock> emit, Action<string> ready, CancellationToken cancellation)
        {
            var tone = new CaptureBlock(Enumerable.Range(0, 512).Select(i => .15f * (float)Math.Sin(i * Math.PI / 16)).ToArray());
            var silence = new CaptureBlock(new float[512]);
            ready("Synthetic soak input (no audio device)");
            for (int frame = 0; frame < 225000; frame++)
            {
                cancellation.ThrowIfCancellationRequested();
                bool speaking = mode == "speech" || mode == "mixed" && clock.Samples / 16000 % 90 < 30;
                clock.AdvanceFrame();
                emit(speaking ? tone : silence);
                if (!processed.Wait(TimeSpan.FromSeconds(30), cancellation)) throw new TimeoutException("Audio pipeline stopped responding.");
            }
            cancellation.WaitHandle.WaitOne(); // The independent watchdog must cause the automatic stop.
        }
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private int disposed;
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) release(); }
    }
}
