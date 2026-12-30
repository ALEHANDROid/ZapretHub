using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZapretHub.Services;

public sealed partial class TorService : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly object _sync = new();
    private Process? _torProcess;
    private bool _ownsSysProxy;

    [GeneratedRegex(@"Bootstrapped\s+(\d+)%(?:\s*\(([^)]+)\))?:\s*(.+)$")]
    private static partial Regex BootstrapRegex();

    [GeneratedRegex(@"^(?:Bridge\s+)?(?:obfs4|webtunnel|snowflake|meek_lite|scramblesuit|conjure|\d{1,3}(?:\.\d{1,3}){3}:\d+|\[[0-9a-fA-F:]+\]:\d+)\s+\S", RegexOptions.IgnoreCase)]
    private static partial Regex SafeBridgeLineRegex();

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                try { return _torProcess is { HasExited: false }; }
                catch { return false; }
            }
        }
    }

    public int BootstrapPercent { get; private set; }
    public string LastStatus { get; private set; } = "Остановлен";
    public event Action<string>? LogReceived;
    public event Action<int, string>? BootstrapChanged;

    public static string FindTorExe()
    {
        var baseDir = ConfigService.AppBaseDir;
        var candidates = new[]
        {
            Path.Combine(baseDir, "tor", "tor", "tor.exe"),
            Path.Combine(baseDir, "tor", "tor.exe"),
            Path.Combine(baseDir, "core", "tor", "tor.exe")
        };
        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    public static string FindPtDir(string torExe)
    {
        if (string.IsNullOrEmpty(torExe)) return "";
        var dir = Path.Combine(Path.GetDirectoryName(torExe)!, "pluggable_transports");
        return Directory.Exists(dir) ? dir : "";
    }

    public static string FindGeoIpFile(string torExe, string fileName)
    {
        if (string.IsNullOrEmpty(torExe)) return "";
        var torRoot = Path.GetDirectoryName(Path.GetDirectoryName(torExe)!) ?? "";
        var p1 = Path.Combine(torRoot, "data", fileName);
        if (File.Exists(p1)) return p1;
        var p2 = Path.Combine(Path.GetDirectoryName(torExe)!, fileName);
        return File.Exists(p2) ? p2 : "";
    }

    public static List<string> LoadBuiltInBridges(string transportMode)
    {
        var torExe = FindTorExe();
        var ptDir = FindPtDir(torExe);
        var cfgPath = Path.Combine(ptDir, "pt_config.json");
        var list = new List<string>();
        if (!File.Exists(cfgPath)) return list;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty("bridges", out var bridgesObj)) return list;
            var key = transportMode.ToLowerInvariant() switch
            {
                "snowflake" => "snowflake",
                "obfs4" => "obfs4",
                "meek" or "meek_lite" => "meek",
                _ => ""
            };
            if (string.IsNullOrEmpty(key) || !bridgesObj.TryGetProperty(key, out var arr)) return list;
            foreach (var el in arr.EnumerateArray())
            {
                var s = el.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
        }
        catch { }

        return list;
    }

    public static string BridgesFilePath => Path.Combine(ConfigService.AppDataDir, "tor-bridges.txt");

    public static string LoadCustomBridgesText()
    {
        try { return File.Exists(BridgesFilePath) ? File.ReadAllText(BridgesFilePath, Encoding.UTF8) : ""; }
        catch { return ""; }
    }

    public static void SaveCustomBridgesText(string? text)
    {
        var normalized = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
        FileIo.WriteAllTextAtomic(BridgesFilePath, normalized, Utf8NoBom);
    }

    private static string QuoteTorPath(string path) => "\"" + path.Replace('\\', '/').Replace("\"", "\\\"") + "\"";

    public static string BuildTorrc(
        string torExe,
        string transportMode,
        int socksPort,
        int httpTunnelPort,
        IEnumerable<string> customBridges)
    {
        if (socksPort is < 1024 or > 65535) throw new ArgumentException("Порт Tor SOCKS5 должен быть 1024–65535.");
        if (httpTunnelPort is not 0 and (< 1024 or > 65535)) throw new ArgumentException("Порт Tor HTTP должен быть 0 или 1024–65535.");

        var stateDir = Path.Combine(ConfigService.AppDataDir, "tor-state");
        Directory.CreateDirectory(stateDir);
        var ptDir = FindPtDir(torExe);

        var sb = new StringBuilder();
        sb.AppendLine($"SocksPort 127.0.0.1:{socksPort}");
        if (httpTunnelPort > 0)
            sb.AppendLine($"HTTPTunnelPort 127.0.0.1:{httpTunnelPort}");
        sb.AppendLine($"DataDirectory {QuoteTorPath(stateDir)}");
        sb.AppendLine("Log notice stdout");

        var geoip = FindGeoIpFile(torExe, "geoip");
        var geoip6 = FindGeoIpFile(torExe, "geoip6");
        if (!string.IsNullOrEmpty(geoip)) sb.AppendLine($"GeoIPFile {QuoteTorPath(geoip)}");
        if (!string.IsNullOrEmpty(geoip6)) sb.AppendLine($"GeoIPv6File {QuoteTorPath(geoip6)}");

        var mode = (transportMode ?? "snowflake").ToLowerInvariant();
        if (mode != "direct")
        {
            var lyrebird = Path.Combine(ptDir, "lyrebird.exe");
            var conjure = Path.Combine(ptDir, "conjure-client.exe");

            if (File.Exists(lyrebird))
                sb.AppendLine($"ClientTransportPlugin meek_lite,obfs2,obfs3,obfs4,scramblesuit,webtunnel,snowflake exec {QuoteTorPath(lyrebird)}");
            if (File.Exists(conjure))
                sb.AppendLine($"ClientTransportPlugin conjure exec {QuoteTorPath(conjure)} -registerURL https://registration.refraction.network/api");

            var bridges = mode == "custom"
                ? ValidateBridgeLines(customBridges)
                : ValidateBridgeLines(LoadBuiltInBridges(mode));

            if (bridges.Count == 0 && mode == "custom")
                throw new InvalidOperationException("Для режима custom добавьте хотя бы одну валидную строку моста (obfs4 / webtunnel / snowflake).");

            if (bridges.Count > 0)
            {
                sb.AppendLine("UseBridges 1");
                foreach (var b in bridges)
                {
                    var line = b.StartsWith("Bridge ", StringComparison.OrdinalIgnoreCase) ? b : $"Bridge {b}";
                    sb.AppendLine(line);
                }
            }
        }

        return sb.ToString();
    }

    private static List<string> ValidateBridgeLines(IEnumerable<string> rawLines)
    {
        var result = new List<string>();
        foreach (var raw in rawLines)
        {
            if (raw == null) continue;
            // Block torrc directive injection via control chars or line continuations
            if (raw.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0) continue;
            var s = raw.Trim();
            if (string.IsNullOrEmpty(s) || s.StartsWith('#') || s.EndsWith('\\')) continue;
            if (!SafeBridgeLineRegex().IsMatch(s)) continue;
            result.Add(s);
        }
        return result;
    }

    public string Start(
        string transportMode,
        int socksPort,
        int httpTunnelPort,
        string? customBridgesText,
        bool setSystemHttpProxy)
    {
        // Validate everything BEFORE stopping an existing working instance or touching system proxy
        var torExe = FindTorExe();
        if (string.IsNullOrEmpty(torExe))
            throw new FileNotFoundException("tor.exe не найден. Положите официальный Tor Expert Bundle в папку tor\\ рядом с ZapretHub.exe.");

        var bridges = (customBridgesText ?? "")
            .Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var torrcContent = BuildTorrc(torExe, transportMode, socksPort, httpTunnelPort, bridges);
        var torrcPath = Path.Combine(ConfigService.AppDataDir, "tor-state", "torrc");

        Stop();

        FileIo.WriteAllTextAtomic(torrcPath, torrcContent, Utf8NoBom);
        BootstrapPercent = 0;
        LastStatus = $"Запуск Tor ({transportMode})...";
        SafeRaiseBootstrap(0, LastStatus);

        var psi = new ProcessStartInfo(torExe)
        {
            WorkingDirectory = Path.GetDirectoryName(torExe)!,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(torrcPath);

        var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => HandleOutputLine(e.Data);
        proc.ErrorDataReceived += (_, e) => HandleOutputLine(e.Data);
        proc.Exited += (_, _) =>
        {
            bool owned;
            bool clearProxy;
            lock (_sync)
            {
                owned = ReferenceEquals(_torProcess, proc);
                if (owned)
                {
                    _torProcess = null;
                    clearProxy = _ownsSysProxy;
                    _ownsSysProxy = false;
                }
                else clearProxy = false;
            }
            try { proc.Dispose(); } catch { }
            if (owned)
            {
                BootstrapPercent = 0;
                LastStatus = "Остановлен";
                if (clearProxy) VpnHybridService.ClearOwnedSystemProxy("tor");
                SafeRaiseBootstrap(0, LastStatus);
            }
        };
        proc.EnableRaisingEvents = true;

        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Не удалось запустить tor.exe.");
        }

        lock (_sync) _torProcess = proc;
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        // Confirm tor.exe survived initial config parse before flipping Windows system proxy
        if (proc.WaitForExit(300))
        {
            Stop();
            throw new InvalidOperationException("tor.exe завершился сразу после запуска (проверьте torrc/мосты).");
        }

        if (setSystemHttpProxy && httpTunnelPort > 0)
        {
            VpnHybridService.SetOwnedSystemProxy("tor", $"127.0.0.1:{httpTunnelPort}");
            lock (_sync) _ownsSysProxy = true;
        }

        return $"Tor запущен ({transportMode}): SOCKS5 127.0.0.1:{socksPort}" + (httpTunnelPort > 0 ? $", HTTP 127.0.0.1:{httpTunnelPort}" : "");
    }

    private void HandleOutputLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        try { LogReceived?.Invoke(line); } catch { }
        var m = BootstrapRegex().Match(line);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var pct))
        {
            BootstrapPercent = pct;
            LastStatus = pct >= 100 ? "Готов (100%)" : $"Подключение {pct}%: {m.Groups[3].Value.Trim()}";
            SafeRaiseBootstrap(pct, LastStatus);
        }
    }

    public void Stop(bool? clearSystemProxyOverride = null)
    {
        Process? procToKill;
        bool clearProxy;
        lock (_sync)
        {
            procToKill = _torProcess;
            _torProcess = null;
            clearProxy = _ownsSysProxy || clearSystemProxyOverride == true;
            _ownsSysProxy = false;
        }

        FileIo.KillAndDispose(ref procToKill, 2000);
        if (clearProxy) VpnHybridService.ClearOwnedSystemProxy("tor");

        LastStatus = "Остановлен";
        BootstrapPercent = 0;
        SafeRaiseBootstrap(0, LastStatus);
    }

    private void SafeRaiseBootstrap(int pct, string status)
    {
        try { BootstrapChanged?.Invoke(pct, status); } catch { }
    }

    public void Dispose() => Stop();
}
