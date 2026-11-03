using System;
using System.Diagnostics;
using System.IO;
using VoiceKeep.Infrastructure;
using VoiceKeep.Mcp;

namespace VoiceKeep.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool mcp = false;
        string? directory = null;
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--mcp": mcp = true; break;
                    case "--mcp-host": break;
                    case "--data-directory" when i + 1 < args.Length: directory = Path.GetFullPath(args[++i]); break;
                    default: throw new ArgumentException("未対応の起動引数です。");
                }
            }
            if (mcp)
            {
                var client = new LocalControlPipeClient(LocalControlProtocol.PipeName(directory), () => LaunchDesktop(directory));
                McpHost.RunAsync(client.CallAsync).GetAwaiter().GetResult();
            }
            else
            {
                var app = new App();
                app.InitializeComponent();
                app.Run();
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("VoiceKeep: " + ex.Message);
            return 1;
        }
    }

    private static void LaunchDesktop(string? directory)
    {
        string executable = Environment.ProcessPath ?? throw new IOException("実行ファイルの場所を取得できません。");
        // ShellExecute starts the desktop independently, without inheriting the MCP standard
        // handles. Redirecting only the child's stdio is insufficient on Windows because other
        // inheritable handles can still be inherited by CreateProcess.
        var info = new ProcessStartInfo(executable) { UseShellExecute = true };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        info.ArgumentList.Add("--mcp-host");
        if (directory is not null) { info.ArgumentList.Add("--data-directory"); info.ArgumentList.Add(directory); }
        using var process = Process.Start(info) ?? throw new IOException("VoiceKeep本体を起動できません。");
    }
}
