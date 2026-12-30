using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.Win32;
using ZapretHub.Models;

namespace ZapretHub.Services;

public static class VpnHybridService
{
    private const string WarpCliPath = @"C:\Program Files\Cloudflare\Cloudflare WARP\warp-cli.exe";
    private const string AmneziaPath = @"C:\Program Files\AmneziaVPN\AmneziaVPN.exe";
    private const string OpenVpnPath = @"C:\Program Files\OpenVPN Connect\OpenVPNConnect.exe";

    private static Process? _proxyProcess;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static bool IsProxyCoreRunning => _proxyProcess is { HasExited: false };

    public static string SplitConfigPath => Path.Combine(ConfigService.AppDataDir, "sing-box-split.json");

    public static async Task<List<VpnClientStatus>> DetectVpnClientsAsync(string customVpnPath)
    {
        var list = new List<VpnClientStatus>();

        var warp = new VpnClientStatus
        {
            Id = "warp",
            DisplayName = "Cloudflare WARP",
            Installed = File.Exists(WarpCliPath),
            ExePath = WarpCliPath,
            ServiceRunning = IsServiceRunning("CloudflareWARP")
        };
        warp.Status = warp.Installed ? await GetWarpStatusAsync() : "Не установлен";
        list.Add(warp);

        var amn = new VpnClientStatus
        {
            Id = "amnezia",
            DisplayName = "AmneziaVPN",
            Installed = File.Exists(AmneziaPath),
            ExePath = AmneziaPath,
            ServiceRunning = IsServiceRunning("AmneziaVPN-service")
        };
        amn.Status = amn.Installed
            ? (IsProcessRunning("AmneziaVPN") ? "Клиент запущен" : (amn.ServiceRunning ? "Служба активна" : "Установлен"))
            : "Не установлен";
        list.Add(amn);

        var ovpn = new VpnClientStatus
        {
            Id = "openvpn",
            DisplayName = "OpenVPN Connect",
            Installed = File.Exists(OpenVpnPath),
            ExePath = OpenVpnPath,
            ServiceRunning = IsServiceRunning("agent_ovpnconnect")
        };
        ovpn.Status = ovpn.Installed
            ? (IsProcessRunning("OpenVPNConnect") ? "Клиент запущен" : (ovpn.ServiceRunning ? "Служба активна" : "Установлен"))
            : "Не установлен";
        list.Add(ovpn);

        if (!string.IsNullOrWhiteSpace(customVpnPath))
        {
            list.Add(new VpnClientStatus
            {
                Id = "custom",
                DisplayName = "Свой VPN-клиент",
                Installed = File.Exists(customVpnPath),
                ExePath = customVpnPath,
                Status = File.Exists(customVpnPath) ? "Найден" : "Файл не найден"
            });
        }

        return list;
    }

    public static async Task<string> GetWarpStatusAsync()
    {
        if (!File.Exists(WarpCliPath)) return "Не установлен";
        try
        {
            var psi = new ProcessStartInfo(WarpCliPath, "status")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "Ошибка запуска";
            var text = (await p.StandardOutput.ReadToEndAsync()).Trim();
            await p.WaitForExitAsync();
            if (text.Contains("Connected", StringComparison.OrdinalIgnoreCase) && !text.Contains("Disconnected", StringComparison.OrdinalIgnoreCase))
                return "Connected";
            if (text.Contains("Disconnected", StringComparison.OrdinalIgnoreCase))
                return "Disconnected";
            if (text.Contains("Connecting", StringComparison.OrdinalIgnoreCase))
                return "Connecting";
            return text.Split('\n').FirstOrDefault()?.Trim() ?? "Неизвестно";
        }
        catch (Exception ex) { return $"Ошибка: {ex.Message}"; }
    }

    public static async Task<string> WarpConnectAsync()
        => File.Exists(WarpCliPath) ? await ZapretServiceManager.RunCommandAsync(WarpCliPath, "connect") : "warp-cli.exe не найден.";

    public static async Task<string> WarpDisconnectAsync()
        => File.Exists(WarpCliPath) ? await ZapretServiceManager.RunCommandAsync(WarpCliPath, "disconnect") : "warp-cli.exe не найден.";

    public static async Task<(string Mode, string Protocol, string MasqueOpt)> GetWarpSettingsSummaryAsync()
    {
        if (!File.Exists(WarpCliPath)) return ("—", "—", "—");
        try
        {
            var psi = new ProcessStartInfo(WarpCliPath, "settings")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return ("—", "—", "—");
            var text = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();

            var mode = "—";
            var proto = "—";
            var masque = "—";
            foreach (var raw in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var l = raw.Trim();
                if (l.Contains("Mode:", StringComparison.OrdinalIgnoreCase) && !l.Contains("Exclude mode", StringComparison.OrdinalIgnoreCase))
                    mode = l[(l.IndexOf("Mode:", StringComparison.OrdinalIgnoreCase) + 5)..].Trim();
                else if (l.Contains("WARP tunnel protocol:", StringComparison.OrdinalIgnoreCase))
                    proto = l[(l.IndexOf("WARP tunnel protocol:", StringComparison.OrdinalIgnoreCase) + 21)..].Trim();
                else if (l.Contains("HTTP Version:", StringComparison.OrdinalIgnoreCase))
                    masque = l[(l.IndexOf("HTTP Version:", StringComparison.OrdinalIgnoreCase) + 13)..].Trim();
            }
            return (mode, proto, masque);
        }
        catch { return ("—", "—", "—"); }
    }

    public static async Task<string> SetWarpModeAsync(string mode)
    {
        if (mode is not ("warp" or "warp+doh" or "proxy" or "doh" or "dot" or "tunnel_only"))
            throw new ArgumentException($"Неизвестный режим WARP: {mode}");
        return File.Exists(WarpCliPath)
            ? await ZapretServiceManager.RunCommandAsync(WarpCliPath, $"mode {mode}")
            : "warp-cli.exe не найден.";
    }

    public static async Task<string> SetWarpProxyPortAsync(int port)
    {
        if (port is < 1024 or > 65535) throw new ArgumentException("Порт WARP Proxy должен быть 1024–65535.");
        return File.Exists(WarpCliPath)
            ? await ZapretServiceManager.RunCommandAsync(WarpCliPath, $"proxy port {port}")
            : "warp-cli.exe не найден.";
    }

    public static async Task<string> SetWarpProtocolAsync(string protocol)
    {
        if (protocol is not ("MASQUE" or "WireGuard"))
            throw new ArgumentException($"Неизвестный протокол WARP: {protocol}");
        return File.Exists(WarpCliPath)
            ? await ZapretServiceManager.RunCommandAsync(WarpCliPath, $"tunnel protocol set {protocol}")
            : "warp-cli.exe не найден.";
    }

    public static async Task<string> SetWarpMasqueOptionAsync(string option)
    {
        if (option is not ("h3-with-h2-fallback" or "h2-only" or "h3-only"))
            throw new ArgumentException($"Неизвестная опция MASQUE: {option}");
        return File.Exists(WarpCliPath)
            ? await ZapretServiceManager.RunCommandAsync(WarpCliPath, $"tunnel masque-options set {option}")
            : "warp-cli.exe не найден.";
    }

    public static async Task<string> StartWarpProxyCoexistAsync(int port, string protocol, string masqueOption)
    {
        if (!File.Exists(WarpCliPath)) return "warp-cli.exe не найден.";
        var sb = new StringBuilder();
        sb.AppendLine(await SetWarpModeAsync("proxy"));
        sb.AppendLine(await SetWarpProxyPortAsync(port));
        sb.AppendLine(await SetWarpProtocolAsync(protocol));
        if (protocol == "MASQUE")
            sb.AppendLine(await SetWarpMasqueOptionAsync(masqueOption));
        sb.AppendLine(await WarpConnectAsync());
        return sb.ToString().Trim();
    }

    public static async Task<string> EnableWarpDohCoexistAsync()
    {
        if (!File.Exists(WarpCliPath)) return "warp-cli.exe не найден.";
        var m = await SetWarpModeAsync("doh");
        var c = await WarpConnectAsync();
        return $"{m}\n{c}";
    }

    public static void LaunchVpnClient(string vpnId, string customPath)
    {
        var path = vpnId switch
        {
            "amnezia" => AmneziaPath,
            "openvpn" => OpenVpnPath,
            "custom" => customPath,
            _ => ""
        };
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"Исполняемый файл VPN не найден: {path}");
        using var p = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    public static ParsedProxyProfile ParseProxyUri(string rawUri)
    {
        rawUri = rawUri.Trim();
        if (string.IsNullOrEmpty(rawUri))
            throw new ArgumentException("URI прокси пуст.");

        if (rawUri.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
        {
            var u = new Uri(rawUri);
            var q = HttpUtility.ParseQueryString(u.Query);
            return new ParsedProxyProfile
            {
                Protocol = "vless",
                UsernameOrUuid = Uri.UnescapeDataString(u.UserInfo),
                Host = u.Host,
                Port = u.Port > 0 ? u.Port : 443,
                Tag = string.IsNullOrEmpty(u.Fragment) ? "vless-out" : Uri.UnescapeDataString(u.Fragment.TrimStart('#')),
                Network = q["type"] ?? "tcp",
                Security = q["security"] ?? "none",
                Sni = q["sni"] ?? "",
                Fingerprint = q["fp"] ?? "chrome",
                PublicKey = q["pbk"] ?? "",
                ShortId = q["sid"] ?? "",
                Flow = q["flow"] ?? "",
                Path = q["path"] ?? "",
                HostHeader = q["host"] ?? "",
                ServiceName = q["serviceName"] ?? ""
            };
        }

        if (rawUri.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase) ||
            rawUri.StartsWith("socks://", StringComparison.OrdinalIgnoreCase) ||
            rawUri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            var normalized = rawUri.StartsWith("socks://", StringComparison.OrdinalIgnoreCase)
                ? "socks5://" + rawUri["socks://".Length..]
                : rawUri;
            var u = new Uri(normalized);
            var userInfo = u.UserInfo.Split(':', 2);
            return new ParsedProxyProfile
            {
                Protocol = u.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ? "http" : "socks",
                Host = u.Host,
                Port = u.Port > 0 ? u.Port : (u.Scheme == "http" ? 8080 : 1080),
                UsernameOrUuid = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : "",
                Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "",
                Tag = string.IsNullOrEmpty(u.Fragment) ? "upstream" : Uri.UnescapeDataString(u.Fragment.TrimStart('#')),
                Network = "tcp",
                Security = "none"
            };
        }

        throw new ArgumentException("Поддерживаются форматы vless://, socks5:// и http://");
    }

    public static string GenerateSingBoxSplitConfig(ParsedProxyProfile profile, IEnumerable<string> proxyDomains, int localPort)
    {
        var outbound = new Dictionary<string, object>
        {
            ["type"] = profile.Protocol,
            ["tag"] = "proxy",
            ["server"] = profile.Host,
            ["server_port"] = profile.Port
        };

        if (profile.Protocol == "vless")
        {
            outbound["uuid"] = profile.UsernameOrUuid;
            if (!string.IsNullOrEmpty(profile.Flow)) outbound["flow"] = profile.Flow;

            if (profile.Security is "tls" or "reality")
            {
                var tls = new Dictionary<string, object>
                {
                    ["enabled"] = true,
                    ["server_name"] = string.IsNullOrEmpty(profile.Sni) ? profile.Host : profile.Sni,
                    ["utls"] = new Dictionary<string, object>
                    {
                        ["enabled"] = true,
                        ["fingerprint"] = string.IsNullOrEmpty(profile.Fingerprint) ? "chrome" : profile.Fingerprint
                    }
                };
                if (profile.Security == "reality")
                {
                    tls["reality"] = new Dictionary<string, object>
                    {
                        ["enabled"] = true,
                        ["public_key"] = profile.PublicKey,
                        ["short_id"] = profile.ShortId
                    };
                }
                outbound["tls"] = tls;
            }

            if (profile.Network == "ws")
            {
                var transport = new Dictionary<string, object> { ["type"] = "ws" };
                if (!string.IsNullOrEmpty(profile.Path)) transport["path"] = profile.Path;
                if (!string.IsNullOrEmpty(profile.HostHeader))
                    transport["headers"] = new Dictionary<string, string> { ["Host"] = profile.HostHeader };
                outbound["transport"] = transport;
            }
            else if (profile.Network == "grpc")
            {
                outbound["transport"] = new Dictionary<string, object>
                {
                    ["type"] = "grpc",
                    ["service_name"] = profile.ServiceName
                };
            }
        }
        else
        {
            if (!string.IsNullOrEmpty(profile.UsernameOrUuid)) outbound["username"] = profile.UsernameOrUuid;
            if (!string.IsNullOrEmpty(profile.Password)) outbound["password"] = profile.Password;
        }

        var cleanDomains = proxyDomains
            .Select(d => d.Trim().ToLowerInvariant())
            .Where(d => !string.IsNullOrEmpty(d) && d.Contains('.'))
            .Distinct()
            .ToArray();

        var config = new Dictionary<string, object>
        {
            ["log"] = new Dictionary<string, object> { ["level"] = "warn" },
            ["inbounds"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["type"] = "mixed",
                    ["tag"] = "mixed-in",
                    ["listen"] = "127.0.0.1",
                    ["listen_port"] = localPort
                }
            },
            ["outbounds"] = new object[]
            {
                outbound,
                new Dictionary<string, object> { ["type"] = "direct", ["tag"] = "direct" }
            },
            ["route"] = new Dictionary<string, object>
            {
                ["final"] = "direct",
                ["rules"] = new object[]
                {
                    new Dictionary<string, object> { ["ip_is_private"] = true, ["outbound"] = "direct" },
                    new Dictionary<string, object> { ["domain_suffix"] = new[] { ".ru", ".рф", ".su" }, ["outbound"] = "direct" },
                    new Dictionary<string, object> { ["domain_suffix"] = cleanDomains, ["outbound"] = "proxy" }
                }
            }
        };

        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }

    public static string StartHybridProxy(HubSettings settings, string rawUri)
    {
        StopHybridProxy(settings.EnableSystemProxyInHybrid);

        if (string.IsNullOrWhiteSpace(settings.ProxyCorePath) || !File.Exists(settings.ProxyCorePath))
            throw new FileNotFoundException("Укажите путь к sing-box.exe (своё ядро прокси).");

        var profile = ParseProxyUri(rawUri);
        var json = GenerateSingBoxSplitConfig(profile, settings.ProxyDomains, settings.LocalProxyPort);
        Directory.CreateDirectory(ConfigService.AppDataDir);
        File.WriteAllText(SplitConfigPath, json, Utf8NoBom);

        var psi = new ProcessStartInfo(settings.ProxyCorePath, $"run -c \"{SplitConfigPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        };
        _proxyProcess = Process.Start(psi);
        if (_proxyProcess == null) throw new InvalidOperationException("Не удалось запустить ядро прокси.");

        if (settings.EnableSystemProxyInHybrid)
            SetWindowsSystemProxy(true, $"127.0.0.1:{settings.LocalProxyPort}");

        return $"Локальный split-прокси запущен на 127.0.0.1:{settings.LocalProxyPort} ({profile.RawSummary})";
    }

    public static void StopHybridProxy(bool restoreSystemProxy)
    {
        try
        {
            if (_proxyProcess is { HasExited: false })
            {
                _proxyProcess.Kill(true);
                _proxyProcess.WaitForExit(1500);
            }
        }
        catch { }
        finally
        {
            _proxyProcess?.Dispose();
            _proxyProcess = null;
        }

        if (restoreSystemProxy)
            SetWindowsSystemProxy(false, "");
    }

    public static void SetWindowsSystemProxy(bool enabled, string server)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", true);
            if (key == null) return;
            key.SetValue("ProxyEnable", enabled ? 1 : 0, RegistryValueKind.DWord);
            if (enabled && !string.IsNullOrEmpty(server))
                key.SetValue("ProxyServer", server, RegistryValueKind.String);
        }
        catch { }
    }

    private static bool IsServiceRunning(string serviceName)
        => WinServiceHelper.IsRunning(serviceName);

    private static bool IsProcessRunning(string name)
    {
        try
        {
            var p = Process.GetProcessesByName(name);
            var running = p.Length > 0;
            foreach (var x in p) x.Dispose();
            return running;
        }
        catch { return false; }
    }
}
