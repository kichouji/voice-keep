using System.Threading.Channels;

namespace VoiceKeep.Infrastructure;

internal sealed record RecordingLogEntry(DateTimeOffset Timestamp, Guid SessionId, string Operation, string Message);

/// <summary>Disk I/O must never delay capture, processing, or the watchdog.</summary>
internal sealed class BufferedRecordingLog : IAsyncDisposable
{
    private readonly Channel<RecordingLogEntry> queue;
    private readonly Action<RecordingLogEntry> sink;
    private readonly TimeProvider clock;
    private readonly Guid sessionId;
    private readonly Task worker;
    private long dropped;

    public BufferedRecordingLog(Guid sessionId, TimeProvider clock, Action<RecordingLogEntry> sink, int capacity = 256)
    {
        this.sessionId = sessionId;
        this.clock = clock;
        this.sink = sink;
        queue = Channel.CreateBounded<RecordingLogEntry>(new BoundedChannelOptions(capacity)
        { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
        worker = Task.Run(WriteAsync);
    }

    public void Write(string operation, string message)
    {
        // Only diagnostic entries may be omitted on overflow; audio uses its own fatal-on-full queue.
        if (!queue.Writer.TryWrite(new(clock.GetLocalNow(), sessionId, operation, message)))
            Interlocked.Increment(ref dropped);
    }

    private void Persist(RecordingLogEntry entry)
    {
        try { sink(entry); }
        catch (Exception) { /* Diagnostic failures must not affect recording. */ }
    }

    private async Task WriteAsync()
    {
        await foreach (var entry in queue.Reader.ReadAllAsync()) Persist(entry);
        long count = Interlocked.Read(ref dropped);
        if (count > 0)
            Persist(new(clock.GetLocalNow(), sessionId, "LogOverflowWarning", $"診断ログの待機上限を超えたため{count}件を省略しました。音声キューとは別の上限です。"));
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        await worker;
    }
}
