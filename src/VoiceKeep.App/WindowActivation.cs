using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using VoiceKeep.Infrastructure;

namespace VoiceKeep.App;

internal static class WindowActivation
{
    internal const string RequestMethod = "activate_window";

    internal static bool TryRequest(string pipeName)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            pipe.Connect(2000);
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint processId))
                AllowSetForegroundWindow(processId);

            // OnStartup holds the dispatcher thread. The round trip runs without its synchronization context.
            return Task.Run(async () =>
            {
                await LocalControlProtocol.WriteAsync(pipe, new ControlRequest(RequestMethod),
                    LocalControlProtocol.MaximumRequestBytes, timeout.Token);
                var reply = await LocalControlProtocol.ReadAsync<ControlReply>(pipe,
                    LocalControlProtocol.MaximumReplyBytes, timeout.Token);
                return reply.Error is null;
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException
            or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return false;
        }
    }

    internal static void FlashTaskbar(nint handle)
    {
        const uint flashTray = 2;
        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Handle = handle,
            Flags = flashTray,
            Count = 3
        };
        FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public nint Handle;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
