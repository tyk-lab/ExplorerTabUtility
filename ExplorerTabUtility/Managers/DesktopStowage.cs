using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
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
        var target = MoveWithUniqueName(source, storage, Path.GetFileName(source));
        var alreadyInGroup = group.Items.Contains(item);
        item.TargetPath = target;
        item.IsStowedFromDesktop = true;
        item.OriginalDesktopPath = source;
        if (!alreadyInGroup)
            group.Items.Insert(index, item);

        SaveMove(source, target, directory, save, () =>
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
        var target = MoveWithUniqueName(source, _desktop, name);
        group.Items.RemoveAt(index);
        SaveMove(source, target, attributes.Value.HasFlag(FileAttributes.Directory), save,
            () => group.Items.Insert(index, item));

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

    private static string MoveWithUniqueName(string source, string destination, string name)
    {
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

            if (MoveFileEx(source, target, 0))
                return target;

            var error = Marshal.GetLastWin32Error();
            if (error is not (80 or 183)) // 另一进程已抢先创建目标，继续找空闲名称。
                throw MoveError(source, target, error);
        }

        throw new IOException($"无法为项目分配唯一名称。{name}");
    }

    private static void SaveMove(string source, string target, bool directory, Action save, Action undoEdit)
    {
        try { save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 配置保存失败时尝试原名回滚。源路径若已被占用，保留两份内容并报告实际位置。
            if (!MoveFileEx(target, source, 0))
            {
                var error = Marshal.GetLastWin32Error();
                NotifyMove(source, target, directory);
                throw new IOException($"保存分组失败且无法撤销移动。项目已保留在 {target}。"
                    + $"{ex.Message} {MoveError(target, source, error).Message}", ex);
            }

            undoEdit();
            throw new IOException($"保存分组失败，项目已回到 {source}。{ex.Message}", ex);
        }

        NotifyMove(source, target, directory);
    }

    private static IOException MoveError(string source, string target, int error) =>
        new($"无法移动「{source}」到「{target}」。{new Win32Exception(error).Message}");

    private static void NotifyMove(string source, string target, bool directory)
    {
        SHChangeNotify(directory ? 0x00020000u : 0x00000001u, ShellPathUnicode, source, target);
        // 跨目录移动后，显式让 Explorer 重扫两个父目录，刷新原生桌面图标。
        SHChangeNotify(ShellUpdateDirectory, ShellPathUnicode | ShellFlushNoWait,
            Path.GetDirectoryName(source), null);
        SHChangeNotify(ShellUpdateDirectory, ShellPathUnicode | ShellFlushNoWait,
            Path.GetDirectoryName(target), null);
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
}
