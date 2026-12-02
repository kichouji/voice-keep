using VoiceKeep.Core;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public sealed class RecordingControllerTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"voicekeep-control-{Guid.NewGuid():N}");
    private readonly LocalDataStore store;
    public RecordingControllerTests() { Directory.CreateDirectory(folder); store = new(folder); }

    private sealed class Source(int samples = 512, bool waitForStop = true) : IAudioCapture
    {
        public void Run(Action<CaptureBlock> emit, Action<string> ready, CancellationToken cancellation)
        {
            ready("Generated audio only");
            emit(new CaptureBlock(new float[samples]));
            if (waitForStop) cancellation.WaitHandle.WaitOne();
        }
    }

    private RecordingController Controller(RecordingEnvironment? environment = null) => new(store, new AppSettings(folder),
        (options, minutes) => RecordingSession.StartAsync(options.SaveFolder, new Source(), environment ?? TestRecordingEnvironment.Create(), minutes,
            options.SilenceThresholdSeconds));

    [Theory]
    [InlineData(5, 250, true)]
    [InlineData(10, 250, false)]
    [InlineData(10, 400, true)]
    [InlineData(30, 400, false)]
    public async Task NewRecordingsUseTheSelectedSilenceThreshold(int threshold, int frames, bool cuts)
    {
        var environment = TestRecordingEnvironment.Create() with { CreateVad = () => new ScriptedVad(frame => frame == 0 ? 1 : 0) };
        var settings = new AppSettings(folder);
        var controller = new RecordingController(store, settings, (options, minutes) =>
            RecordingSession.StartAsync(options.SaveFolder, new Source(frames * 512, waitForStop: false), environment, minutes,
                options.SilenceThresholdSeconds));
        controller.SetSettings(settings with { SilenceThresholdSeconds = threshold });
        var reply = await LocalControlProtocol.ExecuteAsync(controller, new("start_recording", Guid.NewGuid()));
        Assert.Null(reply.Error);
        await controller.ExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var result = Assert.IsType<RecordingResult>(controller.LastResult);
        Assert.Null(result.Error);
        Assert.False(result.NoSpeechDetected);
        int savedSamples = cuts ? 16000 + 11 * 512 : frames * 512;
        Assert.Equal(savedSamples / 16000d, result.Saved.TotalSeconds, 6);
        Assert.Equal((frames * 512 - savedSamples) / 16000d, result.Cut.TotalSeconds, 6);
    }

    [Fact]
    public async Task McpRepliesDoNotExposeLocalPathsFromStartupExceptions()
    {
        var controller = new RecordingController(store, new AppSettings(folder), (_, _) => throw new InvalidOperationException("Injected: " + folder));
        var reply = await LocalControlProtocol.ExecuteAsync(controller, new("start_recording", Guid.NewGuid()));
        Assert.NotNull(reply.Error);
        Assert.DoesNotContain(folder, reply.Error);
        var status = await LocalControlProtocol.ExecuteAsync(controller, new("get_status"));
        Assert.DoesNotContain(folder, status.Result!.Value.GetRawText());
        Assert.Contains(folder, controller.GetStatus().Error);
        await controller.ExitAsync();
    }

    [Fact]
    public async Task PermissionGatesAllOperationsAndIpcReturnsOnlyFinalizedMetadata()
    {
        var controller = Controller();
        bool enabled = false, busy = false;
        var endpoint = new RecordingControlEndpoint(controller, () => enabled, () => busy);
        string name = "VoiceKeep.Test." + Guid.NewGuid().ToString("N");
        await using var server = new LocalControlPipeServer(name, endpoint.HandleAsync);
        var client = new LocalControlPipeClient(name);
        foreach (string method in new[] { "get_status", "list_recordings", "start_recording", "stop_recording" })
            Assert.Contains("無効", (await client.CallAsync(new(method, Guid.NewGuid()))).Error);
        Assert.Null(controller.ActiveSession);
        enabled = true;
        busy = true;
        Assert.NotNull((await client.CallAsync(new("start_recording", Guid.NewGuid()))).Error);
        busy = false;
        var started = await client.CallAsync(new("start_recording", Guid.NewGuid()));
        Guid session = started.Result!.Value.GetProperty("sessionId").GetGuid();
        Assert.Equal(0, (await client.CallAsync(new("list_recordings"))).Result!.Value.GetArrayLength());
        var stopped = await client.CallAsync(new("stop_recording", session));
        Assert.Null(stopped.Error);
        Assert.True(stopped.Result!.Value.GetProperty("succeeded").GetBoolean());
        var history = (await client.CallAsync(new("list_recordings"))).Result!.Value;
        Assert.Equal(1, history.GetArrayLength());
        Assert.Equal(session, history[0].GetProperty("sessionId").GetGuid());
        Assert.False(history[0].TryGetProperty("filePath", out _));
        Assert.EndsWith(".opus", history[0].GetProperty("fileName").GetString());
        enabled = false;
        Assert.NotNull((await client.CallAsync(new("get_status"))).Error);
        await controller.ExitAsync();
    }

    [Fact]
    public async Task RequestCacheRejectsNewStartsAtItsBoundAndRetainsReplayProtection()
    {
        var controller = new RecordingController(store, new AppSettings(folder), (_, _) => throw new IOException("Injected failure"));
        var first = Guid.NewGuid();
        await Assert.ThrowsAsync<IOException>(() => controller.StartAsync(first));
        for (int i = 1; i < 256; i++) await Assert.ThrowsAsync<IOException>(() => controller.StartAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<RecordingControlException>(() => controller.StartAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<IOException>(() => controller.StartAsync(first));
        await controller.ExitAsync();
    }

    [Fact]
    public async Task ReplayedStartAndStopDoNotRecordAgainAndWaitForHistory()
    {
        var controller = Controller();
        Guid request = Guid.NewGuid();
        var statuses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => controller.StartAsync(request)));
        Assert.Single(statuses.Select(s => s.SessionId).Distinct());
        Guid session = statuses[0].SessionId!.Value;
        Assert.Equal("recording", controller.GetStatus().State);
        Assert.Empty(store.LoadHistory());
        await Assert.ThrowsAsync<RecordingControlException>(() => controller.StartAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<RecordingControlException>(() => controller.StopAsync(Guid.NewGuid()));
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => controller.StopAsync(session)));
        Assert.All(results, r => Assert.Null(r.Error));
        Assert.Single(store.LoadHistory());
        Assert.Single(Directory.GetFiles(folder, "*.opus"));
        Assert.Empty(Directory.GetFiles(folder, "*.partial"));
        Assert.Equal(statuses[0], await controller.StartAsync(request));
        Assert.Equal("idle", controller.GetStatus().State);
        await controller.ExitAsync();
    }

    [Fact]
    public async Task OldStopCannotStopNewRecording()
    {
        var controller = Controller();
        var first = await controller.StartAsync(Guid.NewGuid());
        await controller.StopAsync(first.SessionId!.Value);
        var second = await controller.StartAsync(Guid.NewGuid());
        await controller.StopAsync(first.SessionId.Value);
        Assert.Equal(second.SessionId, controller.GetStatus().SessionId);
        await controller.ExitAsync();
        Assert.Equal(2, store.LoadHistory().Count);
    }

    [Fact]
    public async Task ExitDuringStartWaitsForFinalizationAndRejectsNewStarts()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new RecordingController(store, new AppSettings(folder), async (options, minutes) =>
        {
            entered.SetResult();
            await release.Task;
            return await RecordingSession.StartAsync(options.SaveFolder, new Source(), TestRecordingEnvironment.Create(), minutes,
                options.SilenceThresholdSeconds);
        });
        var starting = controller.StartAsync(Guid.NewGuid());
        await entered.Task;
        var exiting = controller.ExitAsync();
        Assert.False(exiting.IsCompleted);
        release.SetResult();
        await starting;
        await exiting.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("exiting", controller.GetStatus().State);
        Assert.Single(store.LoadHistory());
        await Assert.ThrowsAsync<RecordingControlException>(() => controller.StartAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task FailedStartIsReplayedWithoutRetryAndCanExit()
    {
        int attempts = 0;
        var controller = new RecordingController(store, new AppSettings(folder), (_, _) => { attempts++; throw new IOException("Injected failure"); });
        Guid id = Guid.NewGuid();
        await Assert.ThrowsAsync<IOException>(() => controller.StartAsync(id));
        await Assert.ThrowsAsync<IOException>(() => controller.StartAsync(id));
        Assert.Equal(1, attempts);
        Assert.Equal("error", controller.GetStatus().State);
        Assert.Empty(store.LoadHistory());
        await controller.ExitAsync();
    }

    [Fact]
    public async Task CorruptHistoryDoesNotBecomeSuccessfulStopOrGetOverwritten()
    {
        File.WriteAllText(Path.Combine(folder, "history.json"), "corrupt-history");
        var controller = Controller();
        var started = await controller.StartAsync(Guid.NewGuid());
        var stopped = await controller.StopAsync(started.SessionId!.Value);
        Assert.NotNull(stopped.HistoryError);
        Assert.NotNull(stopped.Recording);
        Assert.True(File.Exists(stopped.Recording!.FilePath));
        Assert.Equal("error", controller.GetStatus().State);
        Assert.Equal("corrupt-history", File.ReadAllText(Path.Combine(folder, "history.json")));
        await controller.ExitAsync();
    }

    [Fact]
    public async Task FailedFinalizationDoesNotCreateSuccessfulHistory()
    {
        var environment = TestRecordingEnvironment.Create() with { CreateWriter = path => new FailingWriter(path) };
        var controller = Controller(environment);
        var started = await controller.StartAsync(Guid.NewGuid());
        var stopped = await controller.StopAsync(started.SessionId!.Value);
        Assert.NotNull(stopped.Error);
        Assert.Null(stopped.Recording);
        Assert.Empty(store.LoadHistory());
        Assert.Single(Directory.GetFiles(folder, "*.partial"));
        await controller.ExitAsync();
    }

    private sealed class FailingWriter(string path) : IPcmAudioWriter
    {
        private readonly FileStream stream = File.Create(path);
        public void Write(ReadOnlySpan<float> samples) { }
        public void Dispose() { stream.Dispose(); throw new IOException("Injected finalization failure"); }
    }

    [Fact]
    public async Task ScheduleIsSharedAndClearedAfterCompletion()
    {
        var controller = Controller();
        Assert.True(controller.SetSchedule(60));
        var started = await controller.StartAsync(Guid.NewGuid());
        Assert.Equal(60, started.ScheduledStopMinutes);
        Assert.True(controller.SetSchedule(90));
        Assert.Equal(90, controller.GetStatus().ScheduledStopMinutes);
        await controller.ExitAsync();
        Assert.Null(controller.GetStatus().ScheduledStopMinutes);
    }

    [Theory]
    [InlineData(-1, 20)]
    [InlineData(0, 0)]
    [InlineData(0, 101)]
    public void RejectsUnboundedHistoryRequests(int offset, int limit)
        => Assert.Throws<ArgumentOutOfRangeException>(() => Controller().ListRecordings(offset, limit));

    public void Dispose()
    {
        foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
        Directory.Delete(folder);
    }
}
