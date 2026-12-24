using System;
using System.Windows;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using ExplorerTabUtility.UI.Views;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Managers;

namespace ExplorerTabUtility;

// ReSharper disable once RedundantExtendsListEntry
public partial class App : Application
{
    private Mutex? _mutex;
    private DesktopCommandPipe? _desktopPipe;

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        var hasDesktopCommand = DesktopCommands.TryParse(e.Args, out var command);
        if (hasDesktopCommand && !DesktopCommands.IsValid(command))
        {
            Shutdown(2);
            return;
        }

        _mutex = new Mutex(true, Constants.MutexId, out var createdNew);

        if (createdNew)
        {
            base.OnStartup(e);
            SetupTooltipBehavior();

            SettingsManager.SyncStartupSetting(RegistryManager.IsStartupEnabled);
            var window = new MainWindow();
            _desktopPipe = new DesktopCommandPipe(action =>
                Dispatcher.BeginInvoke(new Action(() => window.RunDesktopCommand(action))));
            DesktopCommands.SyncAtStartup();
            if (hasDesktopCommand)
                Dispatcher.BeginInvoke(new Action(() => window.RunDesktopCommand(command)));
            return;
        }

        if (hasDesktopCommand)
        {
            Shutdown(DesktopCommandPipe.Forward(command) ? 0 : 1);
            return;
        }

        CustomMessageBox.Show("""
                              Another instance is already running.
                              Check in System Tray Icons.
                              """, Constants.AppName, icon: MessageBoxImage.Information);
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _desktopPipe?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
        FailureLog.Write(e.IsTerminating ? "AppDomain terminating" : "AppDomain unhandled", e.ExceptionObject);

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) =>
        FailureLog.Write("WPF dispatcher unhandled", e.Exception);

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e) =>
        FailureLog.Write("Task exception unobserved", e.Exception);

    private static void SetupTooltipBehavior()
    {
        ToolTipService.ShowDurationProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(3500));
        ToolTipService.InitialShowDelayProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(1700));
        ToolTipService.BetweenShowDelayProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(150));
        ToolTipService.ShowsToolTipOnKeyboardFocusProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(false));
    }
}
