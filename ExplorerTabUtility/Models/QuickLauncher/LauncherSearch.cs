using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ExplorerTabUtility.Models.QuickLauncher;

internal static class LauncherSearch
{
    public static LauncherEntry[] Find(LauncherEntry[] entries, string query,
        IReadOnlyDictionary<string, LauncherUsage> usage, CancellationToken cancellation)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matches = new List<(LauncherEntry Entry, double Score, long LastUsed)>();
        foreach (var entry in entries)
        {
            cancellation.ThrowIfCancellationRequested();
            usage.TryGetValue(entry.Target, out var history);
            if (words.Length == 0 && history == null)
                continue;

            var score = Score(entry, words, query.Trim());
            if (score < 0)
                continue;

            // Frequency can reorder similar hits while preserving the strongest match tier.
            var boost = history == null ? 0 : Math.Min(19, Math.Log(history.Count + 1d, 2) * 3);
            matches.Add((entry, score + boost, history?.LastUsed ?? 0));
        }

        return matches.OrderByDescending(match => match.Score)
            .ThenByDescending(match => match.LastUsed)
            .ThenByDescending(match => match.Entry.Source)
            .ThenBy(match => match.Entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(words.Length == 0 ? 9 : 24).Select(match => match.Entry).ToArray();
    }

    private static int Score(LauncherEntry entry, string[] words, string query)
    {
        var total = 0;
        foreach (var word in words)
        {
            var score = MatchWord(entry, word);
            foreach (var alias in entry.Aliases)
                score = Math.Max(score, MatchWord(alias, word));

            if (score == 0)
                return -1;

            total += score;
        }

        return words.Length != 0 && entry.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)
            ? total + 120 : total;
    }

    private static int MatchWord(LauncherEntry entry, string word)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var index = entry.Name.IndexOf(word, comparison);
        if (index == 0) return 110;
        if (index > 0 && !char.IsLetterOrDigit(entry.Name[index - 1])) return 85;
        if (index > 0) return 60;
        if (entry.Initials.StartsWith(word, comparison)) return 60;
        return entry.Subtitle.IndexOf(word, comparison) >= 0
            || entry.LaunchPath.IndexOf(word, comparison) >= 0 ? 25 : 0;
    }
}

internal sealed class LauncherUsage
{
    public int Count { get; set; }
    public long LastUsed { get; set; }
}
