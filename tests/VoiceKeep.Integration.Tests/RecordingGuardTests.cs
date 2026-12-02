using VoiceKeep.Core;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public sealed class RecordingGuardTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"voicekeep-guards-{Guid.NewGuid():N}");
    private int acquired, released;
    public RecordingGuardTests() => Directory.CreateDirectory(folder);

    private RecordingEnvironment EnvironmentForTest() => TestRecordingEnvironment.Create() with
    {
        PreventSleep = () => { Interlocked.Increment(ref acquired); return new ActionLease(() => Interlocked.Increment(ref released)); }
    };
    private sealed class Source(Action<Action<CaptureBlock>, Action<string>, CancellationToken> run) : IAudioCapture
    {
        public void Run(Action<CaptureBlock> emit, Action<string> ready, CancellationToken cancellation) => run(emit, ready, cancellation);
    }

    [Fact]
    public async Task LowCapacityPreventsCaptureAndCreatesNoFile()
    {
        bool invoked = false;
        var environment = EnvironmentForTest() with { AvailableBytes = _ => 0 };
        await Assert.ThrowsAsync<IOException>(() => RecordingSession.StartAsync(folder, new Source((_, _, _) => invoked = true), environment));
        Assert.False(invoked);
        Assert.Empty(Directory.GetFiles(folder));
        Assert.Equal(0, acquired);
    }

    [Fact]
    public async Task MaximumDurationStopsEvenWhenNoAudioPacketsArrive()
    {
        var clock = new ManualClock();
        var environment = EnvironmentForTest() with
        {
            Clock = clock,
            Delay = async (_, cancellation) => { await Task.Yield(); cancellation.ThrowIfCancellationRequested(); clock.Advance(TimeSpan.FromMinutes(120)); }
        };
        Assert.Equal(TimeSpan.FromMinutes(120), environment.Policy.MaximumDuration);
        var source = new Source((_, ready, cancellation) => { ready("Silent device"); cancellation.WaitHandle.WaitOne(); });
        var session = await RecordingSession.StartAsync(folder, source, environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(RecordingOutcome.AutomaticStop, result.Outcome);
        Assert.Null(result.Error);
        Assert.Equal(TimeSpan.FromMinutes(120), result.Elapsed);
        Assert.Equal(TimeSpan.Zero, result.Saved);
        Assert.NotNull(result.FilePath);
        Assert.Equal(1, acquired);
        Assert.Equal(1, released);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapacityLossStopsAndFinalizesAvailableAudio(bool inaccessible)
    {
        var clock = new ManualClock();
        int checks = 0;
        var environment = EnvironmentForTest() with
        {
            Clock = clock,
            AvailableBytes = _ => Interlocked.Increment(ref checks) == 1 ? long.MaxValue :
                inaccessible ? throw new IOException("保存先にアクセスできません。") : 0,
            Delay = async (_, cancellation) => { await Task.Yield(); cancellation.ThrowIfCancellationRequested(); clock.Advance(TimeSpan.FromSeconds(5)); }
        };
        var source = new Source((emit, ready, cancellation) =>
        {
            ready("Generated");
            emit(new CaptureBlock(new float[512]));
            cancellation.WaitHandle.WaitOne();
        });
        var session = await RecordingSession.StartAsync(folder, source, environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(RecordingOutcome.Error, result.Outcome);
        Assert.NotNull(result.Error);
        Assert.NotNull(result.FilePath);
        Assert.Empty(Directory.GetFiles(folder, "*.partial"));
        Assert.Equal(1, acquired);
        Assert.Equal(1, released);
    }

    [Fact]
    public async Task CaptureInitializationFailureReleasesSleepAndRemovesEmptyTemporaryFile()
    {
        var source = new Source((_, _, _) => throw new IOException("Injected initialization failure"));
        await Assert.ThrowsAsync<IOException>(() => RecordingSession.StartAsync(folder, source, EnvironmentForTest()));
        Assert.Equal(1, acquired);
        Assert.Equal(1, released);
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task QueueOverflowStopsInsteadOfGrowingMemoryOrDroppingSilently()
    {
        var source = new Source((emit, ready, _) =>
        {
            ready("Generated");
            var block = new CaptureBlock(new float[512]);
            for (int i = 0; i < 10000; i++) emit(block);
        });
        var environment = EnvironmentForTest() with { Policy = new RecordingPolicy { QueueCapacity = 1 } };
        var session = await RecordingSession.StartAsync(folder, source, environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(RecordingOutcome.Error, result.Outcome);
        Assert.Contains("追いつかない", result.Error);
        Assert.NotNull(result.FilePath);
        Assert.Equal(1, released);
    }

    [Fact]
    public async Task SegmentChangesDoNotCombineShortPausesAcrossCaptureGaps()
    {
        const int pauseSamples = 4 * 16000;
        var source = new Source((emit, ready, _) =>
        {
            ready("Speaker A");
            emit(new CaptureBlock(new float[512]));
            emit(new CaptureBlock(new float[pauseSamples]));
            emit(new CaptureBlock(Array.Empty<float>(), "Speaker B", true));
            emit(new CaptureBlock(new float[pauseSamples]));
        });
        // Neither pause reaches five seconds on its own, but merging them would trigger a cut.
        var environment = EnvironmentForTest() with { CreateVad = () => new ScriptedVad(frame => frame == 0 ? 1 : 0) };
        var session = await RecordingSession.StartAsync(folder, source, environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(result.Error);
        Assert.Equal((512 + 2 * pauseSamples) / 16000d, result.Saved.TotalSeconds, 5);
        Assert.Equal(TimeSpan.Zero, result.Cut);
        Assert.Equal("Speaker B", session.DeviceName);
        Assert.Equal(1, released);
    }

    [Fact]
    public async Task AFileNameCollisionAtFinalizationNeverOverwritesAnExistingFile()
    {
        var clock = new ManualClock();
        var environment = EnvironmentForTest() with { Clock = clock };
        string final = Path.Combine(folder, clock.GetLocalNow().ToString("yyyyMMdd_HHmmss") + ".opus");
        var source = new Source((emit, ready, _) =>
        {
            ready("Generated");
            emit(new CaptureBlock(new float[512]));
            File.WriteAllText(final, "Do not overwrite");
        });
        var session = await RecordingSession.StartAsync(folder, source, environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(RecordingOutcome.Error, result.Outcome);
        Assert.Null(result.FilePath);
        Assert.Equal("Do not overwrite", File.ReadAllText(final));
        string partial = Assert.Single(IncompleteRecordings.Find(folder));
        Assert.True(new FileInfo(partial).Length > 0);
        Assert.Equal(1, released);
    }

    private sealed class FailedVad : IVoiceActivityDetector
    {
        public float Predict(ReadOnlySpan<float> frame) => throw new InvalidOperationException("Injected VAD failure");
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class FailedWriter(string path) : IPcmAudioWriter
    {
        private readonly OggOpusWriter writer = new(path);
        public void Write(ReadOnlySpan<float> samples) => throw new IOException("Injected file write failure");
        public void Dispose() => writer.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessingFailuresStillFinalizeAFileAndReleaseSleep(bool failedWriter)
    {
        var environment = EnvironmentForTest();
        environment = failedWriter ? environment with { CreateWriter = path => new FailedWriter(path) } :
            environment with { CreateVad = () => new FailedVad() };
        var source = new Source((emit, ready, _) => { ready("Generated"); emit(new CaptureBlock(new float[8192])); });
        var session = await RecordingSession.StartAsync(folder, source, environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(RecordingOutcome.Error, result.Outcome);
        Assert.NotNull(result.Error);
        Assert.NotNull(result.FilePath);
        Assert.Empty(IncompleteRecordings.Find(folder));
        Assert.Equal(1, released);
    }

    [Fact]
    public async Task LoggingFailuresCannotBreakRecordingOrFinalization()
    {
        var environment = EnvironmentForTest() with { Log = _ => throw new IOException("Injected logging failure") };
        var source = new Source((emit, ready, _) => { ready("Generated"); emit(new CaptureBlock(new float[512])); });
        var session = await RecordingSession.StartAsync(folder, source, environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(result.Error);
        Assert.NotNull(result.FilePath);
        Assert.Equal(1, released);
    }

    [Fact]
    public async Task CancellationDuringCaptureIsANormalManualStop()
    {
        var source = new Source((_, ready, cancellation) =>
        {
            ready("Generated");
            cancellation.WaitHandle.WaitOne();
            cancellation.ThrowIfCancellationRequested();
        });
        var session = await RecordingSession.StartAsync(folder, source, EnvironmentForTest());
        var result = await session.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(RecordingOutcome.ManualStop, result.Outcome);
        Assert.Null(result.Error);
        Assert.Equal(1, released);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(120)]
    public async Task ScheduledDeadlineStopsAndFinalizesPendingAudio(int minutes)
    {
        var clock = new ManualClock();
        var environment = EnvironmentForTest() with
        {
            Clock = clock,
            Delay = async (_, cancellation) => { await Task.Yield(); cancellation.ThrowIfCancellationRequested(); clock.Advance(TimeSpan.FromMinutes(minutes)); }
        };
        var source = new Source((emit, ready, cancellation) =>
        {
            emit(new CaptureBlock(new float[321]));
            ready("Synthetic device");
            cancellation.WaitHandle.WaitOne();
        });
        var session = await RecordingSession.StartAsync(folder, source, environment, minutes);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(RecordingOutcome.AutomaticStop, result.Outcome);
        Assert.Equal(minutes, result.ScheduledStopMinutes);
        Assert.Null(result.Error);
        Assert.NotNull(result.FilePath);
        Assert.True(result.Saved > TimeSpan.Zero);
        Assert.Empty(IncompleteRecordings.Find(folder));
        Assert.Equal(1, released);
        Assert.False(session.TrySetScheduledStop(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduleCanBeExtendedAndClearedOrConfirmedAfterDeadline(bool clear)
    {
        var clock = new ManualClock();
        using var ticks = new SemaphoreSlim(0);
        using var checkedDeadline = new SemaphoreSlim(0);
        var environment = EnvironmentForTest() with
        {
            Clock = clock,
            Delay = async (_, cancellation) => { checkedDeadline.Release(); await ticks.WaitAsync(cancellation); }
        };
        var source = new Source((_, ready, cancellation) => { ready("Synthetic device"); cancellation.WaitHandle.WaitOne(); });
        var session = await RecordingSession.StartAsync(folder, source, environment, 1);
        try
        {
            await checkedDeadline.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(session.TrySetScheduledStop(3));
            clock.Advance(TimeSpan.FromMinutes(2));
            ticks.Release();
            Assert.True(await checkedDeadline.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.False(session.Completion.IsCompleted);
            Assert.False(session.TrySetScheduledStop(1)); // Cancel: the previous three-minute deadline stays active.
            if (clear)
            {
                Assert.True(session.TrySetScheduledStop(null));
                clock.Advance(TimeSpan.FromMinutes(1));
                ticks.Release();
                Assert.True(await checkedDeadline.WaitAsync(TimeSpan.FromSeconds(20)));
                Assert.False(session.Completion.IsCompleted);
                clock.Advance(TimeSpan.FromMinutes(117));
            }
            else Assert.True(session.TrySetScheduledStop(1, confirmElapsed: true));
            ticks.Release();
            var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(RecordingOutcome.AutomaticStop, result.Outcome);
            Assert.Equal(clear ? (int?)null : 1, result.ScheduledStopMinutes);
            Assert.Null(result.Error);
            Assert.Equal(1, released);
        }
        finally { await session.StopAsync(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(121)]
    public async Task InvalidScheduleIsRejectedBeforeCapture(int minutes)
    {
        bool captured = false;
        var source = new Source((_, _, _) => captured = true);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RecordingSession.StartAsync(folder, source, EnvironmentForTest(), minutes));
        Assert.False(captured);
        Assert.Empty(Directory.GetFiles(folder));
    }

    public void Dispose()
    {
        foreach (string file in Directory.GetFiles(folder)) File.Delete(file);
        Directory.Delete(folder);
    }
}
