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
        ownsInstance = TryAcquire(instance);
        if (!ownsInstance)
        {
            // A manual launch may take ownership if the first instance exited during the handoff.
            ownsInstance = Array.IndexOf(e.Args, "--mcp-host") < 0 &&
                !WindowActivation.TryRequest(pipeName) && TryAcquire(instance);
            if (!ownsInstance)
            {
                Shutdown();
                return;
            }
        }
        base.OnStartup(e);
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private static bool TryAcquire(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (ownsInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
