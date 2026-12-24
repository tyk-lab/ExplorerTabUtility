using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace ExplorerTabUtility.Helpers;

internal static class FailureLog
{
    private const int MaxLogBytes = 256 * 1024;
    private static readonly object WriteLock = new();

    public static void WriteLimited(string source, Exception exception, ref long nextLogAt)
    {
        var now = Stopwatch.GetTimestamp();
        var next = Interlocked.Read(ref nextLogAt);
        if (now < next || Interlocked.CompareExchange(ref nextLogAt, now + 30 * Stopwatch.Frequency, next) != next)
            return;

        Write(source, exception, includeDetails: false);
    }

    public static void Write(string source, object? exception, bool includeDetails = true)
    {
        if (!Monitor.TryEnter(WriteLock)) return;

        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Constants.AppName);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "failures.log");
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            if (file.Length >= MaxLogBytes)
                file.SetLength(0);

            file.Seek(0, SeekOrigin.End);
            using var writer = new StreamWriter(file);
            writer.Write(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.Write(' ');
            writer.Write(source);
            writer.Write(' ');
            writer.Write(exception?.GetType().FullName ?? "Unknown exception");
            if (exception is Exception error)
            {
                writer.Write(" HRESULT=0x");
                writer.Write(error.HResult.ToString("X8", CultureInfo.InvariantCulture));
            }

            writer.WriteLine();
            // Formatting a stack trace can allocate heavily when the process is already under pressure.
            if (includeDetails && exception is Exception details && details is not OutOfMemoryException)
                writer.WriteLine(details);
        }
        catch (Exception)
        {
            // A diagnostic write must never replace or propagate the original failure.
        }
        finally
        {
            Monitor.Exit(WriteLock);
        }
    }
}
