using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using VoiceKeep.Infrastructure;
using VoiceKeep.Core;
using Forms = System.Windows.Forms;

namespace VoiceKeep.App;

public partial class MainWindow : Window
{
    private RecordingSession? session;
    private bool busy, allowClose;
    private bool exiting;
    private readonly LocalDataStore store = new(App.DataDirectory);
    private readonly Forms.NotifyIcon tray;
    private readonly Forms.ContextMenuStrip trayMenu;
    private readonly Forms.ToolStripMenuItem exitMenu;
    private HistoryWindow? historyWindow;
    private Task operation = Task.CompletedTask;
    private Task observation = Task.CompletedTask;
    private string folder = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
    private string? lastFile;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    public MainWindow()
    {
        InitializeComponent();
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        FolderText.Text = folder;
        try
        {
            folder = store.LoadSettings()?.SaveFolder ?? folder;
            FolderText.Text = folder;
        }
        catch (Exception ex) { ShowError("保存設定を読み込めませんでした: " + ex.Message); }
        trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add("メイン画面を開く", null, (_, _) => Dispatcher.Invoke(RestoreWindow));
        trayMenu.Items.Add("録音履歴", null, (_, _) => Dispatcher.Invoke(ShowHistory));
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        exitMenu = new Forms.ToolStripMenuItem("終了");
        exitMenu.Click += (_, _) => Dispatcher.InvokeAsync(ExitAsync);
        trayMenu.Items.Add(exitMenu);
        tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application, Text = "Voice Keep · 待機中", ContextMenuStrip = trayMenu, Visible = true
        };
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreWindow);
        tray.BalloonTipClicked += (_, _) => Dispatcher.Invoke(RestoreWindow);
        timer.Tick += (_, _) =>
        {
            if (session is null) return;
            TimeText.Text = session.Elapsed.ToString(@"hh\:mm\:ss");
            LevelMeter.Value = session.Level;
            DeviceText.Text = session.DeviceName;
            tray.Text = "Voice Keep · 録音中 " + TimeText.Text;
        };
        timer.Start();
        Loaded += async (_, _) =>
        {
            string inspectedFolder = folder;
            try
            {
                var incomplete = await Task.Run(() => IncompleteRecordings.Find(inspectedFolder));
                if (incomplete.Count > 0 && inspectedFolder == folder && session is null && !busy && !exiting && StateText.Text == "待機中")
                    ResultText.Text = $"未完了の録音が{incomplete.Count}件あります。\n元のファイルは保存先に保持しています。";
            }
            catch (Exception ex) { ShowError("未完了の録音を確認できませんでした: " + ex.Message); }
        };
    }

    private async void RecordClick(object sender, RoutedEventArgs e)
    {
        if (busy || exiting) return;
        operation = ToggleRecordingAsync();
        await operation;
    }

    private async Task ToggleRecordingAsync()
    {
        busy = true;
        RecordButton.IsEnabled = false;
        FolderButton.IsEnabled = false;
        if (session is not null)
        {
            StateText.Text = "録音停止処理中";
            await session.StopAsync(); // ObserveCompletion updates the UI after finalization.
            await observation;
            return;
        }
        StateText.Text = "録音開始処理中";
        OpenButton.IsEnabled = false;
        try
        {
            var started = await RecordingSession.StartAsync(folder);
            session = started;
            DeviceText.Text = started.DeviceName;
            StateText.Text = "録音中";
            RecordButton.Content = "録音を停止";
            RecordButton.IsEnabled = true;
            ResultText.Text = "録音中です。マイクの音声は取得しません。";
            busy = false;
            observation = ObserveCompletion(started);
        }
        catch (Exception ex) { ShowError(ex.Message); Notify("録音を開始できませんでした", ex.Message, true); ResetControls(); }
    }

    private async Task ObserveCompletion(RecordingSession active)
    {
        try { await HandleCompletion(active); }
        catch (Exception ex)
        {
            session = null;
            ShowError("録音の終了処理に失敗しました: " + ex.Message);
            Notify("録音終了エラー", ex.Message, true);
            ResetControls();
        }
    }

    private async Task HandleCompletion(RecordingSession active)
    {
        var result = await active.Completion;
        busy = true;
        RecordButton.IsEnabled = false;
        FolderButton.IsEnabled = false;
        lastFile = result.FilePath;
        OpenButton.IsEnabled = lastFile is not null;
        TimeText.Text = result.Elapsed.ToString(@"hh\:mm\:ss");
        LevelMeter.Value = 0;
        StateText.Text = result.Error is null ? "保存しました" : "エラー";
        string? historyError = null;
        if (lastFile is not null)
        {
            try { await Task.Run(() => store.AppendHistory(result.ToHistoryEntry())); }
            catch (Exception ex) { historyError = "録音は保存しましたが、履歴を保存できませんでした: " + ex.Message; }
        }
        ResultText.Text = (result.Error is null ? "" : result.Error + "\n") +
            (lastFile is null ? "ファイルの確定に失敗しました。" : $"{Path.GetFileName(lastFile)}\n保存 {result.Saved:hh\\:mm\\:ss} · カット {result.Cut:hh\\:mm\\:ss}") +
            (historyError is null ? "" : "\n" + historyError);
        if (historyError is not null) StateText.Text = "エラー";
        if (result.Error is not null || historyError is not null)
            Notify("録音・保存エラー", result.Error ?? historyError!, true);
        else if (result.Outcome == RecordingOutcome.AutomaticStop)
            Notify("録音を自動停止しました", "最大120分に達したため、録音を停止して保存しました。", false);
        if (historyWindow is not null) await historyWindow.RefreshAsync();
        session = null;
        tray.Text = "Voice Keep · 待機中";
        ResetControls();
    }

    private void ResetControls()
    {
        busy = false;
        RecordButton.Content = "録音を開始";
        RecordButton.IsEnabled = !exiting;
        FolderButton.IsEnabled = !exiting;
    }

    private void ShowError(string message) { StateText.Text = "エラー"; ResultText.Text = message; }

    private void RestoreWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void Notify(string title, string message, bool error)
    {
        try
        {
            tray.ShowBalloonTip(8000, title, message.Length > 500 ? message[..500] : message,
                error ? Forms.ToolTipIcon.Error : Forms.ToolTipIcon.Info);
        }
        catch (Exception ex) { Trace.WriteLine("Windows notification failed: " + ex.Message); }
    }

    private void HistoryClick(object sender, RoutedEventArgs e) => ShowHistory();
    private void ShowHistory()
    {
        if (exiting) return;
        RestoreWindow();
        if (historyWindow is null)
        {
            historyWindow = new HistoryWindow(store) { Owner = this };
            historyWindow.Closed += (_, _) => historyWindow = null;
        }
        historyWindow.Show();
        historyWindow.Activate();
    }

    private void LicensesClick(object sender, RoutedEventArgs e)
    {
        var assembly = typeof(MainWindow).Assembly;
        var text = new StringBuilder();
        foreach (string name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("VoiceKeep.Licenses.")).Order())
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            text.AppendLine(name).AppendLine(reader.ReadToEnd()).AppendLine();
        }
        new Window
        {
            Owner = this, Title = "ライセンス・第三者通知", Width = 760, Height = 560,
            Content = new System.Windows.Controls.TextBox
            {
                Text = text.ToString(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto, Margin = new Thickness(16)
            }
        }.ShowDialog();
    }

    private async void FolderClick(object sender, RoutedEventArgs e)
    {
        if (busy || session is not null || exiting) return;
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "録音の保存先", InitialDirectory = folder };
        if (picker.ShowDialog(this) != true) return;
        operation = ChangeFolderAsync(picker.FolderName);
        await operation;
    }

    private async Task ChangeFolderAsync(string selectedFolder)
    {
        busy = true;
        RecordButton.IsEnabled = false;
        FolderButton.IsEnabled = false;
        try
        {
            await Task.Run(() => store.SaveSettings(new AppSettings(selectedFolder)));
            folder = selectedFolder;
            FolderText.Text = folder;
        }
        catch (Exception ex) { ShowError("保存先の設定を保存できませんでした: " + ex.Message); }
        finally { ResetControls(); }
    }

    private void OpenClick(object sender, RoutedEventArgs e)
    {
        if (lastFile is null) return;
        try { Process.Start(new ProcessStartInfo(lastFile) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError("録音を開けませんでした: " + ex.Message); }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        Hide();
    }

    private async void ExitClick(object sender, RoutedEventArgs e) => await ExitAsync();

    private async Task ExitAsync()
    {
        if (exiting) return;
        exiting = true;
        RecordButton.IsEnabled = false;
        FolderButton.IsEnabled = false;
        exitMenu.Enabled = false;
        await operation;
        if (session is not null) StateText.Text = "録音停止処理中";
        if (session is not null) await session.StopAsync();
        await observation;
        allowClose = true;
        timer.Stop();
        tray.Visible = false;
        tray.Dispose();
        trayMenu.Dispose();
        Close();
        Application.Current.Shutdown();
    }
}
