using System.ComponentModel;
using System.Runtime.InteropServices;

namespace HomeFileBackup.Core;

public static class RepositorySpace
{
    public static long GetAvailableBytes(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Repository free-space reporting requires Windows.");
        var existingPath = Path.GetFullPath(path);
        while (!Directory.Exists(existingPath))
            existingPath = Path.GetDirectoryName(existingPath) ?? throw new DirectoryNotFoundException(path);
        if (!GetDiskFreeSpaceEx(existingPath, out var available, out _, out _))
            throw new IOException($"Could not query free space for '{path}': {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        return checked((long)available);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong availableBytes, out ulong totalBytes, out ulong totalFreeBytes);
}
