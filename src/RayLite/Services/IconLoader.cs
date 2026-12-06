using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RayLite.Models;
using RayLite.Native;

namespace RayLite.Services;

/// <summary>
/// Native icon extraction with a small bounded cache (only visible results are loaded).
/// Packaged apps use IShellItemImageFactory; classic files use ExtractAssociatedIcon; commands use stock/glyph icons.
/// </summary>
internal static class IconLoader
{
    private const int MaxCacheEntries = 96;
    private const int IconSize = 32;
    private const uint SIIGBF_ICONONLY = 0x00000004;

    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, ImageSource?> CommandIcons = new();

    private static readonly string PackagedAppFallback =
        Path.Combine(Environment.SystemDirectory, "ApplicationFrameHost.exe");

    public static ImageSource? Get(IndexEntry entry)
    {
        switch (entry.Kind)
        {
            case EntryKind.SystemCommand:
                return GetCommandIcon(entry.Path);

            case EntryKind.UwpApp:
                // Path is the AUMID. Fall back to the generic host icon only if the shell can't provide one.
                return GetCached("aumid:" + entry.Path,
                    () => LoadPackagedAppIcon(entry.Path) ?? Extract(PackagedAppFallback));

            case EntryKind.Folder:
                return GetCached("<folder>", () => Extract(entry.Path));

            case EntryKind.Application:
                return GetCached(entry.Path, () => Extract(entry.Path));

            default:
                string ext = Path.GetExtension(entry.Path);
                string key = ext.Length == 0 ? "<noext>"
                    : ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                      ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                      ext.Equals(".ico", StringComparison.OrdinalIgnoreCase) ||
                      ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
                        ? entry.Path
                        : ext;
                return GetCached(key, () => Extract(entry.Path));
        }
    }

    private static ImageSource? GetCached(string key, Func<ImageSource?> load)
    {
        if (Cache.TryGetValue(key, out ImageSource? cached)) return cached;

        ImageSource? icon = load();
        if (Cache.Count >= MaxCacheEntries) Cache.Clear();
        Cache[key] = icon;
        return icon;
    }

    private static ImageSource? Extract(string path)
    {
        var buffer = new StringBuilder(path, Math.Max(1024, path.Length + 1));
        ushort index = 0;
        IntPtr handle = NativeMethods.ExtractAssociatedIconW(IntPtr.Zero, buffer, ref index);
        return FromIconHandle(handle);
    }

    /// <summary>Converts (and always destroys) an HICON.</summary>
    private static ImageSource? FromIconHandle(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return null;

        try
        {
            BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(IconSize, IconSize));
            source.Freeze();
            return source;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or COMException)
        {
            return null;
        }
        finally
        {
            NativeMethods.DestroyIcon(handle);
        }
    }

    // ---- Packaged (UWP / MSIX / Store) apps ----

    /// <summary>
    /// Resolves shell:AppsFolder\AUMID to its IShellItemImageFactory and requests a 32x32 icon-only bitmap.
    /// The HBITMAP is copied into a frozen WPF bitmap and then deleted; the COM object is released. Returns null on any failure.
    /// </summary>
    private static ImageSource? LoadPackagedAppIcon(string aumid)
    {
        IShellItemImageFactory? factory = null;
        IntPtr hbitmap = IntPtr.Zero;

        try
        {
            Guid iid = typeof(IShellItemImageFactory).GUID;
            NativeMethods.SHCreateItemFromParsingName("shell:AppsFolder\\" + aumid, IntPtr.Zero, ref iid, out factory);
            if (factory == null) return null;

            int hr = factory.GetImage(new NativeSize { cx = IconSize, cy = IconSize }, SIIGBF_ICONONLY, out hbitmap);
            if (hr != 0 || hbitmap == IntPtr.Zero) return null;

            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                hbitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException
                                       or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            if (hbitmap != IntPtr.Zero) NativeMethods.DeleteObject(hbitmap);
            if (factory != null) Marshal.ReleaseComObject(factory);
        }
    }

    // ---- System command icons: stock shell icon when Windows has one, otherwise a native-font glyph ----

    private static ImageSource? GetCommandIcon(string id)
    {
        if (CommandIcons.TryGetValue(id, out ImageSource? cached)) return cached;

        ImageSource? icon = null;
        SystemCommandDef? command = SystemCommandService.Find(id);
        if (command != null)
        {
            if (command.StockIconId is int siid) icon = LoadStockIcon(siid);
            icon ??= RenderGlyph(command.Glyph, command.GlyphColor);
        }

        CommandIcons[id] = icon; // at most five tiny entries
        return icon;
    }

    private static ImageSource? LoadStockIcon(int siid)
    {
        try
        {
            var info = new NativeMethods.SHSTOCKICONINFO
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.SHSTOCKICONINFO>(),
                szPath = string.Empty
            };

            return NativeMethods.SHGetStockIconInfo(siid, NativeMethods.SHGSI_ICON, ref info) == 0
                ? FromIconHandle(info.hIcon)
                : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Vector glyph from the Segoe MDL2 Assets system font (no bitmap assets, no System.Drawing).</summary>
    private static ImageSource? RenderGlyph(string glyph, Color color)
    {
        try
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();

            var text = new FormattedText(
                glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe MDL2 Assets"), IconSize, brush, 1.0);

            Geometry geometry = text.BuildGeometry(new Point(0, 0));
            if (geometry.IsEmpty()) return null;
            if (geometry.CanFreeze) geometry.Freeze();

            var drawing = new GeometryDrawing(brush, null, geometry);
            drawing.Freeze();

            var image = new DrawingImage(drawing);
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
