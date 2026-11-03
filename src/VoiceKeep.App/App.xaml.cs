using System.Windows;
using System.Threading;
using System;
using System.IO;
using VoiceKeep.Infrastructure;

namespace VoiceKeep.App;

public partial class App : Application
{
    private Mutex? instance;
    private bool ownsInstance;
    internal static string? DataDirectory { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Allows UI verification against disposable fixtures without touching real user data.
        int dataIndex = Array.IndexOf(e.Args, "--data-directory");
        if (dataIndex >= 0 && dataIndex + 1 < e.Args.Length) DataDirectory = Path.GetFullPath(e.Args[dataIndex + 1]);
        string pipeName = LocalControlProtocol.PipeName(DataDirectory);
        instance = new Mutex(false, pipeName == LocalControlProtocol.PipeName() ? @"Local\VoiceKeep.Desktop" : @"Local\" + pipeName);
        try { ownsInstance = instance.WaitOne(0); }
        catch (AbandonedMutexException) { ownsInstance = true; }
        if (!ownsInstance)
        {
            if (!Array.Exists(e.Args, arg => arg == "--mcp-host"))
                MessageBox.Show("Voice Keepは既に起動しています。タスクトレイのアイコンから開いてください。", "Voice Keep");
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (ownsInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
