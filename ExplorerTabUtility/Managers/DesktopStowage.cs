using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.Managers;

internal sealed class DesktopStowage
{
    internal const string HiddenFolder = ".ExplorerTabUtilityStowed";
    private const uint ShellPathUnicode = 0x0005;
    private const uint ShellFlushNoWait = 0x2000;
    private const uint ShellUpdateDirectory = 0x00001000;
    private readonly string _desktop;
    private readonly string _commonDesktop;
    private readonly string _localRoot;

    public DesktopStowage() : this(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
    {
    }

    internal DesktopStowage(string desktop, string commonDesktop, string localAppData)
    {
        _desktop = desktop.Length == 0 ? desktop : Normalize(desktop);
        _commonDesktop = commonDesktop.Length == 0 ? commonDesktop : Normalize(commonDesktop);
        _localRoot = localAppData.Length == 0 ? string.Empty
            : Path.Combine(Normalize(localAppData), Constants.AppName, "DesktopStowed");
    }

    internal static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length == Path.GetPathRoot(full)?.Length ? full : full.TrimEnd('\\', '/');
    }

    internal static bool SamePath(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal bool IsDesktopItem(string path)
    {
        var parent = Path.GetDirectoryName(path);
        return !string.IsNullOrEmpty(_desktop) && SamePath(parent, _desktop)
            && !SamePath(parent, _commonDesktop) && !SamePath(Path.GetFileName(path), HiddenFolder);
    }

    internal bool IsManagedItem(string path)
    {
        var folder = Path.GetDirectoryName(path);
        if (folder == null || !Guid.TryParse(Path.GetFileName(folder), out _))
            return false;

        var root = Path.GetDirectoryName(folder);
        return (SamePath(root, _localRoot) || (_desktop.Length != 0
                && SamePath(root, Path.Combine(_desktop, HiddenFolder))))
            && IsPlainDirectory(folder) && IsPlainDirectory(root!);
    }

    internal bool DesktopNameIsOccupied(string path)
    {
        var name = Path.GetFileName(path);
        return (_desktop.Length != 0 && ReadAttributes(Path.Combine(_desktop, name)) != null)
            || (_commonDesktop.Length != 0 && ReadAttributes(Path.Combine(_commonDesktop, name)) != null);
    }

    internal bool ForgetMovedItem(DesktopGroupModel group, GroupItem item, string source, Action changed)
    {
        if (!item.IsStowedFromDesktop || !group.Items.Contains(item) || !SamePath(item.TargetPath, source)
            || !IsManagedItem(source) || ReadAttributes(source) != null)
            return false;

        // The Shell already moved the item. Only update our reference and its empty container.
        group.Items.Remove(item);
        changed();
        DeleteIfEmpty(Path.GetDirectoryName(source)!);
        return true;
    }

    private static bool IsPlainDirectory(string path) =>
        (ReadAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
            == FileAttributes.Directory;

    internal void Stow(DesktopGroupModel group, GroupItem item, int index, Action save)
    {
        var source = item.TargetPath;
        var directory = File.GetAttributes(source).HasFlag(FileAttributes.Directory);
        var storage = CreateStorage(group.GroupId);
        var target = MoveWithUniqueName(source, storage, Path.GetFileName(source), out var shellNotified);
        var alreadyInGroup = group.Items.Contains(item);
        item.TargetPath = target;
        item.IsStowedFromDesktop = true;
        item.OriginalDesktopPath = source;
        if (!alreadyInGroup)
            group.Items.Insert(index, item);

        SaveMove(source, target, directory, targetOnDesktop: false, shellNotified, save, () =>
        {
            if (!alreadyInGroup)
                group.Items.Remove(item);
            item.TargetPath = source;
            item.IsStowedFromDesktop = false;
            item.OriginalDesktopPath = null;
        });
    }

    internal void RestoreAll(DesktopGroupModel group, Action save)
    {
        foreach (var item in group.Items.Where(item => item.IsStowedFromDesktop).ToArray())
            Remove(group, item, save, allowMissing: true);

        if (!string.IsNullOrEmpty(_localRoot))
            DeleteIfEmpty(Path.Combine(_localRoot, group.GroupId.ToString()));
        if (!string.IsNullOrEmpty(_desktop))
            DeleteIfEmpty(Path.Combine(_desktop, HiddenFolder, group.GroupId.ToString()));
    }

    internal void Remove(DesktopGroupModel group, GroupItem item, Action save, bool allowMissing = false)
    {
        var index = group.Items.IndexOf(item);
        if (index < 0)
            return;

        var source = item.TargetPath;
        var attributes = item.IsStowedFromDesktop ? ReadAttributes(source) : null;
        if (item.IsStowedFromDesktop && attributes == null)
        {
            if (!allowMissing)
                throw new FileNotFoundException($"找不到待还原的项目。{source}", source);

            // 断开的卷不属于已不存在的项目，保留记录以便重新连接后还原。
            _ = File.GetAttributes(Path.GetPathRoot(source)!);
        }

        if (attributes == null)
        {
            group.Items.RemoveAt(index);
            try { save(); }
            catch { group.Items.Insert(index, item); throw; }
            return;
        }

        if (string.IsNullOrEmpty(_desktop) || SamePath(_desktop, _commonDesktop))
            throw new IOException("当前用户的桌面目录不可用，无法还原项目。");

        var originalName = Path.GetFileName(item.OriginalDesktopPath);
        var name = string.IsNullOrWhiteSpace(originalName) ? Path.GetFileName(source) : originalName!;
        var target = MoveWithUniqueName(source, _desktop, name, out var shellNotified);
        group.Items.RemoveAt(index);
        SaveMove(source, target, attributes.Value.HasFlag(FileAttributes.Directory), targetOnDesktop: true,
            shellNotified, save, () => group.Items.Insert(index, item));

        var folder = Path.GetDirectoryName(source)!;
        var root = Path.GetDirectoryName(folder);
        var originalDirectory = item.OriginalDesktopPath == null ? null : Path.GetDirectoryName(item.OriginalDesktopPath);
        if (Guid.TryParse(Path.GetFileName(folder), out _) && (SamePath(root, _localRoot)
            || (originalDirectory != null && SamePath(root, Path.Combine(originalDirectory, HiddenFolder)))))
            DeleteIfEmpty(folder);
    }

    private string CreateStorage(Guid groupId)
    {
        // 挂载点可能与盘符不同，先比较卷路径，再由原生重命名禁止跨卷复制。
        var useLocal = _localRoot.Length != 0 && SamePath(Path.GetPathRoot(_desktop), Path.GetPathRoot(_localRoot))
            && SamePath(VolumeOf(_desktop), VolumeOf(Path.GetDirectoryName(Path.GetDirectoryName(_localRoot))!));
        var root = useLocal ? _localRoot : Path.Combine(_desktop, HiddenFolder);
        if (useLocal)
        {
            EnsureStorageDirectory(Path.GetDirectoryName(root)!);
            EnsureStorageDirectory(root);
        }
        else
        {
            var existing = ReadAttributes(root);
            if (existing.HasValue && !existing.Value.HasFlag(FileAttributes.Hidden))
                throw new IOException($"桌面托管目录名称已被占用。{root}");

            EnsureStorageDirectory(root);
            if (!existing.HasValue)
                File.SetAttributes(root, File.GetAttributes(root) | FileAttributes.Hidden);
        }

        var storage = Path.Combine(root, groupId.ToString());
        EnsureStorageDirectory(storage);
        return storage;
    }

    private static void EnsureStorageDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"托管位置不能是链接或卷挂载点。{path}");
    }

    private static void DeleteIfEmpty(string path)
    {
        var attributes = ReadAttributes(path);
        if (attributes == null || (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint))
            != FileAttributes.Directory)
            return;

        var parent = File.GetAttributes(Path.GetDirectoryName(path)!);
        if (!parent.HasFlag(FileAttributes.ReparsePoint) && !Directory.EnumerateFileSystemEntries(path).Any())
            Directory.Delete(path, recursive: false);
    }

    private static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string MoveWithUniqueName(string source, string destination, string name, out bool shellNotified)
    {
        shellNotified = false;
        if (Path.GetFileName(name) != name || name is "" or "." or ".." || name.EndsWith(" ")
            || name.EndsWith(".") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException($"无法使用此项目名称。{name}");

        var extension = File.GetAttributes(source).HasFlag(FileAttributes.Directory) ? "" : Path.GetExtension(name);
        var stem = name.Substring(0, name.Length - extension.Length);
        for (var suffix = 1; suffix < int.MaxValue; suffix++)
        {
            var target = Path.Combine(destination, suffix == 1 ? name : $"{stem} ({suffix}){extension}");
            if (ReadAttributes(target) != null)
                continue;

            if (TryShellMove(source, target))
            {
                // 走 Shell 官方移动管线成功：通知已直达 SHELLDLL_DefView，无需再发手动事件。
                shellNotified = true;
                return target;
            }

            if (MoveFileEx(source, target, 0))
                return target;

            var error = Marshal.GetLastWin32Error();
            if (error is not (80 or 183)) // 另一进程已抢先创建目标，继续找空闲名称。
                throw MoveError(source, target, error);
        }

        throw new IOException($"无法为项目分配唯一名称。{name}");
    }

    /// <summary>
    /// 经 Windows Shell 官方 IFileOperation 管线移动（内部通知直达桌面视图，图标即时增删）。
    /// 仅在同卷（实为重命名、原子）且 STA 线程（WPF UI 线程）时尝试；任何失败返回 false 走原路径。
    /// </summary>
    private static bool TryShellMove(string source, string target)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA
            || !string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var operation = (IFileOperation)new FileOperation();
            try
            {
                // 静默无弹窗、不挂复制钩子、首错即失败；不屏蔽 Shell 原生变更通知。
                operation.SetOperationFlags(0x00000004u /*FOF_SILENT*/ | 0x00000010u /*FOF_NOCONFIRMATION*/
                    | 0x00000200u /*FOF_NOCONFIRMMKDIR*/ | 0x00000400u /*FOF_NOERRORUI*/
                    | 0x00100000u /*FOFX_EARLYFAILURE*/ | 0x00800000u /*FOFX_NOCOPYHOOKS*/);
                var from = CreateShellItem(source);
                var to = CreateShellItem(Path.GetDirectoryName(target)!);
                try
                {
                    operation.MoveItem(from, to, Path.GetFileName(target), IntPtr.Zero);
                    operation.PerformOperations();
                    if (operation.GetAnyOperationsAborted())
                        return false;

                    // 落点核查：目标已就位且源已消失才算成功，模糊状态一律回退原路径。
                    return ReadAttributes(target) != null && ReadAttributes(source) == null;
                }
                finally
                {
                    Marshal.ReleaseComObject(to);
                    Marshal.ReleaseComObject(from);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(operation);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or InvalidOperationException)
        {
            return false;
        }
    }

    private static IShellItem CreateShellItem(string path)
    {
        var iid = typeof(IShellItem).GUID;
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var item);
        return item;
    }

    private static void SaveMove(string source, string target, bool directory, bool targetOnDesktop,
        bool shellNotified, Action save, Action undoEdit)
    {
        try { save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 配置保存失败时尝试原名回滚。源路径若已被占用，保留两份内容并报告实际位置。
            if (!MoveFileEx(target, source, 0))
            {
                var error = Marshal.GetLastWin32Error();
                NotifyMove(source, target, directory, targetOnDesktop);
                throw new IOException($"保存分组失败且无法撤销移动。项目已保留在 {target}。"
                    + $"{ex.Message} {MoveError(target, source, error).Message}", ex);
            }

            undoEdit();
            throw new IOException($"保存分组失败，项目已回到 {source}。{ex.Message}", ex);
        }

        // Shell 官方管线已自行广播变更通知（直达桌面视图），不再补发手动事件。
        if (!shellNotified)
            NotifyMove(source, target, directory, targetOnDesktop);
    }

    private static IOException MoveError(string source, string target, int error) =>
        new($"无法移动「{source}」到「{target}」。{new Win32Exception(error).Message}");

    private static void NotifyMove(string source, string target, bool directory, bool targetOnDesktop)
    {
        // 定点通知优先：对桌面侧路径直接发 CREATE/MKDIR 或 DELETE/RMDIR，
        // 让桌面 SysListView32 毫秒级新增/摘除单个图标，不等整目录重扫防抖（常见 500ms+）。
        var desktopPath = targetOnDesktop ? target : source;
        SHChangeNotify(targetOnDesktop
            ? (directory ? 0x00000008u : 0x00000002u)
            : (directory ? 0x00000010u : 0x00000004u),
            ShellPathUnicode | ShellFlushNoWait, desktopPath, null);
        SHChangeNotify(directory ? 0x00020000u : 0x00000001u, ShellPathUnicode, source, target);
        // 兜底：定点事件万一未被处理时，由桌面目录 UPDATEDIR 收尾（不再对两侧都整扫）。
        SHChangeNotify(ShellUpdateDirectory, ShellPathUnicode | ShellFlushNoWait,
            Path.GetDirectoryName(desktopPath), null);
    }

    private static string VolumeOf(string path)
    {
        var volume = new StringBuilder(32768);
        if (!GetVolumePathName(path, volume, volume.Capacity))
            throw new IOException($"无法识别目录所在卷。{path}", new Win32Exception(Marshal.GetLastWin32Error()));

        return volume.ToString();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string path, StringBuilder volume, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string target, uint flags);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint eventId, uint flags, string? source, string? target);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr context,
        ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    // CLSID_FileOperation（CoCreateInstance 激活，仅本类内部使用）。
    [ComImport, Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
    private class FileOperation
    {
    }

    // 仅作不透明句柄在 IFileOperation 方法间传递，不调用其成员。
    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
    }

    // IFileOperation：成员按 ShObjIdl.idl 虚表顺序完整声明，HRESULT 默认转异常。
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IntPtr sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IntPtr item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] string newName, IntPtr sink);
        void RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string newName);
        void MoveItem(IShellItem item, IShellItem destinationFolder,
            [MarshalAs(UnmanagedType.LPWStr)] string newName, IntPtr sink);
        void MoveItems(IntPtr items, IShellItem destinationFolder);
        void CopyItem(IShellItem item, IShellItem destinationFolder,
            [MarshalAs(UnmanagedType.LPWStr)] string newName, IntPtr sink);
        void CopyItems(IntPtr items, IShellItem destinationFolder);
        void DeleteItem(IntPtr item, IntPtr sink);
        void DeleteItems(IntPtr items);
        void NewItem(IShellItem destinationFolder, uint attributes,
            [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string templateName,
            IntPtr sink);
        void PerformOperations();
        [return: MarshalAs(UnmanagedType.Bool)]
        bool GetAnyOperationsAborted();
    }
}
