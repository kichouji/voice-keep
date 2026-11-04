using VoiceKeep.Core;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public sealed class LeadingSilenceTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"voicekeep-leading-{Guid.NewGuid():N}");
    public LeadingSilenceTests() => Directory.CreateDirectory(folder);

    private sealed class Source(CaptureBlock[] blocks, bool fail = false, bool waitForStop = false) : IAudioCapture
    {
        public void Run(Action<CaptureBlock> emit, Action<string> ready, CancellationToken cancellation)
        {
            ready("Synthetic leading-silence test");
            foreach (var block in blocks) emit(block);
            if (fail) throw new IOException("Injected capture failure");
            if (waitForStop) cancellation.WaitHandle.WaitOne();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15999)]
    [InlineData(16000)]
    [InlineData(16001)]
    [InlineData(320000)]
    [InlineData(640000)]
    public async Task NoSpeechFinalizesAtMostOneSecondAndRecordsTheActualCut(int samples)
    {
        var environment = TestRecordingEnvironment.Create() with { CreateVad = () => new ScriptedVad(_ => 0) };
        var session = await RecordingSession.StartAsync(folder, new Source([new(new float[samples])]), environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(result.Error);
        Assert.NotNull(result.FilePath);
        Assert.Equal(Math.Min(samples, 16000) / 16000d, result.Saved.TotalSeconds, 6);
        Assert.Equal(Math.Max(0, samples - 16000) / 16000d, result.Cut.TotalSeconds, 6);
        Assert.Equal(samples > 0, result.NoSpeechDetected);
        Assert.Equal(result.Cut, session.Cut);
        Assert.Equal(result.Cut, result.ToHistoryEntry().Cut);
        Assert.Empty(Directory.GetFiles(folder, "*.partial"));
    }

    [Fact]
    public async Task RealVadAndOpusWriterShortenSyntheticSilenceWithoutAnyDevice()
    {
        var session = await RecordingSession.StartAsync(folder, new Source([new(new float[320000])]),
            TestRecordingEnvironment.Create());
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(result.Error);
        Assert.True(result.NoSpeechDetected);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Saved);
        Assert.Equal(TimeSpan.FromSeconds(19), result.Cut);
        Assert.NotNull(result.FilePath);
        Assert.True(result.FileSize > 0);
    }

    [Fact]
    public async Task SpeechOnsetIncludesOneSecondAndExistingLookBehindProtection()
    {
        const int silentFrames = 625; // Exactly 20 seconds, shorter than the old 30-second threshold.
        var environment = TestRecordingEnvironment.Create() with
        {
            CreateVad = () => new ScriptedVad(frame => frame < silentFrames ? 0 : 1)
        };
        var session = await RecordingSession.StartAsync(folder, new Source([new(new float[(silentFrames + 1) * 512])]), environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(result.Error);
        Assert.False(result.NoSpeechDetected);
        Assert.Equal((16000 + 8 * 512) / 16000d, result.Saved.TotalSeconds, 6);
        Assert.Equal(((silentFrames - 7) * 512 - 16000) / 16000d, result.Cut.TotalSeconds, 6);
    }

    [Fact]
    public async Task UncertainPartialFrameAtCaptureFailureIsPreservedInsteadOfReportedAsNoSpeech()
    {
        const int samples = 320001;
        var environment = TestRecordingEnvironment.Create() with { CreateVad = () => new ScriptedVad(_ => 0) };
        var session = await RecordingSession.StartAsync(folder, new Source([new(new float[samples])], true), environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("Injected capture failure", result.Error);
        Assert.Equal(RecordingOutcome.Error, result.Outcome);
        Assert.NotNull(result.FilePath);
        Assert.False(result.NoSpeechDetected);
        Assert.Equal((16000 + 7 * 512 + 1) / 16000d, result.Saved.TotalSeconds, 6);
        Assert.Equal((samples - 16000 - 7 * 512 - 1) / 16000d, result.Cut.TotalSeconds, 6);
    }

    [Fact]
    public async Task DeviceBoundaryBeforeSpeechDoesNotRetainOldDevicePreRoll()
    {
        var environment = TestRecordingEnvironment.Create() with { CreateVad = () => new ScriptedVad(_ => 0) };
        var session = await RecordingSession.StartAsync(folder, new Source([
            new(new float[320000]), new(Array.Empty<float>(), "Synthetic B", true), new(new float[8000])]), environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(result.Error);
        Assert.True(result.NoSpeechDetected);
        Assert.Equal(.5, result.Saved.TotalSeconds, 6);
        Assert.Equal(20, result.Cut.TotalSeconds, 6);
        Assert.Equal("Synthetic B", session.DeviceName);
    }

    [Fact]
    public async Task MaximumDurationUsesElapsedTimeEvenWhenOnlyOneSecondIsSaved()
    {
        var clock = new ManualClock();
        var environment = TestRecordingEnvironment.Create() with
        {
            Clock = clock,
            CreateVad = () => new ScriptedVad(_ => 0),
            Delay = async (_, cancellation) =>
            {
                await Task.Yield();
                cancellation.ThrowIfCancellationRequested();
                clock.Advance(TimeSpan.FromMinutes(120));
            }
        };
        var session = await RecordingSession.StartAsync(folder,
            new Source([new(new float[320000])], waitForStop: true), environment);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(result.Error);
        Assert.Equal(RecordingOutcome.AutomaticStop, result.Outcome);
        Assert.Equal(TimeSpan.FromMinutes(120), result.Elapsed);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Saved);
        Assert.Equal(TimeSpan.FromSeconds(19), result.Cut);
        Assert.True(result.NoSpeechDetected);
    }

    public void Dispose() => Directory.Delete(folder, true);
}
