using VoiceKeep.Core;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public class RecordingSessionTests
{
    private sealed class SignallingCapture(TaskCompletionSource captured) : IAudioCapture
    {
        public void Run(Action<CaptureBlock> emit, Action<string> ready, CancellationToken cancellation)
        {
            ready("Synthetic device");
            emit(new CaptureBlock(new float[512]));
            captured.TrySetResult();
        }
    }

    [Fact]
    public async Task BlockedLogSinkDoesNotBlockReadyOrCaptureAndIsDrainedAfterSleepRelease()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"voicekeep-slow-log-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sleepReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Task<RecordingSession>? start = null;
        try
        {
            var environment = TestRecordingEnvironment.Create() with
            {
                PreventSleep = () => new ActionLease(() => sleepReleased.TrySetResult()),
                Log = entry =>
                {
                    entered.TrySetResult();
                    if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
                    operations.Enqueue(entry.Operation);
                }
            };
            start = RecordingSession.StartAsync(folder, new SignallingCapture(captured), environment);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var session = await start.WaitAsync(TimeSpan.FromSeconds(10));
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await sleepReleased.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(session.Completion.IsCompleted);
            release.Set();
            var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(result.Error);
            Assert.Equal(512 / 16000d, result.Saved.TotalSeconds, 5);
            Assert.Equal("RecordingFinished", operations.Last());
        }
        finally
        {
            release.Set();
            if (start is not null)
            {
                var session = await start;
                await session.Completion;
            }
            Directory.Delete(folder, true);
        }
    }

    private sealed class GeneratedCapture(bool fail) : IAudioCapture
    {
        public void Run(Action<CaptureBlock> emit, Action<string> ready, CancellationToken cancellation)
        {
            ready("Generated audio (no device)");
            emit(new CaptureBlock(Enumerable.Range(0, 32513).Select(i => .2f * (float)Math.Sin(i * Math.PI * 880 / 16000)).ToArray()));
            if (fail) throw new IOException("Injected capture failure");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalizesQueuedAudioAndPartialFrameEvenWhenCaptureFails(bool fail)
    {
        string folder = Path.Combine(Path.GetTempPath(), $"voicekeep-session-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            // This test verifies finalization and sample retention, independently of VAD accuracy.
            var environment = TestRecordingEnvironment.Create() with { CreateVad = () => new ScriptedVad(_ => 1) };
            var session = await RecordingSession.StartAsync(folder, new GeneratedCapture(fail), environment);
            var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotNull(result.FilePath);
            Assert.True(File.Exists(result.FilePath));
            Assert.Empty(Directory.GetFiles(folder, "*.partial"));
            Assert.Equal(32513 / 16000d, result.Saved.TotalSeconds, 5);
            Assert.Equal(fail ? "Injected capture failure" : null, result.Error);
            Assert.NotEqual(Guid.Empty, result.SessionId);
            Assert.Equal(new FileInfo(result.FilePath!).Length, result.FileSize);
            Assert.True(result.EndedAt >= result.StartedAt);
            Assert.Equal(fail ? RecordingOutcome.Error : RecordingOutcome.ManualStop, result.Outcome);
            Assert.Equal(result.SessionId, result.ToHistoryEntry().Id);
            Assert.Equal(result.FilePath, result.ToHistoryEntry().FilePath);
            Assert.Equal(result, await session.StopAsync());
        }
        finally
        {
            foreach (string file in Directory.GetFiles(folder)) File.Delete(file);
            Directory.Delete(folder);
        }
    }
}
