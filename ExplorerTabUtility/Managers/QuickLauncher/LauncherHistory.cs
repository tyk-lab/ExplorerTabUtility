using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models.QuickLauncher;

namespace ExplorerTabUtility.Managers.QuickLauncher;

internal sealed class LauncherHistory
{
    private const int Capacity = 512;
    private readonly object _gate = new();
    private readonly string _path = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Constants.AppName, "launcher-usage.json");
    private Dictionary<string, LauncherUsage> _snapshot = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    public IReadOnlyDictionary<string, LauncherUsage> Snapshot => Volatile.Read(ref _snapshot);

    public void Load()
    {
        lock (_gate)
        {
            if (_loaded)
                return;

            if (File.Exists(_path))
            {
                try
                {
                    var saved = JsonSerializer.Deserialize<Dictionary<string, LauncherUsage>>(
                        File.ReadAllText(_path));
                    if (saved != null)
                    {
                        var history = new Dictionary<string, LauncherUsage>(StringComparer.OrdinalIgnoreCase);
                        foreach (var item in saved.Where(item => item.Value is { Count: > 0 })
                            .OrderByDescending(item => item.Value.LastUsed).Take(Capacity))
                            history[item.Key] = item.Value;

                        Volatile.Write(ref _snapshot, history);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    FailureLog.Write("Quick launcher history read", ex);
                }
            }

            _loaded = true;
        }
    }

    public void Record(string target)
    {
        Load();
        lock (_gate)
        {
            var updated = new Dictionary<string, LauncherUsage>(_snapshot, StringComparer.OrdinalIgnoreCase);
            updated.TryGetValue(target, out var previous);
            updated[target] = new LauncherUsage
            {
                Count = (int)Math.Min(1L + (previous?.Count ?? 0), int.MaxValue),
                LastUsed = DateTime.UtcNow.Ticks
            };
            if (updated.Count > Capacity)
                updated.Remove(updated.OrderBy(item => item.Value.LastUsed).First().Key);

            Volatile.Write(ref _snapshot, updated);
            Save(updated);
        }
    }

    private void Save(Dictionary<string, LauncherUsage> history)
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                {
                    JsonSerializer.Serialize(stream, history);
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(_path))
                    File.Replace(temporary, _path, null);
                else
                    File.Move(temporary, _path);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("Quick launcher history write", ex);
        }
    }
}
