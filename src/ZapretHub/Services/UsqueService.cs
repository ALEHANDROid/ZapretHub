using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;

namespace ZapretHub.Services;

/// <summary>
/// Manages the embedded portable Cloudflare WARP client (Diniboy1123/usque, MIT)
/// in loopback HTTP-proxy mode over MASQUE HTTP/2 so Split-PAC and Psiphon can
/// bootstrap past TSPU without installing Cloudflare WARP Desktop or TUN adapters.
/// </summary>
public static class UsqueService
{
    private static readonly SemaphoreSlim LifecycleGate = new(1, 1);
    private static readonly object Sync = new();
    private static Process? _proc;
    private static int _activePort;
    private static string _lastLogLine = "";
    private static string _lastStatus = "Остановлен";

    public static string ConfigPath => Path.Combine(ConfigService.AppDataDir, "usque-config.json");

    public static bool IsRunning
    {
        get
        {
            lock (Sync)
            {
                try { return _proc is { HasExited: false }; }
                catch { return false; }
            }
        }
    }

    public static int ActivePort { get { lock (Sync) return _activePort; } }
    public static string LastStatus { get { lock (Sync) return _lastStatus; } }

    public static string FindUsqueExe() =>
        File.Exists(ConfigService.EmbeddedUsquePath) ? ConfigService.EmbeddedUsquePath : "";

    public static async Task<(bool Ok, int Port, string Message)> StartAsync(
        int preferredPort = 40010,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await LifecycleGate.WaitAsync(ct);
        try
        {
            int existingPort;
            lock (Sync)
            {
                existingPort = (_proc is { HasExited: false } && _activePort > 0) ? _activePort : 0;
            }
            if (existingPort > 0 && await NetworkHelpers.CanConnectLoopbackAsync(existingPort, 300, ct))
                return (true, existingPort, LastStatus);

            var exe = FindUsqueExe();
            if (string.IsNullOrEmpty(exe))
            {
                SetStatus("usque.exe не найден в core\\");
                return (false, 0, LastStatus);
            }

            StopCoreSync();

            if (!UsqueHelper.HasValidConfig(ConfigPath))
                progress?.Report("Регистрация встроенного WARP (usque)...");

            var (regOk, regErr) = await UsqueHelper.EnsureRegisteredAsync(exe, ConfigPath, ct);
            if (!regOk)
            {
                SetStatus($"Ошибка регистрации usque: {regErr}");
                return (false, 0, LastStatus);
            }

            var port = NetworkHelpers.PickFreePort(preferredPort is >= 1024 and <= 65535 ? preferredPort : 40010);
            progress?.Report($"Запуск встроенного WARP (usque HTTP/2, 127.0.0.1:{port})...");
            SetStatus($"Запуск (127.0.0.1:{port})...");
            lock (Sync) _lastLogLine = "";

            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(ConfigPath);
            psi.ArgumentList.Add("http-proxy");
            psi.ArgumentList.Add("-b");
            psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(port.ToString());
            psi.ArgumentList.Add("--http2");
            psi.ArgumentList.Add("--always-reconnect");

            var proc = Process.Start(psi);
            if (proc == null)
            {
                SetStatus("Не удалось запустить usque.exe");
                return (false, 0, LastStatus);
            }

            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    lock (Sync) _lastLogLine = e.Data.Trim();
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    lock (Sync) _lastLogLine = e.Data.Trim();
            };
            proc.Exited += (_, _) =>
            {
                lock (Sync)
                {
                    if (ReferenceEquals(_proc, proc))
                    {
                        _proc = null;
                        _activePort = 0;
                        _lastStatus = "Остановлен";
                    }
                }
                try { proc.Dispose(); } catch { }
            };
            proc.EnableRaisingEvents = true;
            if (proc.HasExited)
            {
                try { proc.Dispose(); } catch { }
                SetStatus("usque.exe завершился сразу после запуска");
                return (false, 0, LastStatus);
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            lock (Sync)
            {
                _proc = proc;
                _activePort = port;
            }

            var connected = await WaitForWarpTraceAsync(port, proc, ct);
            if (!connected)
            {
                string detail;
                lock (Sync) detail = _lastLogLine;
                StopCoreSync();
                SetStatus(string.IsNullOrEmpty(detail)
                    ? "usque не успел подключиться"
                    : $"usque не подключился: {NetworkHelpers.Truncate(detail, 120)}");
                return (false, 0, LastStatus);
            }

            SetStatus($"Активен (127.0.0.1:{port}, HTTP/2)");
            progress?.Report($"Встроенный WARP (usque) готов ({port})");
            return (true, port, LastStatus);
        }
        catch (OperationCanceledException)
        {
            StopCoreSync();
            return (false, 0, "Отменено.");
        }
        catch (Exception ex)
        {
            StopCoreSync();
            SetStatus($"Ошибка usque: {ex.Message}");
            return (false, 0, LastStatus);
        }
        finally
        {
            LifecycleGate.Release();
        }
    }

    public static void Stop()
    {
        if (!LifecycleGate.Wait(TimeSpan.FromSeconds(3)))
        {
            StopCoreSync();
            return;
        }
        try { StopCoreSync(); }
        finally { LifecycleGate.Release(); }
    }

    private static void StopCoreSync()
    {
        Process? procToKill;
        lock (Sync)
        {
            procToKill = _proc;
            _proc = null;
            _activePort = 0;
        }
        FileIo.KillAndDispose(ref procToKill, 2000);
        SetStatus("Остановлен");
    }

    private static async Task<bool> WaitForWarpTraceAsync(int port, Process proc, CancellationToken ct)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy($"http://127.0.0.1:{port}"),
            ConnectTimeout = TimeSpan.FromSeconds(3)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
        var sw = Stopwatch.StartNew();
        var deadline = TimeSpan.FromSeconds(22);

        while (sw.Elapsed < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited) return false;

            if (await NetworkHelpers.CanConnectLoopbackAsync(port, 300, ct))
            {
                try
                {
                    var trace = await client.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", ct);
                    if (trace.Contains("warp=on", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
            }
            await Task.Delay(600, ct);
        }
        return false;
    }

    private static void SetStatus(string status)
    {
        lock (Sync) _lastStatus = status;
    }
}
