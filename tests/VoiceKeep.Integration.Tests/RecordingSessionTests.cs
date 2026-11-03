using VoiceKeep.Core;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public class RecordingSessionTests
{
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
            var session = await RecordingSession.StartAsync(folder, new GeneratedCapture(fail), TestRecordingEnvironment.Create());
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
