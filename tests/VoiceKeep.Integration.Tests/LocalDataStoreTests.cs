using System.Text.Json;
using VoiceKeep.Core;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public sealed class LocalDataStoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"voicekeep-data-{Guid.NewGuid():N}");
    private LocalDataStore Store => new(root);

    [Fact]
    public void PersistsSettingsAcrossInstancesAndBacksUpPreviousVersion()
    {
        Assert.Null(Store.LoadSettings());
        var first = new AppSettings(Path.Combine(root, "日本語の録音"), 10);
        var second = first with { SaveFolder = Path.Combine(root, "Other recordings") };
        Store.SaveSettings(first);
        Store.SaveSettings(second);
        Assert.Equal(second, Store.LoadSettings());
        using var backup = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "settings.json.bak")));
        Assert.Equal(first.SaveFolder, backup.RootElement.GetProperty("Settings").GetProperty("SaveFolder").GetString());
        Assert.Equal(10, backup.RootElement.GetProperty("Settings").GetProperty("SilenceThresholdSeconds").GetInt32());
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    [Fact]
    public void LoadsFiveSecondsForExistingSettingsWithoutAThreshold()
    {
        Directory.CreateDirectory(root);
        string previous = JsonSerializer.Serialize(new { Version = 1, Settings = new { SaveFolder = root } });
        string path = Path.Combine(root, "settings.json");
        File.WriteAllText(path, previous);
        var loaded = Assert.IsType<AppSettings>(Store.LoadSettings());
        Assert.Equal(root, loaded.SaveFolder);
        Assert.Equal(5, loaded.SilenceThresholdSeconds);
        Assert.Equal(previous, File.ReadAllText(path));
        var updated = loaded with { SilenceThresholdSeconds = 30 };
        Store.SaveSettings(updated);
        Assert.Equal(updated, Store.LoadSettings());
        Assert.Equal(previous, File.ReadAllText(path + ".bak"));
    }

    [Fact]
    public void RejectsUnsupportedThresholdWithoutOverwritingSettings()
    {
        var settings = new AppSettings(root, 10);
        Store.SaveSettings(settings);
        Assert.Throws<ArgumentOutOfRangeException>(() => Store.SaveSettings(settings with { SilenceThresholdSeconds = 9 }));
        Assert.Equal(settings, Store.LoadSettings());
    }

    [Fact]
    public void PersistsHistoryAndIgnoresDuplicateCompletion()
    {
        var first = Entry(DateTimeOffset.Now.AddHours(-1));
        var second = Entry(DateTimeOffset.Now);
        Store.AppendHistory(first);
        Store.AppendHistory(second);
        Store.AppendHistory(second);
        Assert.Equal(new[] { second, first }, Store.LoadHistory());
        Assert.True(File.Exists(Path.Combine(root, "history.json.bak")));
        // Deleted or moved audio remains visible in the history; it is not silently discarded.
        Assert.False(File.Exists(first.FilePath));
    }

    [Theory]
    [InlineData("settings.json", "{broken")]
    [InlineData("history.json", "{broken")]
    [InlineData("settings.json", "{\"Version\":2,\"Settings\":{\"SaveFolder\":\"C:\\\\Recordings\"}}")]
    [InlineData("history.json", "{\"Version\":2,\"Recordings\":[]}")]
    public void DoesNotOverwriteCorruptOrUnsupportedData(string file, string content)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, file);
        File.WriteAllText(path, content);
        Assert.ThrowsAny<Exception>(() =>
        {
            if (file == "settings.json") Store.SaveSettings(new AppSettings(root));
            else Store.AppendHistory(Entry(DateTimeOffset.Now));
        });
        Assert.Equal(content, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    [Fact]
    public void RejectsInvalidNewEntriesWithoutCreatingAHistoryFile()
    {
        Assert.Throws<ArgumentException>(() => Store.AppendHistory(Entry(DateTimeOffset.Now) with { Id = Guid.Empty }));
        Assert.Empty(Store.LoadHistory());
    }

    [Fact]
    public void SerializesConcurrentCompletions()
    {
        var store = Store;
        var entries = Enumerable.Range(0, 10).Select(_ => Entry(DateTimeOffset.Now)).ToArray();
        Parallel.ForEach(entries, store.AppendHistory);
        Assert.Equal(entries.Select(e => e.Id).Order(), store.LoadHistory().Select(e => e.Id).Order());
    }

    [Fact]
    public void FailedReplacementPreservesValidSettings()
    {
        Store.SaveSettings(new AppSettings(root));
        string path = Path.Combine(root, "settings.json");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => Store.SaveSettings(new AppSettings(Path.Combine(root, "Other"))));
            Assert.Equal(root, Store.LoadSettings()!.SaveFolder);
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    private RecordingHistoryEntry Entry(DateTimeOffset start) => new(Guid.NewGuid(), start, start.AddSeconds(40),
        TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(39), Path.Combine(root, $"{Guid.NewGuid():N}.opus"),
        4000, RecordingOutcome.ManualStop, null);

    public void Dispose()
    {
        if (!Directory.Exists(root)) return;
        foreach (string file in Directory.GetFiles(root)) File.Delete(file);
        Directory.Delete(root);
    }
}
