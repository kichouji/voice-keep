using System.Text.Json;

namespace VoiceKeep.Infrastructure;

internal static class LocalRecordingLog
{
    private static readonly object Gate = new();
    private static DateOnly lastPruned;

    public static void Write(Guid session, string operation, string message)
    {
        try
        {
            lock (Gate)
            {
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoiceKeep", "logs");
                Directory.CreateDirectory(root);
                var now = DateTimeOffset.Now;
                string path = Path.Combine(root, $"voicekeep-{now:yyyyMMdd}.jsonl");
                if (File.Exists(path) && new FileInfo(path).Length >= 2 * 1024 * 1024) File.Move(path, path + ".1", true);
                string level = operation.Contains("Error", StringComparison.Ordinal) ? "Error" :
                    operation.Contains("Warning", StringComparison.Ordinal) || operation.Contains("Recovery", StringComparison.Ordinal) ? "Warning" : "Information";
                string line = JsonSerializer.Serialize(new { Timestamp = now, Level = level, SessionId = session, Operation = operation, Message = message });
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
