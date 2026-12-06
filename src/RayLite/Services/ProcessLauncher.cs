using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using RayLite.Models;

namespace RayLite.Services;

internal static class ProcessLauncher
{
    /// <summary>
    /// Opens an entry. Unless <paramref name="alwaysNewInstance"/> is set, a classic application that is already running
    /// is brought to the foreground instead of starting a second copy.
    /// </summary>
    public static bool Open(IndexEntry entry, bool alwaysNewInstance)
    {
        if (entry.Kind == EntryKind.SystemCommand)
            return SystemCommandService.Execute(entry.Path);

        try
        {
            if (!alwaysNewInstance && entry.Kind == EntryKind.Application && TryActivateRunningInstance(entry.Path))
                return true;

            ProcessStartInfo psi = entry.Kind == EntryKind.UwpApp
                ? new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\" + entry.Path) { UseShellExecute = true }
                : new ProcessStartInfo(entry.Path) { UseShellExecute = true };

            if (entry.Kind == EntryKind.Application && entry.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                psi.WorkingDirectory = Path.GetDirectoryName(entry.Path) ?? string.Empty;

            using Process? process = Process.Start(psi);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Finds a running process whose main module is the launch target and whose main window is visible or minimized.
    /// Processes that cannot be inspected (elevated, other users) are skipped, so the app simply launches normally.
    /// </summary>
    private static bool TryActivateRunningInstance(string path)
    {
        string? target = path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            ? ShortcutResolver.ResolveExecutable(path)
            : path;

        if (target == null || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;

        Process[] candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(target));
        try
        {
            foreach (Process candidate in candidates)
            {
                try
                {
                    IntPtr hwnd = candidate.MainWindowHandle;
                    if (!WindowActivator.IsReusable(hwnd)) continue;

                    string? file = candidate.MainModule?.FileName;
                    if (file == null || !string.Equals(file, target, StringComparison.OrdinalIgnoreCase)) continue;

                    WindowActivator.Activate(hwnd);
                    return true;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // Access denied or the process exited: try the next candidate.
                }
            }
        }
        finally
        {
            foreach (Process candidate in candidates) candidate.Dispose();
        }

        return false;
    }
}
