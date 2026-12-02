namespace VoiceKeep.Core;

public sealed record AppSettings(string SaveFolder, int SilenceThresholdSeconds = SilenceThreshold.DefaultSeconds);

public enum RecordingOutcome { ManualStop, AutomaticStop, Error }

public sealed record RecordingHistoryEntry(
    Guid Id,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    TimeSpan Elapsed,
    TimeSpan Saved,
    TimeSpan Cut,
    string FilePath,
    long FileSize,
    RecordingOutcome Outcome,
    string? Error);
