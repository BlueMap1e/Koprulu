using System.Windows;
using System.Windows.Threading;
using Koprulu.Core.Services;

namespace Koprulu.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\Koprulu_SingleInstance_8F6E6A2C";
    private const string ActivateEventName = @"Local\Koprulu_Activate_8F6E6A2C";

    private int _crashHandled;
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWaitRegistration;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            SignalExistingInstance();
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown(0);
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateWaitRegistration = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => Dispatcher.BeginInvoke(BringMainWindowToFront),
            state: null,
            millisecondsTimeOutInterval: -1,
            executeOnlyOnce: false);

        base.OnStartup(e);
        ComboBoxPopupHelper.Initialize();

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateWaitRegistration?.Unregister(null);
        _activateWaitRegistration = null;

        _activateEvent?.Dispose();
        _activateEvent = null;

        if (_singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { /* ignore */ }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
    }

    private static void SignalExistingInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ActivateEventName, out var existingEvent))
            {
                using (existingEvent)
                {
                    existingEvent.Set();
                }
            }
        }
        catch
        {
            // Ignore cross-session signal failure
        }
    }

    private void BringMainWindowToFront()
    {
        if (MainWindow is not { } window)
            return;

        if (!window.IsVisible)
            window.Show();

        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;

        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (Interlocked.Exchange(ref _crashHandled, 1) != 0)
        {
            e.Handled = true;
            return;
        }

        var logsDir = AppStoragePaths.Resolve().LogsDirectory;
        var crashFile = AppLogger.WriteCrashLog(logsDir, "DispatcherUnhandledException", e.Exception);

        var locationHint = !string.IsNullOrEmpty(crashFile)
            ? $"\n\n崩溃日志已保存至:\n{crashFile}"
            : $"\n\n日志目录:\n{logsDir}";

        MessageBox.Show(
            $"程序遇到未处理的错误并即将退出：\n{e.Exception.Message}{locationHint}",
            "Koprulu 发生意外错误",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        e.Handled = true;
        Shutdown(1);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var logsDir = AppStoragePaths.Resolve().LogsDirectory;
        AppLogger.WriteCrashLog(
            logsDir,
            $"AppDomainUnhandledException (Terminating={e.IsTerminating})",
            e.ExceptionObject as Exception,
            e.ExceptionObject?.ToString());
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        var logsDir = AppStoragePaths.Resolve().LogsDirectory;
        AppLogger.WriteCrashLog(logsDir, "UnobservedTaskException", e.Exception);
        e.SetObserved();
    }
}

