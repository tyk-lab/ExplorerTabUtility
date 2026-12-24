using System;
using System.Threading;
using System.Diagnostics;
using System.ComponentModel;
using System.Collections.Concurrent;

namespace ExplorerTabUtility.Helpers;

public class ProcessEventArgs(int processId, string processName, int sessionId) : EventArgs
{
    public int ProcessId { get; } = processId;
    public int SessionId { get; } = sessionId;
    public string ProcessName { get; } = processName;
    public DateTime Timestamp { get; } = DateTime.Now;
}

public enum SessionFilter
{
    All,
    Current
}

/// <summary>
/// Watches for process creation and termination events
/// </summary>
public class ProcessWatcher : IDisposable
{
    private readonly string _processName;
    private readonly Func<string, Process[]> _getProcessesByName;
    private readonly TimeSpan _scanInterval;
    private readonly SessionFilter _sessionFilter;
    private readonly int _currentSessionId;
    private readonly ConcurrentDictionary<int, (Process Process, int SessionId)> _trackedProcesses = new();
    private readonly Timer _scanTimer;
    private readonly object _scanLock = new();
    private readonly SynchronizationContext? _syncContext;
    private bool _isMonitoring = true;
    private volatile bool _disposed;
    private long _retryScanAt;
    private long _nextScanLogAt;

    public event EventHandler<ProcessEventArgs>? ProcessCreated;
    public event EventHandler<ProcessEventArgs>? ProcessTerminated;

    /// <summary>
    /// Creates a new ProcessWatcher to monitor processes with the specified name
    /// </summary>
    /// <param name="processName">Name of the process to monitor (without .exe extension)</param>
    /// <param name="scanIntervalMs">How often to scan for processes in milliseconds</param>
    /// <param name="sessionFilter">Whether to monitor all sessions or only the current session</param>
    public ProcessWatcher(string processName, int scanIntervalMs = 500, SessionFilter sessionFilter = SessionFilter.Current)
        : this(processName, scanIntervalMs, sessionFilter, Process.GetProcessesByName)
    {
    }

    internal ProcessWatcher(string processName, int scanIntervalMs, SessionFilter sessionFilter,
        Func<string, Process[]> getProcessesByName)
    {
        _processName = processName ?? throw new ArgumentNullException(nameof(processName));
        _getProcessesByName = getProcessesByName;
        _scanInterval = TimeSpan.FromMilliseconds(Math.Max(100, scanIntervalMs)); // Minimum 100ms
        _sessionFilter = sessionFilter;
        using var currentProcess = Process.GetCurrentProcess();
        _currentSessionId = currentProcess.SessionId;
        _syncContext = SynchronizationContext.Current;

        _scanTimer = new Timer(ScanForProcesses);
        _scanTimer.Change(TimeSpan.Zero, _scanInterval);
    }

    /// <summary>
    /// Pauses the monitoring of processes
    /// </summary>
    public void Pause()
    {
        lock (_scanLock)
        {
            if (_disposed) return;
            _isMonitoring = false;
            _scanTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    /// <summary>
    /// Resumes the monitoring of processes
    /// </summary>
    public void Resume()
    {
        lock (_scanLock)
        {
            if (_disposed) return;
            _isMonitoring = true;
            _scanTimer.Change(TimeSpan.Zero, _scanInterval);
        }
    }

    private void ScanForProcesses(object? state)
    {
        if (!Monitor.TryEnter(_scanLock)) return;

        try
        {
            if (_disposed || !_isMonitoring || Stopwatch.GetTimestamp() < _retryScanAt) return;

            Process[] processes;
            try
            {
                // A failed process snapshot gives no evidence that a tracked process exited.
                processes = _getProcessesByName(_processName);
            }
            catch (Exception ex) when (IsProcessQueryFailure(ex))
            {
                _retryScanAt = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
                FailureLog.WriteLimited(nameof(ScanForProcesses), ex, ref _nextScanLogAt);
                return;
            }

            _retryScanAt = 0;
            CheckForExitedProcesses();
            foreach (var process in processes)
                TrackProcess(process);
        }
        finally
        {
            Monitor.Exit(_scanLock);
        }
    }

    private static bool IsProcessQueryFailure(Exception exception) =>
        exception is OutOfMemoryException or Win32Exception or InvalidOperationException;

    private void CheckForExitedProcesses()
    {
        foreach (var entry in _trackedProcesses)
        {
            if (_disposed || !_isMonitoring) return;
            var info = entry.Value;

            bool hasExited;
            try
            {
                hasExited = info.Process.HasExited;
            }
            catch (Exception ex) when (IsProcessQueryFailure(ex))
            {
                FailureLog.WriteLimited(nameof(CheckForExitedProcesses), ex, ref _nextScanLogAt);
                continue;
            }

            if (hasExited && _trackedProcesses.TryRemove(entry.Key, out _))
                SafeCleanupAndNotifyTermination(entry.Key, info);
        }
    }

    private void TrackProcess(Process process)
    {
        var tracked = false;
        try
        {
            if (_disposed || !_isMonitoring) return;
            var processId = process.Id;
            if (_trackedProcesses.ContainsKey(processId)) return;

            var sessionId = process.SessionId;
            if (_sessionFilter == SessionFilter.Current && sessionId != _currentSessionId) return;

            process.Exited += OnProcessExited;
            process.EnableRaisingEvents = true;
            tracked = _trackedProcesses.TryAdd(processId, (process, sessionId));
            if (tracked)
                RaiseEvent(ProcessCreated, new ProcessEventArgs(processId, _processName, sessionId));
        }
        catch (Exception ex)
        {
            FailureLog.WriteLimited(nameof(TrackProcess), ex, ref _nextScanLogAt);
        }
        finally
        {
            if (!tracked)
            {
                process.Exited -= OnProcessExited;
                SafeDisposeProcess(process);
            }
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (sender is not Process process) return;
        // If the scan holds the lock, its next successful pass can observe the exit.
        if (!Monitor.TryEnter(_scanLock)) return;

        try
        {
            if (_disposed || !_isMonitoring) return;
            var processId = process.Id;
            if (_trackedProcesses.TryGetValue(processId, out var info) &&
                ReferenceEquals(info.Process, process) && _trackedProcesses.TryRemove(processId, out _))
                SafeCleanupAndNotifyTermination(processId, info);
        }
        catch (Exception ex) when (IsProcessQueryFailure(ex))
        {
            FailureLog.WriteLimited(nameof(OnProcessExited), ex, ref _nextScanLogAt);
        }
        finally
        {
            Monitor.Exit(_scanLock);
        }
    }

    private void SafeCleanupAndNotifyTermination(int processId, (Process Process, int SessionId) info)
    {
        try
        {
            // Unhook event
            info.Process.Exited -= OnProcessExited;

            // Create event args
            var args = new ProcessEventArgs(processId, _processName, info.SessionId);

            // Raise event
            RaiseEvent(ProcessTerminated, args);
        }
        catch (Exception)
        {
            // Ignore cleanup errors
        }
        finally
        {
            // Always try to dispose
            SafeDisposeProcess(info.Process);
        }
    }

    private void RaiseEvent<T>(EventHandler<T>? eventHandler, T args) where T : EventArgs
    {
        if (eventHandler == null) return;

        // Raise event in the original synchronization context if available
        if (_syncContext != null)
        {
            _syncContext.Post(_ =>
            {
                if (!_disposed) eventHandler(this, args);
            }, null);
        }
        else
        {
            eventHandler(this, args);
        }
    }

    private void SafeDisposeProcess(Process process)
    {
        try
        {
            process.Dispose();
        }
        catch (Exception)
        {
            // Ignore disposal errors
        }
    }

    /// <summary>
    /// Releases all resources used by the ProcessWatcher
    /// </summary>
    public void Dispose()
    {
        lock (_scanLock)
        {
            if (_disposed) return;
            _disposed = true;
            _isMonitoring = false;
            _scanTimer.Dispose();

            foreach (var info in _trackedProcesses.Values)
            {
                info.Process.Exited -= OnProcessExited;
                SafeDisposeProcess(info.Process);
            }

            _trackedProcesses.Clear();
        }
    }
}
