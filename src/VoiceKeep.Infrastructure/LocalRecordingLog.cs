using System.Text.Json;

namespace VoiceKeep.Infrastructure;

internal static class LocalRecordingLog
{
    private static readonly object Gate = new();
    private static DateOnly lastPruned;

    public static void Write(RecordingLogEntry entry)
    {
        try
        {
            lock (Gate)
            {
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoiceKeep", "logs");
                Directory.CreateDirectory(root);
                var now = entry.Timestamp;
                string path = Path.Combine(root, $"voicekeep-{now:yyyyMMdd}.jsonl");
                if (File.Exists(path) && new FileInfo(path).Length >= 2 * 1024 * 1024) File.Move(path, path + ".1", true);
                string level = entry.Operation.Contains("Error", StringComparison.Ordinal) ? "Error" :
                    entry.Operation.Contains("Warning", StringComparison.Ordinal) || entry.Operation.Contains("Recovery", StringComparison.Ordinal) ? "Warning" : "Information";
                string line = JsonSerializer.Serialize(new { entry.Timestamp, Level = level, entry.SessionId, entry.Operation, entry.Message });
                File.AppendAllText(path, line + Environment.NewLine);
                var today = DateOnly.FromDateTime(now.LocalDateTime);
                if (today != lastPruned)
                {
                    foreach (string file in Directory.EnumerateFiles(root, "voicekeep-*.jsonl*"))
                    {
                        string name = Path.GetFileName(file);
                        if (name.Length >= 18 && DateOnly.TryParseExact(name.AsSpan(10, 8), "yyyyMMdd", out var date) && date < today.AddDays(-7))
                            File.Delete(file);
                    }
                    lastPruned = today;
                }
            }
        }
        catch (Exception) { /* Logging failure must never break capture or finalization. No PCM is logged. */ }
    }
}
