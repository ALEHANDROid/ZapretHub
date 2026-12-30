using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using ZapretHub.Models;

namespace ZapretHub.Services;

public static class VpnHybridService
{
    private const string InternetSettingsRegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private static readonly string ProgramFilesDir = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static string WarpCliPath => Path.Combine(ProgramFilesDir, "Cloudflare", "Cloudflare WARP", "warp-cli.exe");
    private static string AmneziaPath => Path.Combine(ProgramFilesDir, "AmneziaVPN", "AmneziaVPN.exe");
    private static string OpenVpnPath => Path.Combine(ProgramFilesDir, "OpenVPN Connect", "OpenVPNConnect.exe");

    private static readonly object Sync = new();
    private static Process? _proxyProcess;
    private static bool _ownsSysProxy;
    private static string _sysProxyOwner = "";
    private static bool _hasSysProxyBackup;
    private static object? _origProxyEnable;
    private static object? _origProxyServer;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static bool IsProxyCoreRunning
    {
        get
        {
            lock (Sync)
            {
                try { return _proxyProcess is { HasExited: false }; }
                catch { return false; }
            }
        }
    }

    public static string SplitConfigPath => Path.Combine(ConfigService.AppDataDir, "sing-box-split.json");

    public static async Task<List<VpnClientStatus>> DetectVpnClientsAsync(string customVpnPath, CancellationToken ct = default)
    {
        var list = new List<VpnClientStatus>();

        var warp = new VpnClientStatus
        {
            Id = "warp",
            DisplayName = "Cloudflare WARP",
            Installed = File.Exists(WarpCliPath),
            ExePath = WarpCliPath,
            ServiceRunning = WinServiceHelper.IsRunning("CloudflareWARP")
        };
        warp.Status = warp.Installed ? await GetWarpStatusAsync(ct) : "Не установлен";
        list.Add(warp);

        var amn = new VpnClientStatus
        {
            Id = "amnezia",
            DisplayName = "AmneziaVPN",
            Installed = File.Exists(AmneziaPath),
            ExePath = AmneziaPath,
            ServiceRunning = WinServiceHelper.IsRunning("AmneziaVPN-service")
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
            ServiceRunning = WinServiceHelper.IsRunning("agent_ovpnconnect")
        };
        ovpn.Status = ovpn.Installed
            ? (IsProcessRunning("OpenVPNConnect") ? "Клиент запущен" : (ovpn.ServiceRunning ? "Служба активна" : "Установлен"))
            : "Не установлен";
        list.Add(ovpn);

        if (!string.IsNullOrWhiteSpace(customVpnPath))
        {
            var exists = File.Exists(customVpnPath);
            list.Add(new VpnClientStatus
            {
                Id = "custom",
                DisplayName = "Свой VPN-клиент",
                Installed = exists,
                ExePath = customVpnPath,
                Status = exists ? "Найден" : "Файл не найден"
            });
        }

        return list;
    }

    public static async Task<string> GetWarpStatusAsync(CancellationToken ct = default)
    {
        if (!File.Exists(WarpCliPath)) return "Не установлен";
        try
        {
            var res = await ProcessRunner.RunAsync(WarpCliPath, new[] { "status" }, 6000, null, ct);
            var text = res.StdOut;
            if (text.Contains("Connected", StringComparison.OrdinalIgnoreCase) && !text.Contains("Disconnected", StringComparison.OrdinalIgnoreCase))
                return "Connected";
            if (text.Contains("Disconnected", StringComparison.OrdinalIgnoreCase))
                return "Disconnected";
            if (text.Contains("Connecting", StringComparison.OrdinalIgnoreCase))
                return "Connecting";
            if (res.TimedOut) return "Таймаут";
            return text.Split('\n').FirstOrDefault()?.Trim() ?? "Неизвестно";
        }
        catch (Exception ex) { return $"Ошибка: {ex.Message}"; }
    }

    public static async Task<string> WarpConnectAsync(CancellationToken ct = default)
        => File.Exists(WarpCliPath) ? FormatWarpResult(await ProcessRunner.RunAsync(WarpCliPath, new[] { "connect" }, 10000, null, ct)) : "warp-cli.exe не найден.";

    public static async Task<string> WarpDisconnectAsync(CancellationToken ct = default)
        => File.Exists(WarpCliPath) ? FormatWarpResult(await ProcessRunner.RunAsync(WarpCliPath, new[] { "disconnect" }, 10000, null, ct)) : "warp-cli.exe не найден.";

    private static string FormatWarpResult(ProcessRunner.Result r)
    {
        var txt = string.IsNullOrEmpty(r.StdOut) ? r.StdErr : r.StdOut;
        return r.ExitCode == 0 ? (string.IsNullOrEmpty(txt) ? "OK" : txt) : $"exit {r.ExitCode}: {txt}";
    }

    public static async Task<(string Mode, string Protocol, string MasqueOpt)> GetWarpSettingsSummaryAsync(CancellationToken ct = default)
    {
        if (!File.Exists(WarpCliPath)) return ("—", "—", "—");
        try
        {
            var res = await ProcessRunner.RunAsync(WarpCliPath, new[] { "settings" }, 6000, null, ct);
            var mode = "—";
            var proto = "—";
            var masque = "—";
            foreach (var raw in res.StdOut.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var l = raw.Trim();
                if ((l.StartsWith("Mode:", StringComparison.OrdinalIgnoreCase) || l.Contains(") Mode:", StringComparison.OrdinalIgnoreCase) || l.Contains("\tMode:", StringComparison.OrdinalIgnoreCase)) &&
                    !l.Contains("Exclude mode", StringComparison.OrdinalIgnoreCase))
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

    public static async Task<string> SetWarpModeAsync(string mode, CancellationToken ct = default)
    {
        if (mode is not ("warp" or "warp+doh" or "proxy" or "doh" or "dot" or "tunnel_only"))
            throw new ArgumentException($"Неизвестный режим WARP: {mode}");
        return File.Exists(WarpCliPath)
            ? FormatWarpResult(await ProcessRunner.RunAsync(WarpCliPath, new[] { "mode", mode }, 8000, null, ct))
            : "warp-cli.exe не найден.";
    }

    public static async Task<string> SetWarpProxyPortAsync(int port, CancellationToken ct = default)
    {
        if (port is < 1024 or > 65535) throw new ArgumentException("Порт WARP Proxy должен быть 1024–65535.");
        return File.Exists(WarpCliPath)
            ? FormatWarpResult(await ProcessRunner.RunAsync(WarpCliPath, new[] { "proxy", "port", port.ToString() }, 8000, null, ct))
            : "warp-cli.exe не найден.";
    }

    public static async Task<string> SetWarpProtocolAsync(string protocol, CancellationToken ct = default)
    {
        if (protocol is not ("MASQUE" or "WireGuard"))
            throw new ArgumentException($"Неизвестный протокол WARP: {protocol}");
        return File.Exists(WarpCliPath)
            ? FormatWarpResult(await ProcessRunner.RunAsync(WarpCliPath, new[] { "tunnel", "protocol", "set", protocol }, 8000, null, ct))
            : "warp-cli.exe не найден.";
    }

    public static async Task<string> SetWarpMasqueOptionAsync(string option, CancellationToken ct = default)
    {
        if (option is not ("h3-with-h2-fallback" or "h2-only" or "h3-only"))
            throw new ArgumentException($"Неизвестная опция MASQUE: {option}");
        return File.Exists(WarpCliPath)
            ? FormatWarpResult(await ProcessRunner.RunAsync(WarpCliPath, new[] { "tunnel", "masque-options", "set", option }, 8000, null, ct))
            : "warp-cli.exe не найден.";
    }

    public static async Task<string> StartWarpProxyCoexistAsync(int port, string protocol, string masqueOption, CancellationToken ct = default)
    {
        if (!File.Exists(WarpCliPath)) return "warp-cli.exe не найден.";
        var sb = new StringBuilder();
        sb.AppendLine(await SetWarpModeAsync("proxy", ct));
        sb.AppendLine(await SetWarpProxyPortAsync(port, ct));
        sb.AppendLine(await SetWarpProtocolAsync(protocol, ct));
        if (protocol.Equals("MASQUE", StringComparison.OrdinalIgnoreCase))
            sb.AppendLine(await SetWarpMasqueOptionAsync(masqueOption, ct));
        sb.AppendLine(await WarpConnectAsync(ct));
        return sb.ToString().Trim();
    }

    public static async Task<string> EnableWarpDohCoexistAsync(CancellationToken ct = default)
    {
        if (!File.Exists(WarpCliPath)) return "warp-cli.exe не найден.";
        var m = await SetWarpModeAsync("doh", ct);
        var c = await WarpConnectAsync(ct);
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
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new FileNotFoundException($"Исполняемый файл VPN (.exe) не найден: {path}");
        using var p = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private static Dictionary<string, string> ParseQueryPreservePlus(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var q = query.TrimStart('?');
        if (string.IsNullOrEmpty(q)) return dict;
        foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq < 0) dict[Uri.UnescapeDataString(part)] = "";
            else dict[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return dict;
    }

    private static string GetNonEmpty(Dictionary<string, string> q, string key, string fallback)
        => q.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;

    public static ParsedProxyProfile ParseProxyUri(string rawUri)
    {
        rawUri = (rawUri ?? "").Trim();
        if (string.IsNullOrEmpty(rawUri))
            throw new ArgumentException("URI прокси пуст.");

        if (rawUri.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
        {
            var u = new Uri(rawUri);
            var q = ParseQueryPreservePlus(u.Query);
            var security = GetNonEmpty(q, "security", "none").ToLowerInvariant();
            var pbk = GetNonEmpty(q, "pbk", "");
            if (security == "reality" && string.IsNullOrEmpty(pbk))
                throw new ArgumentException("В VLESS Reality отсутствует обязательный параметр pbk (public_key).");

            return new ParsedProxyProfile
            {
                Protocol = "vless",
                UsernameOrUuid = Uri.UnescapeDataString(u.UserInfo),
                Host = u.DnsSafeHost,
                Port = u.Port > 0 ? u.Port : 443,
                Tag = string.IsNullOrEmpty(u.Fragment) ? "vless-out" : Uri.UnescapeDataString(u.Fragment.TrimStart('#')),
                Network = GetNonEmpty(q, "type", "tcp").ToLowerInvariant(),
                Security = security,
                Sni = GetNonEmpty(q, "sni", ""),
                Fingerprint = GetNonEmpty(q, "fp", "chrome"),
                PublicKey = pbk,
                ShortId = GetNonEmpty(q, "sid", ""),
                Flow = GetNonEmpty(q, "flow", ""),
                Path = GetNonEmpty(q, "path", ""),
                HostHeader = GetNonEmpty(q, "host", ""),
                ServiceName = GetNonEmpty(q, "serviceName", "")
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
            var isHttp = u.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase);
            return new ParsedProxyProfile
            {
                Protocol = isHttp ? "http" : "socks",
                Host = u.DnsSafeHost,
                Port = u.Port > 0 ? u.Port : (isHttp ? 8080 : 1080),
                UsernameOrUuid = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : "",
                Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "",
                Tag = string.IsNullOrEmpty(u.Fragment) ? "upstream" : Uri.UnescapeDataString(u.Fragment.TrimStart('#')),
                Network = "tcp",
                Security = "none"
            };
        }

        throw new ArgumentException("Поддерживаются форматы vless://, socks5:// и http://");
    }

    public static string GenerateSingBoxSplitConfig(ParsedProxyProfile profile, IEnumerable<string>? proxyDomains, int localPort)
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

            var sec = (profile.Security ?? "none").ToLowerInvariant();
            if (sec is "tls" or "reality")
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
                if (sec == "reality")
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

            var net = (profile.Network ?? "tcp").ToLowerInvariant();
            if (net == "ws")
            {
                var transport = new Dictionary<string, object> { ["type"] = "ws" };
                if (!string.IsNullOrEmpty(profile.Path)) transport["path"] = profile.Path;
                if (!string.IsNullOrEmpty(profile.HostHeader))
                    transport["headers"] = new Dictionary<string, string> { ["Host"] = profile.HostHeader };
                outbound["transport"] = transport;
            }
            else if (net == "grpc")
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

        var cleanDomains = NetworkHelpers.NormalizeDomains(proxyDomains, excludeRussian: true);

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
                    new Dictionary<string, object> { ["domain_suffix"] = new[] { ".ru", ".рф", ".xn--p1ai", ".su" }, ["outbound"] = "direct" },
                    new Dictionary<string, object> { ["domain_suffix"] = cleanDomains, ["outbound"] = "proxy" }
                }
            }
        };

        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }

    public static string StartHybridProxy(HubSettings settings, string rawUri)
    {
        if (settings.LocalProxyPort is < 1024 or > 65535)
            throw new ArgumentException("Локальный порт должен быть 1024–65535.");
        if (string.IsNullOrWhiteSpace(settings.ProxyCorePath) || !settings.ProxyCorePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(settings.ProxyCorePath))
            throw new FileNotFoundException("Укажите путь к sing-box.exe (своё ядро прокси).");

        var profile = ParseProxyUri(rawUri);
        var json = GenerateSingBoxSplitConfig(profile, settings.ProxyDomains, settings.LocalProxyPort);

        StopHybridProxy();
        FileIo.WriteAllTextAtomic(SplitConfigPath, json, Utf8NoBom);

        var psi = new ProcessStartInfo(settings.ProxyCorePath)
        {
            CreateNoWindow = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(SplitConfigPath);

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить ядро прокси.");
        proc.Exited += (_, _) =>
        {
            bool owned;
            bool clearProxy;
            lock (Sync)
            {
                owned = ReferenceEquals(_proxyProcess, proc);
                if (owned)
                {
                    _proxyProcess = null;
                    clearProxy = _ownsSysProxy;
                    _ownsSysProxy = false;
                }
                else clearProxy = false;
            }
            try { proc.Dispose(); } catch { }
            if (owned && clearProxy) ClearOwnedSystemProxy("hybrid");
        };
        proc.EnableRaisingEvents = true;

        if (proc.WaitForExit(350))
        {
            try { proc.Dispose(); } catch { }
            throw new InvalidOperationException("Ядро прокси завершилось сразу после запуска (проверьте URI/конфиг).");
        }

        lock (Sync) _proxyProcess = proc;

        if (settings.EnableSystemProxyInHybrid)
        {
            SetOwnedSystemProxy("hybrid", $"127.0.0.1:{settings.LocalProxyPort}");
            lock (Sync) _ownsSysProxy = true;
        }

        return $"Локальный split-прокси запущен на 127.0.0.1:{settings.LocalProxyPort} ({profile.RawSummary})";
    }

    public static void StopHybridProxy(bool? restoreSystemProxyOverride = null)
    {
        Process? procToKill;
        bool clearProxy;
        lock (Sync)
        {
            procToKill = _proxyProcess;
            _proxyProcess = null;
            clearProxy = _ownsSysProxy || restoreSystemProxyOverride == true;
            _ownsSysProxy = false;
        }
        FileIo.KillAndDispose(ref procToKill, 1500);
        try { if (File.Exists(SplitConfigPath)) File.Delete(SplitConfigPath); } catch { }
        if (clearProxy) ClearOwnedSystemProxy("hybrid");
    }

    public static void SetOwnedSystemProxy(string owner, string server)
    {
        lock (Sync)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, true);
                if (key == null) return;
                if (!_hasSysProxyBackup)
                {
                    _origProxyEnable = key.GetValue("ProxyEnable");
                    _origProxyServer = key.GetValue("ProxyServer");
                    _hasSysProxyBackup = true;
                }
                key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                if (!string.IsNullOrEmpty(server))
                    key.SetValue("ProxyServer", server, RegistryValueKind.String);
                _sysProxyOwner = owner;
                WinInetHelper.NotifySettingsChanged();
            }
            catch { }
        }
    }

    public static void ClearOwnedSystemProxy(string owner)
    {
        lock (Sync)
        {
            if (!_hasSysProxyBackup) return;
            if (!string.IsNullOrEmpty(_sysProxyOwner) && !_sysProxyOwner.Equals(owner, StringComparison.OrdinalIgnoreCase))
                return;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, true);
                if (key != null)
                {
                    if (_origProxyEnable == null) key.DeleteValue("ProxyEnable", false);
                    else key.SetValue("ProxyEnable", _origProxyEnable, RegistryValueKind.DWord);
                    if (_origProxyServer == null) key.DeleteValue("ProxyServer", false);
                    else key.SetValue("ProxyServer", _origProxyServer, RegistryValueKind.String);
                    WinInetHelper.NotifySettingsChanged();
                }
            }
            catch { }
            finally
            {
                _hasSysProxyBackup = false;
                _sysProxyOwner = "";
                _origProxyEnable = null;
                _origProxyServer = null;
            }
        }
    }

    public static void SetWindowsSystemProxy(bool enabled, string server)
    {
        if (enabled) SetOwnedSystemProxy("manual", server);
        else ClearOwnedSystemProxy("manual");
    }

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
