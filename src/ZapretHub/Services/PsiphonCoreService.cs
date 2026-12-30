using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ZapretHub.Services;

/// <summary>
/// Optional BYOC headless runner for official Psiphon-Labs/psiphon-tunnel-core.
/// Activates automatically when core\psiphon-tunnel-core.exe (or -i686.exe) AND
/// user-supplied data\psiphon.config are present. Zero GUI window, zero browser popup.
/// </summary>
public static class PsiphonCoreService
{
    private static readonly SemaphoreSlim LifecycleGate = new(1, 1);
    private static readonly object Sync = new();
    private static Process? _proc;
    private static string _lastNotice = "";

    public static string FindCoreExe()
    {
        if (File.Exists(ConfigService.EmbeddedPsiphonCorePath)) return ConfigService.EmbeddedPsiphonCorePath;
        if (File.Exists(ConfigService.EmbeddedPsiphonCoreI686Path)) return ConfigService.EmbeddedPsiphonCoreI686Path;
        return "";
    }

    public static string ConfigPath => Path.Combine(ConfigService.AppDataDir, "psiphon.config");
    public static string RuntimeConfigPath => Path.Combine(ConfigService.AppDataDir, "psiphon-runtime.config");
    public static string StateDir => Path.Combine(ConfigService.AppDataDir, "psiphon-state");

    public static bool IsConfigured => !string.IsNullOrEmpty(FindCoreExe()) && File.Exists(ConfigPath);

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

    public static string LastNotice { get { lock (Sync) return _lastNotice; } }

    public static async Task<(bool Ok, string Message)> StartAsync(
        int httpPort,
        int socksPort,
        string? upstreamProxyUrl = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await LifecycleGate.WaitAsync(ct);
        try
        {
            var exe = FindCoreExe();
            if (string.IsNullOrEmpty(exe))
                return (false, "psiphon-tunnel-core.exe не найден в core\\.");
            if (!File.Exists(ConfigPath))
                return (false, "data\\psiphon.config не найден (нужен официальный конфиг от Psiphon).");

            StopCoreSync();
            Directory.CreateDirectory(StateDir);

            JsonObject root;
            try
            {
                var baseJson = File.ReadAllText(ConfigPath, Encoding.UTF8);
                var parsed = JsonNode.Parse(baseJson);
                root = parsed as JsonObject ?? throw new InvalidDataException("Корневой элемент должен быть JSON-объектом.");
            }
            catch (Exception ex)
            {
                return (false, $"Некорректный data\\psiphon.config: {ex.Message}");
            }

            root["LocalHttpProxyPort"] = httpPort;
            root["LocalSocksProxyPort"] = socksPort;
            root["DataRootDirectory"] = StateDir;
            root["EstablishTunnelTimeoutSeconds"] = 45;
            root["DisableLocalHTTPProxy"] = false;
            root["DisableLocalSocksProxy"] = false;
            if (!string.IsNullOrWhiteSpace(upstreamProxyUrl))
                root["UpstreamProxyURL"] = upstreamProxyUrl;
            else
                root.Remove("UpstreamProxyURL");

            FileIo.WriteAllTextAtomic(RuntimeConfigPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), new UTF8Encoding(false));

            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = StateDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-config");
            psi.ArgumentList.Add(RuntimeConfigPath);

            var tcsReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Sync) _lastNotice = "";

            var proc = Process.Start(psi);
            if (proc == null)
                return (false, "Не удалось запустить psiphon-tunnel-core.exe.");

            void HandleLine(string? line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                lock (Sync) _lastNotice = NetworkHelpers.Truncate(line.Trim(), 160);
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("noticeType", out var ntEl))
                    {
                        var nt = ntEl.GetString() ?? "";
                        if (nt.Equals("Tunnels", StringComparison.OrdinalIgnoreCase) &&
                            doc.RootElement.TryGetProperty("data", out var data) &&
                            data.TryGetProperty("count", out var cnt) && cnt.GetInt32() > 0)
                        {
                            tcsReady.TrySetResult(true);
                        }
                        else if (nt.Equals("EstablishTunnelTimeout", StringComparison.OrdinalIgnoreCase))
                        {
                            tcsReady.TrySetResult(false);
                        }
                    }
                }
                catch { }
            }

            proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
            proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);
            proc.Exited += (_, _) =>
            {
                bool owned;
                lock (Sync)
                {
                    owned = ReferenceEquals(_proc, proc);
                    if (owned) _proc = null;
                }
                tcsReady.TrySetResult(false);
                try { proc.Dispose(); } catch { }
            };
            proc.EnableRaisingEvents = true;
            if (proc.HasExited)
            {
                try { proc.Dispose(); } catch { }
                return (false, "psiphon-tunnel-core завершился сразу после запуска.");
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            lock (Sync) _proc = proc;
            progress?.Report("Запуск headless psiphon-tunnel-core...");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
            using var reg = timeoutCts.Token.Register(() => tcsReady.TrySetResult(false));

            var connected = await tcsReady.Task;
            if (!connected)
            {
                var detail = LastNotice;
                StopCoreSync();
                return (false, string.IsNullOrEmpty(detail)
                    ? "psiphon-tunnel-core не установил туннель за 45 с."
                    : $"psiphon-tunnel-core: {detail}");
            }

            return (true, "psiphon-tunnel-core подключён (headless)");
        }
        catch (OperationCanceledException)
        {
            StopCoreSync();
            return (false, "Отменено.");
        }
        catch (Exception ex)
        {
            StopCoreSync();
            return (false, $"Ошибка psiphon-tunnel-core: {ex.Message}");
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
        }
        FileIo.KillAndDispose(ref procToKill, 2000);
        try { if (File.Exists(RuntimeConfigPath)) File.Delete(RuntimeConfigPath); } catch { }
    }
}
