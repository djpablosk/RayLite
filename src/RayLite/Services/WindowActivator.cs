using RayLite.Native;

namespace RayLite.Services;

/// <summary>Brings an existing top-level window to the foreground, restoring it first if minimized.</summary>
internal static class WindowActivator
{
    /// <summary>True for a window that is visible or minimized (hidden tray-only windows are not reused).</summary>
    public static bool IsReusable(IntPtr hwnd)
        => hwnd != IntPtr.Zero && (NativeMethods.IsIconic(hwnd) || NativeMethods.IsWindowVisible(hwnd));

    public static void Activate(IntPtr hwnd)
    {
        if (NativeMethods.IsIconic(hwnd))
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);

        // Windows only grants foreground rights to the thread that owns the current foreground window.
        // Attaching our input queue to it for the duration of the call makes SetForegroundWindow succeed.
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        uint foregroundThread = foreground == IntPtr.Zero ? 0 : NativeMethods.GetWindowThreadProcessId(foreground, out _);
        uint currentThread = NativeMethods.GetCurrentThreadId();

        bool attached = foregroundThread != 0 && foregroundThread != currentThread &&
                        NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);

        NativeMethods.SetForegroundWindow(hwnd);

        if (attached) NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
    }
}
