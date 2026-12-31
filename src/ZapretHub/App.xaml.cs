using System.Diagnostics;
using System.IO;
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
            if (e.Args[i].Equals("--wait-pid", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(e.Args[i + 1], out var oldPid) &&
                oldPid > 0 && oldPid != Environment.ProcessId)
            {
                try
                {
                    using var old = Process.GetProcessById(oldPid);
                    old.WaitForExit(8000);
                }
                catch { }
            }
        }

        // Handle --minimized (used by Windows login autostart)
        StartMinimizedArg = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        // Handle --install / --uninstall / --autostart-* headless modes before single-instance locking
        var isInstall = e.Args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase));
        var isUninstall = e.Args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));
        var isAutostartOn = e.Args.Any(a => a.Equals("--autostart-on", StringComparison.OrdinalIgnoreCase));
        var isAutostartOff = e.Args.Any(a => a.Equals("--autostart-off", StringComparison.OrdinalIgnoreCase));
        _headlessMode = isInstall || isUninstall || isAutostartOn || isAutostartOff;
        if (isAutostartOn || isAutostartOff)
        {
            try
            {
                InstallService.SetAutostart(isAutostartOn, Environment.ProcessPath);
                Shutdown(0);
            }
            catch { Shutdown(1); }
            return;
        }
        if (isInstall)
        {
            var desktop = e.Args.Any(a => a.Equals("--desktop", StringComparison.OrdinalIgnoreCase));
            var autostart = e.Args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
            if (!ZapretServiceManager.IsAdministrator())
            {
                try { InstallService.LaunchElevatedInstall(desktop, autostart); Shutdown(0); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Установка ZapretHub", MessageBoxButton.OK, MessageBoxImage.Warning); Shutdown(1); }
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
                try { InstallService.LaunchElevatedUninstall(quiet); Shutdown(0); }
                catch (Exception ex)
                {
                    if (!quiet) MessageBox.Show(ex.Message, "Удаление ZapretHub", MessageBoxButton.OK, MessageBoxImage.Warning);
                    Shutdown(1);
                }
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

    private static bool _showingUnhandled;
    private static bool _headlessMode;

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_showWaitHandle != null)
            {
                using var done = new ManualResetEvent(false);
                if (_showWaitHandle.Unregister(done)) done.WaitOne(1000);
            }
        }
        catch { }
        try
        {
            if (_exitWaitHandle != null)
            {
                using var done = new ManualResetEvent(false);
                if (_exitWaitHandle.Unregister(done)) done.WaitOne(1000);
            }
        }
        catch { }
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
        e.Handled = true;
        var path = TryLogCrash("UI", e.Exception);
        if (_headlessMode || _showingUnhandled) return;
        _showingUnhandled = true;
        var startupFailed = MainWindow?.IsLoaded != true;
        try
        {
            var title = startupFailed ? "Не удалось открыть ZapretHub." : "Ошибка интерфейса.";
            var log = path == null ? "" : $"\n\nЖурнал ошибок\n{path}";
            MessageBox.Show($"{title}\n{e.Exception.GetBaseException().Message}{log}",
                "ZapretHub", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _showingUnhandled = false;
            // OnExplicitShutdown would otherwise leave a failed launch holding the instance lock.
            if (startupFailed) Shutdown(1);
        }
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is not Exception ex) return;
        TryLogCrash("FATAL", ex);
        if (_headlessMode || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA) return;
        try { MessageBox.Show($"Критическая ошибка:\n{ex.Message}", "ZapretHub", MessageBoxButton.OK, MessageBoxImage.Error); } catch { }
    }

    private static string? TryLogCrash(string kind, Exception ex)
    {
        try
        {
            var directory = Directory.CreateDirectory(ConfigService.AppDataDir);
            var path = Path.Combine(directory.FullName, "crash.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] v{typeof(App).Assembly.GetName().Version} {kind}: {ex}\r\n\r\n");
            return path;
        }
        catch { return null; }
    }
}
