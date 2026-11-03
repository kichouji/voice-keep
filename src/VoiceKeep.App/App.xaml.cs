using System.Windows;
using System.Threading;
using System;
using System.IO;

namespace VoiceKeep.App;

public partial class App : Application
{
    private Mutex? instance;
    private bool ownsInstance;
    internal static string? DataDirectory { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Allows UI verification against disposable fixtures without touching real user data.
        if (e.Args.Length == 2 && e.Args[0] == "--data-directory") DataDirectory = Path.GetFullPath(e.Args[1]);
        instance = new Mutex(false, @"Local\VoiceKeep.Desktop");
        try { ownsInstance = instance.WaitOne(0); }
        catch (AbandonedMutexException) { ownsInstance = true; }
        if (!ownsInstance)
        {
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
