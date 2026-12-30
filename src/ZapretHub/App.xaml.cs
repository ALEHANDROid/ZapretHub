using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ZapretHub.Services;
using MessageBox = System.Windows.MessageBox;

namespace ZapretHub;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\ZapretHub_SingleInstance_v2";
    private const string ShowEventName = @"Local\ZapretHub_Show_v2";
    private const string ExitEventName = @"Local\ZapretHub_Exit_v2";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private EventWaitHandle? _exitEvent;
    private RegisteredWaitHandle? _showWaitHandle;
    private RegisteredWaitHandle? _exitWaitHandle;

    public static event Action? ShowWindowRequested;
    public static event Action? ExitRequested;
    public static bool StartMinimizedArg { get; private set; }

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // If launched with --wait-pid <pid> (e.g. UAC relaunch), wait cleanly for the old process to exit first
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i].Equals("--wait-pid", StringComparison.OrdinalIgnoreCase) && int.TryParse(e.Args[i + 1], out var oldPid))
            {
                try
                {
                    using var old = Process.GetProcessById(oldPid);
                    old.WaitForExit(6000);
                }
                catch { }
            }
        }

        // Handle --minimized (used by Windows login autostart)
        StartMinimizedArg = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        // Handle --install / --uninstall headless modes before single-instance locking
        var isInstall = e.Args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase));
        var isUninstall = e.Args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));
        if (isInstall)
        {
            var desktop = e.Args.Any(a => a.Equals("--desktop", StringComparison.OrdinalIgnoreCase));
            var autostart = e.Args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
            if (!ZapretServiceManager.IsAdministrator())
            {
                try { InstallService.LaunchElevatedInstall(desktop, autostart); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Установка ZapretHub", MessageBoxButton.OK, MessageBoxImage.Warning); }
                Shutdown(0);
                return;
            }
            var (ok, msg) = Task.Run(() => InstallService.InstallFromCurrentAsync(desktop, autostart)).GetAwaiter().GetResult();
            if (!ok)
                MessageBox.Show(msg, "Ошибка установки", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(ok ? 0 : 1);
            return;
        }
        if (isUninstall)
        {
            var quiet = e.Args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase));
            if (!ZapretServiceManager.IsAdministrator())
            {
                try { InstallService.LaunchElevatedUninstall(quiet); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Удаление ZapretHub", MessageBoxButton.OK, MessageBoxImage.Warning); }
                Shutdown(0);
                return;
            }
            bool removeData = false;
            if (!quiet)
            {
                var confirm = MessageBox.Show(
                    "Удалить ZapretHub с компьютера (службы zapret/WinDivert, автозапуск, ярлыки и папку Program Files\\ZapretHub)?",
                    "Удаление ZapretHub",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) { Shutdown(0); return; }
                var dataConfirm = MessageBox.Show(
                    "Также удалить пользовательские настройки и ключи в %LocalAppData%\\ZapretHub?",
                    "Удаление данных ZapretHub",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                removeData = dataConfirm == MessageBoxResult.Yes;
            }
            var (ok, msg) = Task.Run(() => InstallService.UninstallAsync(removeData, quiet)).GetAwaiter().GetResult();
            if (!quiet)
                MessageBox.Show(msg, ok ? "Удаление ZapretHub" : "Ошибка удаления", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Error);
            Shutdown(ok ? 0 : 1);
            return;
        }

        var isAdmin = ZapretServiceManager.IsAdministrator();
        var acquired = false;
        try
        {
            _instanceMutex = new Mutex(true, MutexName, out acquired);
            if (!acquired && isAdmin)
            {
                // User launched an elevated copy while a normal copy is already open:
                // politely ask the old non-elevated instance to close so only the elevated copy stays!
                TrySignal(ExitEventName);
                try { acquired = _instanceMutex.WaitOne(5000); }
                catch (AbandonedMutexException) { acquired = true; }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // An elevated instance already owns the mutex; wake it up and exit cleanly.
            acquired = false;
        }

        if (!acquired)
        {
            TrySignal(ShowEventName);
            Shutdown(0);
            return;
        }

        StartIpcListeners();
        KickGeoBypassService.CleanupStalePacOnStartup();
        base.OnStartup(e);
    }

    private void StartIpcListeners()
    {
        try { _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName); } catch { }
        try { _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName); } catch { }

        if (_showEvent != null)
        {
            _showWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                _showEvent,
                static (_, timedOut) =>
                {
                    if (!timedOut)
                        Current?.Dispatcher.BeginInvoke(() => ShowWindowRequested?.Invoke());
                },
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        if (_exitEvent != null)
        {
            _exitWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                _exitEvent,
                static (_, timedOut) =>
                {
                    if (!timedOut)
                        Current?.Dispatcher.BeginInvoke(() => ExitRequested?.Invoke());
                },
                null,
                Timeout.Infinite,
                executeOnlyOnce: true);
        }
    }

    private static void TrySignal(string name)
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(name);
            ev.Set();
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _showWaitHandle?.Unregister(null); } catch { }
        try { _exitWaitHandle?.Unregister(null); } catch { }
        _showWaitHandle = null;
        _exitWaitHandle = null;
        try { _showEvent?.Dispose(); } catch { }
        try { _exitEvent?.Dispose(); } catch { }
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"Ошибка интерфейса:\n{e.Exception.Message}", "ZapretHub", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            MessageBox.Show($"Критическая ошибка:\n{ex.Message}", "ZapretHub", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
