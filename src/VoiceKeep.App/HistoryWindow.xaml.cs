using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VoiceKeep.Core;
using VoiceKeep.Infrastructure;

namespace VoiceKeep.App;

public partial class HistoryWindow : Window
{
    private readonly LocalDataStore store;
    private bool loading;
    public HistoryWindow(LocalDataStore store)
    {
        this.store = store;
        InitializeComponent();
        Loaded += async (_, _) => await RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (loading) return;
        loading = true;
        try
        {
            var entries = await Task.Run(store.LoadHistory);
            HistoryGrid.ItemsSource = entries.Select(e => new HistoryRow(e)).ToArray();
            MessageText.Text = entries.Count == 0 ? "録音履歴はまだありません。" : $"{entries.Count}件 · ダブルクリックで再生できます。";
        }
        catch (Exception ex) { MessageText.Text = "履歴を読み込めませんでした: " + ex.Message; }
        finally { loading = false; }
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OpenSelectedButton is not null) OpenSelectedButton.IsEnabled = HistoryGrid.SelectedItem is HistoryRow;
        if (OpenFolderButton is not null) OpenFolderButton.IsEnabled = HistoryGrid.SelectedItem is HistoryRow;
    }
    private void OpenDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element && ItemsControl.ContainerFromElement(HistoryGrid, element) is DataGridRow)
            OpenSelected();
    }
    private void OpenClick(object sender, RoutedEventArgs e) => OpenSelected();
    private void OpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is not HistoryRow selected) return;
        try
        {
            string path = selected.Entry.FilePath;
            string? folder = Path.GetDirectoryName(path);
            if (folder is null || !Directory.Exists(folder))
                throw new DirectoryNotFoundException("保存フォルダーが移動または削除されています。");
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true, Arguments = $"/select,\"{path}\"" });
            else
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            MessageText.Text = "保存フォルダーを開きました。";
        }
        catch (Exception ex) { MessageText.Text = "保存場所を開けませんでした: " + ex.Message; }
    }
    private void OpenSelected()
    {
        if (HistoryGrid.SelectedItem is not HistoryRow selected) return;
        try
        {
            if (!File.Exists(selected.Entry.FilePath)) throw new FileNotFoundException("録音ファイルが移動または削除されています。");
            Process.Start(new ProcessStartInfo(selected.Entry.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageText.Text = "録音を開けませんでした: " + ex.Message; }
    }

    private sealed record HistoryRow(RecordingHistoryEntry Entry)
    {
        public string Started => Entry.StartedAt.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss");
        public string Elapsed => Entry.Elapsed.ToString(@"hh\:mm\:ss");
        public string Saved => Entry.Saved.ToString(@"hh\:mm\:ss");
        public string Cut => Entry.Cut.ToString(@"hh\:mm\:ss");
        public string Size => Entry.FileSize < 1024 * 1024 ? $"{Entry.FileSize / 1024d:0.0} KB" : $"{Entry.FileSize / 1048576d:0.0} MB";
        public string FileName => Path.GetFileName(Entry.FilePath);
        public string Outcome => Entry.Outcome switch { RecordingOutcome.AutomaticStop => "自動停止", RecordingOutcome.Error => "エラー", _ => "正常終了" };
        public string Availability => File.Exists(Entry.FilePath) ? "保存済み" : "見つかりません";
    }
}
