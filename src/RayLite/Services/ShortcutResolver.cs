using System.Runtime.InteropServices;
using System.Text;
using RayLite.Native;

namespace RayLite.Services;

/// <summary>Resolves a Start Menu .lnk to the .exe it launches. Runs only when a launch needs it.</summary>
internal static class ShortcutResolver
{
    private const uint STGM_READ = 0;
    private const int MaxPath = 260;

    /// <summary>Returns the target .exe path when it exists; otherwise null.</summary>
    public static string? ResolveExecutable(string lnkPath)
    {
        object? link = null;
        try
        {
            link = new ShellLinkCoClass();
            ((IPersistFile)link).Load(lnkPath, STGM_READ);

            var target = new StringBuilder(MaxPath);
            ((IShellLinkW)link).GetPath(target, target.Capacity, IntPtr.Zero, 0);

            string path = target.ToString();
            return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (link != null) Marshal.ReleaseComObject(link);
        }
    }
}
