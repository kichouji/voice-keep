using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VoiceKeep.Infrastructure;

internal static class WindowsRecordingGuards
{
    public static long AvailableBytes(string folder)
    {
        if (!GetDiskFreeSpaceEx(folder, out ulong available, out _, out _))
            throw new IOException("保存先の空き容量を確認できません。", new Win32Exception(Marshal.GetLastWin32Error()));
        return checked((long)available);
    }

    internal sealed class SleepRequest : IDisposable
    {
        private readonly SafeFileHandle handle;
        private int disposed;

        public SleepRequest()
        {
            var reason = new ReasonContext { Version = 0, Flags = 1, Reason = "Voice Keepで音声を録音中です。" };
            handle = PowerCreateRequest(ref reason);
            if (handle.IsInvalid)
            {
                int code = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(code, "録音中のスリープ抑止を開始できませんでした。");
            }
            if (!PowerSetRequest(handle, 1))
            {
                int code = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(code, "録音中のスリープ抑止を開始できませんでした。");
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try
            {
                if (!PowerClearRequest(handle, 1))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "スリープ抑止の解除に失敗しました。");
            }
            finally { handle.Dispose(); }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext reason);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle handle, int requestType);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle handle, int requestType);
}
