using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mamag.Language.Tests;

internal static class WindowsDeleteAccessProbe
{
    public static SafeFileHandle Open(string path)
    {
        const uint deleteAccess = 0x00010000;
        const uint openExisting = 3;
        var handle = OpenWindowsFile(path, deleteAccess, FileShare.Read | FileShare.Write | FileShare.Delete,
            IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;

        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new IOException("Could not acquire the publisher's DELETE access for the sharing test.", new Win32Exception(error));
    }

    [DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle OpenWindowsFile(string path, uint access, FileShare sharing, IntPtr security,
        uint disposition, uint flags, IntPtr template);
}
