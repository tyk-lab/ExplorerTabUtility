using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using ExplorerTabUtility.WinAPI;

namespace ExplorerTabUtility.Helpers;

// Each cache belongs to one STA. Returned bitmaps are frozen for use on another dispatcher.
internal sealed class IconCache
{
    private const int Capacity = 500;
    private const uint Icon = 0x100;
    private const uint UseFileAttributes = 0x10;
    private const uint SystemIconIndex = 0x4000;
    private const uint OverlayIndex = 0x40;
    private const uint AddOverlays = 0x20;
    private const uint LinkOverlay = 0x8000;
    private const uint DrawTransparent = 1;
    private const int ExtraLargeImageList = 2;
    private static readonly Guid ImageListInterface = new("46EB5926-582E-4017-9FDF-E8998DAA0950");
    private readonly BoundedCache<BitmapSource?> _icons = new();
    private readonly BoundedCache<(DateTime Stamp, string? Target)> _links = new();

    public BitmapSource? GetIcon(string path, bool directory, bool exists, bool extraLarge = false)
        => GetIconCore(path, directory, exists, extraLarge, stamp: null);

    internal BitmapSource? GetScannedIcon(string path, bool directory, DateTime stamp, bool extraLarge)
        => GetIconCore(path, directory, exists: true, extraLarge, stamp);

    private BitmapSource? GetIconCore(string path, bool directory, bool exists, bool extraLarge, DateTime? stamp)
    {
        var extension = Path.GetExtension(path);
        var shortcut = extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase);
        var specific = directory || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || shortcut
            || extension.Equals(".ico", StringComparison.OrdinalIgnoreCase);
        var key = exists ? (specific ? path : extension) : "<missing>" + (directory ? "<directory>" : extension);
        if (exists && specific && (!directory || stamp.HasValue))
            key += "|" + (stamp ?? File.GetLastWriteTimeUtc(path)).Ticks;
        if (extraLarge)
            key = "<large>" + key;
        if (_icons.TryGet(key, out var cached))
            return cached;

        var attributes = directory ? 0x10u : 0x80u;
        var fallback = directory ? "Folder" : "File" + extension;
        nint handle = exists ? GetIconHandle(path, attributes, shortcut ? AddOverlays | LinkOverlay : 0,
            extraLarge) : 0;
        if (handle == 0)
            handle = GetIconHandle(fallback, attributes, UseFileAttributes, extraLarge);

        var image = FreezeIcon(handle);
        _icons.Set(key, image);
        return image;
    }

    internal BitmapSource? GetShellAppIcon(string parsingPath)
    {
        if (_icons.TryGet(parsingPath, out var cached))
            return cached;

        BitmapSource? image = null;
        var result = SHParseDisplayName(parsingPath, 0, out var pidl, 0, out _);
        try
        {
            if (result >= 0 && pidl != 0)
            {
                const uint pidlFlag = 8;
                var size = (uint)Marshal.SizeOf(typeof(WinApi.ShellFileInfo));
                SHGetFileInfo(pidl, 0, out var info, size, pidlFlag | Icon);
                image = FreezeIcon(info.Icon);
            }
        }
        finally
        {
            if (pidl != 0)
                Marshal.FreeCoTaskMem(pidl);
        }

        image ??= GetIcon("Application.exe", directory: false, exists: false, extraLarge: true);
        _icons.Set(parsingPath, image);
        return image;
    }

    private static BitmapSource? FreezeIcon(nint handle)
    {
        BitmapSource? image = null;
        if (handle != 0)
        {
            try
            {
                image = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
            }
            finally
            {
                WinApi.DestroyIcon(handle);
            }

            image.Freeze();
        }

        return image;
    }

    private static nint GetIconHandle(string path, uint attributes, uint flags, bool extraLarge)
    {
        var size = (uint)Marshal.SizeOf(typeof(WinApi.ShellFileInfo));
        if (extraLarge)
        {
            var icon = GetExtraLargeIcon(path, attributes, size, flags);
            if (icon != 0)
                return icon;
        }

        WinApi.SHGetFileInfo(path, attributes, out var info, size, flags | Icon);
        return info.Icon;
    }

    private static nint GetExtraLargeIcon(string path, uint attributes, uint size, uint flags)
    {
        var indexFlags = flags | SystemIconIndex;
        if ((flags & LinkOverlay) != 0)
            indexFlags |= Icon | OverlayIndex;

        var result = WinApi.SHGetFileInfo(path, attributes, out var info, size, indexFlags);
        if (info.Icon != 0)
            WinApi.DestroyIcon(info.Icon);

        if (result == 0 || SHGetImageList(ExtraLargeImageList, ImageListInterface, out var list) < 0 || list == 0)
            return 0;

        try
        {
            // Shell packs the overlay slot in the high byte of the system image index.
            var packedIndex = unchecked((uint)info.IconIndex);
            var overlay = (packedIndex >> 24) << 8;
            return ImageList_GetIcon(list, (int)(packedIndex & 0x00FFFFFF), DrawTransparent | overlay);
        }
        finally
        {
            Marshal.Release(list);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string path, nint bindContext, out nint pidl,
        uint attributes, out uint resultAttributes);

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", ExactSpelling = true)]
    private static extern nint SHGetFileInfo(nint pidl, uint attributes, out WinApi.ShellFileInfo info,
        uint size, uint flags);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetImageList(int imageList, [MarshalAs(UnmanagedType.LPStruct)] Guid iid, out nint list);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern nint ImageList_GetIcon(nint list, int index, uint flags);

    public string? GetLinkTarget(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            return null;

        return GetScannedLinkTarget(path, File.GetLastWriteTimeUtc(path));
    }

    internal string? GetScannedLinkTarget(string path, DateTime stamp)
    {
        if (_links.TryGet(path, out var cached) && cached.Stamp == stamp)
            return cached.Target;

        var target = ReadLinkTarget(path);
        _links.Set(path, (stamp, target));
        return target;
    }

    private static string? ReadLinkTarget(string path)
    {
        object? link = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
            link = Activator.CreateInstance(type!);
            ((IPersistFile)link!).Load(path, 0);
            var target = new StringBuilder(32768);
            ((IShellLinkPath)link).GetPath(target, target.Capacity, 0, 0);
            return target.Length == 0 ? null : Environment.ExpandEnvironmentVariables(target.ToString());
        }
        catch (COMException)
        {
            // A non-file shortcut can still be opened through its original Shell verb.
            return null;
        }
        finally
        {
            if (link != null)
                Marshal.ReleaseComObject(link);
        }
    }

    public void Clear()
    {
        _icons.Clear();
        _links.Clear();
    }

    // GetPath is the first IShellLinkW method after IUnknown.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkPath
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path,
            int capacity, nint findData, uint flags);
    }

    private sealed class BoundedCache<T>
    {
        private readonly Dictionary<string, T> _values = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _insertionOrder = new();

        public bool TryGet(string key, out T value) => _values.TryGetValue(key, out value!);

        public void Set(string key, T value)
        {
            if (!_values.ContainsKey(key))
            {
                if (_values.Count == Capacity)
                    _values.Remove(_insertionOrder.Dequeue());

                _insertionOrder.Enqueue(key);
            }

            _values[key] = value;
        }

        public void Clear()
        {
            _values.Clear();
            _insertionOrder.Clear();
        }
    }
}
