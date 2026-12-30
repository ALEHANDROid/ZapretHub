using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZapretHub.Services;

public sealed partial class TorService
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private Process? _torProcess;

    [GeneratedRegex(@"Bootstrapped\s+(\d+)%(?:\s*\(([^)]+)\))?:\s*(.+)$")]
    private static partial Regex BootstrapRegex();

    public bool IsRunning => _torProcess is { HasExited: false };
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

    public static void SaveCustomBridgesText(string text)
    {
        Directory.CreateDirectory(ConfigService.AppDataDir);
        File.WriteAllText(BridgesFilePath, text.Replace("\r\n", "\n").Replace("\n", "\r\n"), Utf8NoBom);
    }

    public static string BuildTorrc(
        string torExe,
        string transportMode,
        int socksPort,
        int httpTunnelPort,
        IEnumerable<string> customBridges)
    {
        var stateDir = Path.Combine(ConfigService.AppDataDir, "tor-state");
        Directory.CreateDirectory(stateDir);
        var ptDir = FindPtDir(torExe);

        var sb = new StringBuilder();
        sb.AppendLine($"SocksPort 127.0.0.1:{socksPort}");
        if (httpTunnelPort > 0)
            sb.AppendLine($"HTTPTunnelPort 127.0.0.1:{httpTunnelPort}");
        sb.AppendLine($"DataDirectory {stateDir}");
        sb.AppendLine("Log notice stdout");

        var geoip = FindGeoIpFile(torExe, "geoip");
        var geoip6 = FindGeoIpFile(torExe, "geoip6");
        if (!string.IsNullOrEmpty(geoip)) sb.AppendLine($"GeoIPFile {geoip}");
        if (!string.IsNullOrEmpty(geoip6)) sb.AppendLine($"GeoIPv6File {geoip6}");

        var mode = transportMode.ToLowerInvariant();
        if (mode != "direct")
        {
            var lyrebird = Path.Combine(ptDir, "lyrebird.exe");
            var conjure = Path.Combine(ptDir, "conjure-client.exe");

            if (File.Exists(lyrebird))
                sb.AppendLine($"ClientTransportPlugin meek_lite,obfs2,obfs3,obfs4,scramblesuit,webtunnel,snowflake exec {lyrebird}");
            if (File.Exists(conjure))
                sb.AppendLine($"ClientTransportPlugin conjure exec {conjure} -registerURL https://registration.refraction.network/api");

            var bridges = mode == "custom"
                ? customBridges.Select(b => b.Trim()).Where(b => !string.IsNullOrEmpty(b) && !b.StartsWith('#')).ToList()
                : LoadBuiltInBridges(mode);

            if (bridges.Count == 0 && mode == "custom")
                throw new InvalidOperationException("Для режима custom добавьте хотя бы одну строку моста (obfs4 / webtunnel / snowflake).");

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

    public string Start(
        string transportMode,
        int socksPort,
        int httpTunnelPort,
        string customBridgesText,
        bool setSystemHttpProxy)
    {
        Stop(setSystemHttpProxy);

        var torExe = FindTorExe();
        if (string.IsNullOrEmpty(torExe))
            throw new FileNotFoundException("tor.exe не найден. Положите официальный Tor Expert Bundle в папку tor\\ рядом с ZapretHub.exe.");

        var bridges = customBridgesText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        var torrcContent = BuildTorrc(torExe, transportMode, socksPort, httpTunnelPort, bridges);
        var torrcPath = Path.Combine(ConfigService.AppDataDir, "tor-state", "torrc");
        File.WriteAllText(torrcPath, torrcContent, Utf8NoBom);

        BootstrapPercent = 0;
        LastStatus = $"Запуск Tor ({transportMode})...";
        BootstrapChanged?.Invoke(0, LastStatus);

        var psi = new ProcessStartInfo(torExe, $"-f \"{torrcPath}\"")
        {
            WorkingDirectory = Path.GetDirectoryName(torExe)!,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        _torProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _torProcess.OutputDataReceived += (_, e) => HandleOutputLine(e.Data);
        _torProcess.ErrorDataReceived += (_, e) => HandleOutputLine(e.Data);
        _torProcess.Exited += (_, _) =>
        {
            LastStatus = "Остановлен";
            BootstrapChanged?.Invoke(BootstrapPercent, LastStatus);
        };

        if (!_torProcess.Start())
            throw new InvalidOperationException("Не удалось запустить tor.exe.");

        _torProcess.BeginOutputReadLine();
        _torProcess.BeginErrorReadLine();

        if (setSystemHttpProxy && httpTunnelPort > 0)
            VpnHybridService.SetWindowsSystemProxy(true, $"127.0.0.1:{httpTunnelPort}");

        return $"Tor запущен ({transportMode}): SOCKS5 127.0.0.1:{socksPort}" + (httpTunnelPort > 0 ? $", HTTP 127.0.0.1:{httpTunnelPort}" : "");
    }

    private void HandleOutputLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        LogReceived?.Invoke(line);
        var m = BootstrapRegex().Match(line);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var pct))
        {
            BootstrapPercent = pct;
            LastStatus = pct >= 100 ? "Готов (100%)" : $"Подключение {pct}%: {m.Groups[3].Value.Trim()}";
            BootstrapChanged?.Invoke(pct, LastStatus);
        }
    }

    public void Stop(bool clearSystemProxy)
    {
        try
        {
            if (_torProcess is { HasExited: false })
            {
                _torProcess.Kill(true);
                _torProcess.WaitForExit(2000);
            }
        }
        catch { }
        finally
        {
            _torProcess?.Dispose();
            _torProcess = null;
        }
        LastStatus = "Остановлен";
        BootstrapPercent = 0;
        BootstrapChanged?.Invoke(0, LastStatus);
        if (clearSystemProxy)
            VpnHybridService.SetWindowsSystemProxy(false, "");
    }
}
