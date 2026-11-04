using System.Collections.Concurrent;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public class BufferedRecordingLogTests
{
    [Fact]
    public async Task SlowSinkDoesNotBlockProducerAndOverflowIsBoundedAndReported()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = new ConcurrentQueue<RecordingLogEntry>();
        var clock = new ManualClock();
        var sessionId = Guid.NewGuid();
        var log = new BufferedRecordingLog(sessionId, clock, entry =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
            entries.Enqueue(entry);
        }, capacity: 2);
        try
        {
            var timestamp = clock.GetLocalNow();
            log.Write("First", "one");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromSeconds(1));
            log.Write("Second", "two");
            log.Write("Third", "three");
            for (int i = 0; i < 1000; i++) log.Write("Overflow", "omitted");
            clock.Advance(TimeSpan.FromSeconds(1));
            var completion = log.DisposeAsync().AsTask();
            Assert.False(completion.IsCompleted);
            release.Set();
            await completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(new[] { "First", "Second", "Third", "LogOverflowWarning" }, entries.Select(e => e.Operation));
            Assert.Equal(timestamp, entries.First().Timestamp);
            Assert.All(entries, entry => Assert.Equal(sessionId, entry.SessionId));
            Assert.Contains("1000件", entries.Last().Message);
        }
        finally
        {
            release.Set();
            await log.DisposeAsync();
        }
    }

    [Fact]
    public async Task SinkFailureDoesNotStopLaterEntriesOrCompletion()
    {
        var entries = new ConcurrentQueue<string>();
        await using (var log = new BufferedRecordingLog(Guid.NewGuid(), TimeProvider.System, entry =>
        {
            if (entry.Operation == "Fail") throw new IOException("Injected logging failure");
            entries.Enqueue(entry.Operation);
        }))
        {
            log.Write("Fail", "");
            log.Write("RecordingFinished", "");
        }
        Assert.Equal(new[] { "RecordingFinished" }, entries);
    }
}
