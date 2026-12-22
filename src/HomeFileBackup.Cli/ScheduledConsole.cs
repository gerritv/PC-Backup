using System.Runtime.InteropServices;

internal static class ScheduledConsole
{
    private const int HideWindow = 0;

    public static void Hide()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var consoleWindow = GetConsoleWindow();
        if (consoleWindow != IntPtr.Zero)
            ShowWindow(consoleWindow, HideWindow);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr windowHandle, int command);
}
