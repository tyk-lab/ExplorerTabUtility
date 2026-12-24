using System;
using System.Threading;
using System.Collections.Generic;
using H.Hooks;
using ExplorerTabUtility.Models;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.Hooks;

public sealed class Keyboard : IHook
{
    private readonly LowLevelKeyboardHook _lowLevelKeyboardHook;
    private readonly IReadOnlyCollection<HotKeyProfile> _hotkeyProfiles;
    private Key? _launcherTrigger;
    private bool _swallowLauncherKey;
    public bool IsHookActive => _lowLevelKeyboardHook.IsStarted;
    public event Action<HotKeyEventArgs>? OnHotKeyProfileTriggered;

    public Keyboard(IReadOnlyCollection<HotKeyProfile> hotkeyProfiles)
    {
        _hotkeyProfiles = hotkeyProfiles;
        _lowLevelKeyboardHook = new LowLevelKeyboardHook { Handling = true };
        _lowLevelKeyboardHook.Down += LowLevelKeyboardHook_Down;
        _lowLevelKeyboardHook.Up += LowLevelKeyboardHook_Up;
    }

    public void StartHook() => _lowLevelKeyboardHook.Start();
    public void StopHook()
    {
        _lowLevelKeyboardHook.Stop();
        _launcherTrigger = null;
        _swallowLauncherKey = false;
    }

    private void LowLevelKeyboardHook_Up(object? sender, KeyboardEventArgs e)
    {
        if (_launcherTrigger != e.CurrentKey)
            return;

        e.IsHandled = _swallowLauncherKey;
        _launcherTrigger = null;
        _swallowLauncherKey = false;
    }

    private void LowLevelKeyboardHook_Down(object? sender, KeyboardEventArgs e)
    {
        var handler = OnHotKeyProfileTriggered;
        if (handler == null) return;

        if (_launcherTrigger == e.CurrentKey && _swallowLauncherKey)
        {
            e.IsHandled = true;
            return;
        }

        bool? isFileExplorerForeground = null;
        nint handle = 0;
        foreach (var profile in _hotkeyProfiles)
        {
            // Skip disabled, empty or mouse
            if (!profile.IsEnabled || profile.IsMouse || profile.HotKeys is null || profile.HotKeys.Length == 0)
                continue;

            // Skip if keys do not match
            if (!e.Keys.Are(profile.HotKeys)) continue;

            // Let's see if we need to check File Explorer
            if (profile.Scope == HotkeyScope.FileExplorer)
            {
                // Check if File Explorer is foreground (only once)
                isFileExplorerForeground ??= Helper.IsFileExplorerForeground(out handle);

                if (isFileExplorerForeground == false)
                {
                    handle = 0; // Reset handle if not File Explorer
                    continue;
                }
            }

            if (profile.Action == HotKeyAction.QuickLauncher)
            {
                // Space down opens the Win32 system menu when Alt is held.
                // Keep swallowing repeats through the key-up even if Alt was released first.
                var altSpace = e.Keys.IsAlt && e.Keys.Are(Key.Alt, Key.Space);
                if (_launcherTrigger == e.CurrentKey)
                {
                    e.IsHandled = _swallowLauncherKey;
                    continue;
                }

                _launcherTrigger = e.CurrentKey;
                _swallowLauncherKey = profile.IsHandled || altSpace;
            }

            // Set handled value.
            e.IsHandled = profile.IsHandled;
            
            // Queue the hotkey trigger in a separate thread.
#if NET7_0_OR_GREATER
            ThreadPool.QueueUserWorkItem(static s => s.Handler.Invoke(new HotKeyEventArgs(s.Profile, s.Handle)),
                new State(handler, profile, handle), false);
#else
            ThreadPool.QueueUserWorkItem(static state =>
            {
                var s = (State)state!;
                s.Handler.Invoke(new HotKeyEventArgs(s.Profile, s.Handle));
            }, new State(handler, profile, handle));
#endif
        }

        if (_launcherTrigger == e.CurrentKey && _swallowLauncherKey)
            e.IsHandled = true;
    }

    public void Dispose()
    {
        StopHook();
        _lowLevelKeyboardHook.Dispose();
    }

    private readonly struct State(Action<HotKeyEventArgs> handler, HotKeyProfile profile, nint handle)
    {
        public readonly Action<HotKeyEventArgs> Handler = handler;
        public readonly HotKeyProfile Profile = profile;
        public readonly nint Handle = handle;
    }
}