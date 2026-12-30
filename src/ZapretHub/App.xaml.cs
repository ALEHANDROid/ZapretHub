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
    private CancellationTokenSource? _ipcCts;

    public static event Action? ShowWindowRequested;
    public static event Action? ExitRequested;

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
        _ipcCts = new CancellationTokenSource();
        try { _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName); } catch { }
        try { _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName); } catch { }

        var token = _ipcCts.Token;
        if (_showEvent != null)
        {
            var ev = _showEvent;
            _ = Task.Run(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    if (ev.WaitOne(400))
                        Current?.Dispatcher.BeginInvoke(() => ShowWindowRequested?.Invoke());
                }
            }, token);
        }
        if (_exitEvent != null)
        {
            var ev = _exitEvent;
            _ = Task.Run(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    if (ev.WaitOne(400))
                    {
                        Current?.Dispatcher.BeginInvoke(() => ExitRequested?.Invoke());
                        break;
                    }
                }
            }, token);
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
        try { _ipcCts?.Cancel(); } catch { }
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
