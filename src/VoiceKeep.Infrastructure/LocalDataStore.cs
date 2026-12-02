using System.Text.Json;
using VoiceKeep.Core;

namespace VoiceKeep.Infrastructure;

/// <summary>Per-user local data. Same-directory atomic replacement keeps the previous valid file as a backup.</summary>
public sealed class LocalDataStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string directory;
    private readonly object gate = new();
    private sealed record SettingsDocument(int Version, AppSettings Settings);
    private sealed record HistoryDocument(int Version, List<RecordingHistoryEntry> Recordings);

    public LocalDataStore(string? directory = null) => this.directory = Path.GetFullPath(directory ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoiceKeep"));

    public AppSettings? LoadSettings()
    {
        lock (gate)
        {
            string path = Path.Combine(directory, "settings.json");
            if (!File.Exists(path)) return null;
            var doc = Read<SettingsDocument>(path);
            if (doc.Version != 1 || doc.Settings is null || string.IsNullOrWhiteSpace(doc.Settings.SaveFolder) ||
                !Path.IsPathFullyQualified(doc.Settings.SaveFolder) || !SilenceThreshold.Options.Contains(doc.Settings.SilenceThresholdSeconds))
                throw new InvalidDataException("保存設定の形式が不正です。元のファイルは保持されています。");
            return doc.Settings;
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(settings.SaveFolder) || !Path.IsPathFullyQualified(settings.SaveFolder))
                throw new ArgumentException("保存先は絶対パスで指定してください。", nameof(settings));
            SilenceThreshold.Validate(settings.SilenceThresholdSeconds);
            _ = LoadSettings(); // Never overwrite corrupt or newer-version user data.
            Write("settings.json", new SettingsDocument(1, settings));
        }
    }

    public IReadOnlyList<RecordingHistoryEntry> LoadHistory()
    {
        lock (gate)
        {
            string path = Path.Combine(directory, "history.json");
            if (!File.Exists(path)) return Array.Empty<RecordingHistoryEntry>();
            var doc = Read<HistoryDocument>(path);
            if (doc.Version != 1 || doc.Recordings is null ||
                doc.Recordings.Any(e => !IsValid(e)) ||
                doc.Recordings.Select(e => e.Id).Distinct().Count() != doc.Recordings.Count)
                throw new InvalidDataException("録音履歴の形式が不正です。元のファイルは保持されています。");
            return doc.Recordings.OrderByDescending(e => e.StartedAt).ToArray();
        }
    }

    public void AppendHistory(RecordingHistoryEntry entry)
    {
        lock (gate)
        {
            if (!IsValid(entry)) throw new ArgumentException("録音履歴の値が不正です。", nameof(entry));
            var history = LoadHistory().ToList();
            if (history.Any(e => e.Id == entry.Id)) return; // Finalization may be observed twice during shutdown.
            history.Add(entry);
            Write("history.json", new HistoryDocument(1, history));
        }
    }

    private static bool IsValid(RecordingHistoryEntry? e) => e is not null && e.Id != Guid.Empty &&
        !string.IsNullOrWhiteSpace(e.FilePath) && Path.IsPathFullyQualified(e.FilePath) && e.FileSize >= 0 &&
        e.Elapsed >= TimeSpan.Zero && e.Saved >= TimeSpan.Zero && e.Cut >= TimeSpan.Zero && Enum.IsDefined(e.Outcome);

    private static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json)
        ?? throw new InvalidDataException("ローカルデータが空です。元のファイルは保持されています。");

    private void Write<T>(string fileName, T value)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, fileName);
        string temp = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path, false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
