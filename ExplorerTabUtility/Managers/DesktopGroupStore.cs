using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.Managers;

internal sealed class DesktopGroupStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private readonly string _path;

    public DesktopGroupStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Constants.AppName, Constants.DesktopGroupsFileName))
    {
    }

    internal DesktopGroupStore(string path) => _path = Path.GetFullPath(path);

    public DesktopGroupConfig Load(out string? backupPath)
    {
        backupPath = null;
        string json;
        try
        {
            json = File.ReadAllText(_path);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new DesktopGroupConfig();
        }

        try
        {
            var config = JsonSerializer.Deserialize<DesktopGroupConfig>(json, JsonOptions);
            if (!IsValid(config))
                throw new JsonException("Invalid desktop group configuration or version.");

            return config!;
        }
        catch (JsonException)
        {
            backupPath = _path + ".bad";
            if (File.Exists(backupPath))
                backupPath = _path + "." + Guid.NewGuid().ToString("N") + ".bad";

            File.Move(_path, backupPath);
            var config = new DesktopGroupConfig();
            Save(config);
            return config;
        }
    }

    internal DesktopGroupConfig ReadForLauncher()
    {
        try
        {
            var config = JsonSerializer.Deserialize<DesktopGroupConfig>(File.ReadAllText(_path), JsonOptions);
            return IsValid(config) ? config! : new DesktopGroupConfig();
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new DesktopGroupConfig();
        }
    }

    public void Save(DesktopGroupConfig config)
    {
        var temporaryPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, config, JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(_path))
                File.Replace(temporaryPath, _path, null);
            else
                File.Move(temporaryPath, _path);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static bool IsValid(DesktopGroupConfig? config)
    {
        return config is { Version: 1 or 2, Groups: not null }
            && config.Groups.All(group => group is
            {
                Title: not null, Bounds: not null, Monitor: not null, Appearance.Filter: not null,
                Items: not null
            } && group.Items.All(item => item is not null && !string.IsNullOrWhiteSpace(item.TargetPath))
                && group.Items.Select(item => item.ItemId).Distinct().Count() == group.Items.Count)
            && config.Groups.Select(group => group.GroupId).Distinct().Count() == config.Groups.Count;
    }
}
