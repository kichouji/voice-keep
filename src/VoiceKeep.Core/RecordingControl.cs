namespace VoiceKeep.Core;

public sealed class RecordingControlException(string message) : InvalidOperationException(message);

public sealed record RecordingStatus(string State, Guid? SessionId, double ElapsedSeconds,
    int? ScheduledStopMinutes, string? Error);

public sealed record RecordingCompletion(RecordingHistoryEntry? Recording, string? Error, string? HistoryError);

public interface IRecordingControl
{
    RecordingStatus GetStatus();
    Task<RecordingStatus> StartAsync(Guid requestId);
    Task<RecordingCompletion> StopAsync(Guid sessionId);
    IReadOnlyList<RecordingHistoryEntry> ListRecordings(int offset, int limit);
}
