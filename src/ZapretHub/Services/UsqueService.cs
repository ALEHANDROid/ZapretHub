using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace ZapretHub.Services;

/// <summary>
/// Manages the embedded portable Cloudflare WARP client (Diniboy1123/usque, MIT)
/// in loopback HTTP-proxy mode over MASQUE HTTP/2 so Psiphon can bootstrap past
/// TSPU without requiring Cloudflare WARP Desktop installation or TUN adapters.
/// </summary>
public static class UsqueService
{
    private static readonly object Sync = new();
    private static Process? _proc;
    private static int _activePort;
    private static string _lastLogLine = "";

    public static string ConfigPath => Path.Combine(ConfigService.AppDataDir, "usque-config.json");

    public static bool IsRunning
    {
        get
        {
            lock (Sync) return _proc is { HasExited: false };
        }
    }

    public static int ActivePort
    {
        get
        {
            lock (Sync) return _activePort;
        }
    }

    public static string LastStatus { get; private set; } = "Остановлен";

    public static string FindUsqueExe()
    {
        var embedded = ConfigService.EmbeddedUsquePath;
        return File.Exists(embedded) ? embedded : "";
    }

    public static async Task<(bool Ok, int Port, string Message)> StartAsync(
        int preferredPort = 40010,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        int existingPort;
        lock (Sync)
        {
            existingPort = (_proc is { HasExited: false } && _activePort > 0) ? _activePort : 0;
        }
        if (existingPort > 0 && await CanConnectLoopbackAsync(existingPort, 300))
            return (true, existingPort, LastStatus);

        var exe = FindUsqueExe();
        if (string.IsNullOrEmpty(exe))
        {
            LastStatus = "usque.exe не найден в core\\";
            return (false, 0, LastStatus);
        }

        Stop();

        try
        {
            var (regOk, regErr) = await EnsureRegisteredAsync(exe, progress, ct);
            if (!regOk)
            {
                LastStatus = $"Ошибка регистрации usque: {regErr}";
                return (false, 0, LastStatus);
            }

            var port = PickFreePort(preferredPort is >= 1024 and <= 65535 ? preferredPort : 40010);
            progress?.Report($"Запуск встроенного WARP (usque HTTP/2, 127.0.0.1:{port})...");
            LastStatus = $"Запуск (127.0.0.1:{port})...";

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
                LastStatus = "Не удалось запустить usque.exe";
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
                Stop();
                LastStatus = string.IsNullOrEmpty(detail)
                    ? "usque не успел подключиться"
                    : $"usque не подключился: {Truncate(detail, 120)}";
                return (false, 0, LastStatus);
            }

            LastStatus = $"Активен (127.0.0.1:{port}, HTTP/2)";
            progress?.Report($"Встроенный WARP (usque) готов ({port})");
            return (true, port, LastStatus);
        }
        catch (OperationCanceledException)
        {
            Stop();
            return (false, 0, "Отменено.");
        }
        catch (Exception ex)
        {
            Stop();
            LastStatus = $"Ошибка usque: {ex.Message}";
            return (false, 0, LastStatus);
        }
    }

    public static void Stop()
    {
        Process? procToKill;
        lock (Sync)
        {
            procToKill = _proc;
            _proc = null;
            _activePort = 0;
        }

        if (procToKill != null)
        {
            try
            {
                if (!procToKill.HasExited)
                {
                    procToKill.Kill(entireProcessTree: true);
                    procToKill.WaitForExit(2000);
                }
            }
            catch { }
            finally { procToKill.Dispose(); }
        }

        LastStatus = "Остановлен";
    }

    private static async Task<(bool Ok, string Error)> EnsureRegisteredAsync(
        string exe,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        try
        {
            if (File.Exists(ConfigPath) && new FileInfo(ConfigPath).Length > 50)
                return (true, "");
        }
        catch { }

        Directory.CreateDirectory(ConfigService.AppDataDir);
        progress?.Report("Регистрация встроенного WARP (usque)...");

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
        psi.ArgumentList.Add("register");
        psi.ArgumentList.Add("-a");

        using var proc = Process.Start(psi);
        if (proc == null) return (false, "не удалось запустить usque.exe");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
            return (false, "таймаут регистрации (25 с)");
        }

        var stderr = (await stderrTask).Trim();
        var stdout = (await stdoutTask).Trim();

        if (proc.ExitCode == 0 && File.Exists(ConfigPath) && new FileInfo(ConfigPath).Length > 50)
            return (true, "");

        var errText = !string.IsNullOrEmpty(stderr) ? stderr : stdout;
        var lastLine = errText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? $"exit {proc.ExitCode}";
        return (false, Truncate(lastLine, 140));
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

        for (int attempt = 1; attempt <= 15; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited) return false;

            if (await CanConnectLoopbackAsync(port, 300))
            {
                try
                {
                    var trace = await client.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", ct);
                    if (trace.Contains("warp=on", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
            }

            await Task.Delay(800, ct);
        }
        return false;
    }

    private static async Task<bool> CanConnectLoopbackAsync(int port, int timeoutMs)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await tcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            return tcp.Connected;
        }
        catch { return false; }
    }

    private static int PickFreePort(int preferred)
    {
        if (IsPortAvailable(preferred)) return preferred;
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static bool IsPortAvailable(int port)
    {
        try
        {
            using var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch { return false; }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
