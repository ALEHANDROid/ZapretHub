using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ZapretHub.Services;

/// <summary>
/// Headless runner for Psiphon-Labs psiphon-tunnel-core (ConsoleClient, GPL-3.0)
/// when the user places the binary in core\ and a valid config in data\psiphon.config.
/// Zero GUI, zero window, zero taskbar button, zero tray icon.
/// Server lists auto-update and persist inside data\psiphon-state\.
/// </summary>
public static class PsiphonCoreService
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly object Sync = new();
    private static Process? _proc;
    private static TaskCompletionSource<bool>? _tunnelReadyTcs;

    public static string ConfigPath => Path.Combine(ConfigService.AppDataDir, "psiphon.config");
    public static string RuntimeConfigPath => Path.Combine(ConfigService.AppDataDir, "psiphon-runtime.config");
    public static string StateDir => Path.Combine(ConfigService.AppDataDir, "psiphon-state");
    public static string SeedServerListPath => Path.Combine(ConfigService.AppDataDir, "server_list.dat");

    public static bool IsRunning
    {
        get
        {
            lock (Sync) return _proc is { HasExited: false };
        }
    }

    public static string FindCoreExe()
    {
        if (File.Exists(ConfigService.EmbeddedPsiphonCorePath))
            return ConfigService.EmbeddedPsiphonCorePath;
        if (File.Exists(ConfigService.EmbeddedPsiphonCoreI686Path))
            return ConfigService.EmbeddedPsiphonCoreI686Path;
        return "";
    }

    public static bool IsConfigured
    {
        get
        {
            var exe = FindCoreExe();
            if (string.IsNullOrEmpty(exe)) return false;
            try { return File.Exists(ConfigPath) && new FileInfo(ConfigPath).Length > 20; }
            catch { return false; }
        }
    }

    public static async Task<(bool Ok, string Message)> StartAsync(
        int httpPort,
        int socksPort,
        string upstreamProxyUrl,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var exe = FindCoreExe();
        if (string.IsNullOrEmpty(exe))
            return (false, "psiphon-tunnel-core не найден в core\\.");
        if (!File.Exists(ConfigPath))
            return (false, "data\\psiphon.config не найден.");

        Stop();

        try
        {
            Directory.CreateDirectory(StateDir);
            var baseJson = await File.ReadAllTextAsync(ConfigPath, Encoding.UTF8, ct);
            var root = JsonNode.Parse(baseJson)?.AsObject()
                ?? throw new InvalidDataException("data\\psiphon.config не является корректным JSON-объектом.");

            root["LocalHttpProxyPort"] = httpPort;
            root["LocalSocksProxyPort"] = socksPort;
            root["DataRootDirectory"] = StateDir;
            root["EmitDiagnosticNotices"] = true;
            if (!string.IsNullOrWhiteSpace(upstreamProxyUrl))
                root["UpstreamProxyURL"] = upstreamProxyUrl;
            else
                root.Remove("UpstreamProxyURL");

            await File.WriteAllTextAsync(RuntimeConfigPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), Utf8NoBom, ct);

            var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-config");
            psi.ArgumentList.Add(RuntimeConfigPath);
            if (File.Exists(SeedServerListPath))
            {
                psi.ArgumentList.Add("-serverList");
                psi.ArgumentList.Add(SeedServerListPath);
            }

            progress?.Report("Запуск headless psiphon-tunnel-core...");
            var proc = Process.Start(psi);
            if (proc == null)
                return (false, "Не удалось запустить psiphon-tunnel-core.");

            void HandleNotice(string? line)
            {
                if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{')) return;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (!doc.RootElement.TryGetProperty("noticeType", out var nt)) return;
                    if (nt.GetString() == "Tunnels" &&
                        doc.RootElement.TryGetProperty("data", out var data) &&
                        data.TryGetProperty("count", out var cnt) &&
                        cnt.GetInt32() >= 1)
                    {
                        readyTcs.TrySetResult(true);
                    }
                }
                catch { }
            }

            proc.OutputDataReceived += (_, e) => HandleNotice(e.Data);
            proc.ErrorDataReceived += (_, e) => HandleNotice(e.Data);
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) => readyTcs.TrySetResult(false);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            lock (Sync)
            {
                _proc = proc;
                _tunnelReadyTcs = readyTcs;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(40));
            using var reg = timeoutCts.Token.Register(() => readyTcs.TrySetCanceled(timeoutCts.Token));

            var connected = await readyTcs.Task;
            if (!connected)
            {
                Stop();
                return (false, "psiphon-tunnel-core завершился до установки туннеля.");
            }
            return (true, $"Headless psiphon-tunnel-core активен (HTTP :{httpPort}, SOCKS5 :{socksPort})");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Stop();
            return (false, "Таймаут подключения psiphon-tunnel-core (40 с).");
        }
        catch (OperationCanceledException)
        {
            Stop();
            return (false, "Отменено.");
        }
        catch (Exception ex)
        {
            Stop();
            return (false, $"Ошибка psiphon-tunnel-core: {ex.Message}");
        }
    }

    public static void Stop()
    {
        Process? procToKill;
        lock (Sync)
        {
            procToKill = _proc;
            _proc = null;
            _tunnelReadyTcs?.TrySetResult(false);
            _tunnelReadyTcs = null;
        }
        if (procToKill == null) return;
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
}
