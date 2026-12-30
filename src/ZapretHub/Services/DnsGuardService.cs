using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace ZapretHub.Services;

public sealed class DnsHealthReport
{
    public string ActiveAdapterName { get; set; } = "";
    public string ActiveAdapterGuid { get; set; } = "";
    public string[] CurrentAdapterDns { get; set; } = Array.Empty<string>();
    public bool PlainDnsHijacked { get; set; }
    public string HijackResolverIp { get; set; } = "";
    public bool IsXboxDohConfigured { get; set; }
    public string SystemSignonIp { get; set; } = "";
    public string XboxDohSignonIp { get; set; } = "";
    public string CloudflareDohSignonIp { get; set; } = "";
    public bool MarathonSignonViaSmartDns { get; set; }
    public bool NrptOverrideActive { get; set; }
    public string NrptOverrideDetail { get; set; } = "";
    public bool NeedsXboxDohFix { get; set; }
    public string Summary { get; set; } = "";
    public string Recommendation { get; set; } = "";
}

public sealed class DnsBackupState
{
    public string InterfaceAlias { get; set; } = "";
    public bool WasAutomatic { get; set; }
    public string[] PreviousServers { get; set; } = Array.Empty<string>();
    public string SavedAt { get; set; } = "";
}

public static class DnsGuardService
{
    public const string XboxDnsPrimary = "111.88.96.54";
    public const string XboxDnsSecondary = "111.88.96.55";
    public const string XboxDohTemplate = "https://xbox-dns.ru/dns-query";
    public const string CloudflareDohUrl = "https://1.1.1.1/dns-query";
    public const string MarathonSignonProbeHost = "www6.signon2.deadorbit.net";
    public const string MarathonSignonAltHost = "www6.signon2.gravityshavings.net";

    private static string BackupFilePath => Path.Combine(ConfigService.AppDataDir, "dns_backup.json");

    private static readonly HttpClient DohClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    { Timeout = TimeSpan.FromSeconds(5) };

    public static (string Name, string Guid, string[] DnsServers) GetActivePhysicalAdapter()
    {
        try
        {
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni =>
                    ni.OperationalStatus == OperationalStatus.Up &&
                    (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                     ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                     ni.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet) &&
                    !IsVirtualAdapter(ni))
                .Select(ni =>
                {
                    var props = ni.GetIPProperties();
                    var hasGw = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.Any.Equals(g.Address));
                    var dns = props.DnsAddresses
                        .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => a.ToString())
                        .Distinct()
                        .ToArray();
                    return (Ni: ni, HasGw: hasGw, Dns: dns);
                })
                .OrderByDescending(x => x.HasGw)
                .ThenByDescending(x => x.Ni.Speed)
                .ToList();

            var best = candidates.FirstOrDefault();
            if (best.Ni != null)
                return (best.Ni.Name, best.Ni.Id, best.Dns);
        }
        catch { }

        return ("", "", Array.Empty<string>());
    }

    private static bool IsVirtualAdapter(NetworkInterface ni)
    {
        var text = (ni.Name + " " + ni.Description).ToLowerInvariant();
        string[] skip =
        {
            "loopback", "openvpn", "amnezia", "wireguard", "wintun", "tap-", "tun",
            "virtual", "hyper-v", "vethernet", "vmware", "virtualbox", "teredo", "isatap",
            "npcap", "cloudflare warp", "tailscale", "zerotier", "radmin", "hamachi"
        };
        return skip.Any(s => text.Contains(s, StringComparison.Ordinal));
    }

    public static async Task<DnsHealthReport> CheckDnsHealthAsync(CancellationToken ct = default)
    {
        var (adapterName, adapterGuid, adapterDns) = GetActivePhysicalAdapter();
        var report = new DnsHealthReport
        {
            ActiveAdapterName = adapterName,
            ActiveAdapterGuid = adapterGuid,
            CurrentAdapterDns = adapterDns
        };

        var tUdpCf = QueryUdpDnsAsync("1.1.1.1", "o-o.myaddr.l.google.com", 16, 2000, ct);
        var tUdpXbox = QueryUdpDnsAsync(XboxDnsPrimary, "o-o.myaddr.l.google.com", 16, 2000, ct);
        var tUdpXboxSignon = QueryUdpDnsAsync(XboxDnsPrimary, MarathonSignonProbeHost, 1, 2000, ct);
        var tDohXbox = QueryDoHAsync(XboxDohTemplate, MarathonSignonProbeHost, 1, ct);
        var tDohCf = QueryDoHAsync(CloudflareDohUrl, MarathonSignonProbeHost, 1, ct);
        var tOsSignon = ResolveOsIpv4Async(MarathonSignonProbeHost, ct);

        await Task.WhenAll(tUdpCf, tUdpXbox, tUdpXboxSignon, tDohXbox, tDohCf, tOsSignon);

        var udpCfTxt = tUdpCf.Result.FirstOrDefault() ?? "";
        var udpXboxTxt = tUdpXbox.Result.FirstOrDefault() ?? "";
        var udpXboxSignon = tUdpXboxSignon.Result.FirstOrDefault() ?? "";
        report.XboxDohSignonIp = tDohXbox.Result.FirstOrDefault() ?? "";
        report.CloudflareDohSignonIp = tDohCf.Result.FirstOrDefault() ?? "";
        report.SystemSignonIp = tOsSignon.Result;

        if (!string.IsNullOrEmpty(udpCfTxt) && udpCfTxt.Equals(udpXboxTxt, StringComparison.OrdinalIgnoreCase))
        {
            report.PlainDnsHijacked = true;
            report.HijackResolverIp = udpCfTxt;
        }
        else if (!string.IsNullOrEmpty(udpXboxSignon) &&
                 !string.IsNullOrEmpty(report.CloudflareDohSignonIp) &&
                 !string.IsNullOrEmpty(report.XboxDohSignonIp) &&
                 udpXboxSignon == report.CloudflareDohSignonIp &&
                 report.XboxDohSignonIp != report.CloudflareDohSignonIp)
        {
            report.PlainDnsHijacked = true;
            report.HijackResolverIp = "прозрачный перехват UDP/53";
        }

        report.IsXboxDohConfigured = IsXboxDohRegistryEnabled(adapterGuid, adapterDns);
        var (nrptActive, nrptDetail) = DetectGlobalNrptOverride();
        report.NrptOverrideActive = nrptActive;
        report.NrptOverrideDetail = nrptDetail;

        var hasSmartDnsDiff =
            !string.IsNullOrEmpty(report.XboxDohSignonIp) &&
            !string.IsNullOrEmpty(report.CloudflareDohSignonIp) &&
            report.XboxDohSignonIp != report.CloudflareDohSignonIp;

        if (!string.IsNullOrEmpty(report.SystemSignonIp))
        {
            if (hasSmartDnsDiff)
            {
                report.MarathonSignonViaSmartDns =
                    report.SystemSignonIp.Equals(report.XboxDohSignonIp, StringComparison.OrdinalIgnoreCase);
            }
            else if (report.IsXboxDohConfigured && !report.NrptOverrideActive)
            {
                report.MarathonSignonViaSmartDns = true;
            }
        }

        report.NeedsXboxDohFix = !report.MarathonSignonViaSmartDns && (hasSmartDnsDiff || report.PlainDnsHijacked || report.NrptOverrideActive);

        if (report.MarathonSignonViaSmartDns)
        {
            report.Summary = $"Xbox-DNS активен: {MarathonSignonProbeHost} → {report.SystemSignonIp}";
            report.Recommendation = report.PlainDnsHijacked
                ? $"Перехват DNS провайдера ({report.HijackResolverIp}) успешно обойдён шифрованным DoH."
                : "SmartDNS работает штатно — вход в Marathon должен проходить без ошибки tapir.";
        }
        else if (report.NrptOverrideActive)
        {
            report.Summary = $"Правило NRPT ({report.NrptOverrideDetail}) перебивает Xbox-DNS DoH";
            report.Recommendation = "Активен VPN (например, OpenVPN Connect) с глобальным правилом DNS (NRPT). Отключите VPN с RU-выходом или переключите его на не-RU сервер, иначе игры с SmartDNS (Back 4 Blood, Marathon) получают HTTP 451 / ошибку tapir.";
        }
        else if (report.PlainDnsHijacked)
        {
            report.Summary = $"Провайдер перехватывает обычный DNS → {report.HijackResolverIp}";
            report.Recommendation = $"Включите шифрованный Xbox-DNS DoH ({XboxDohTemplate}): {MarathonSignonProbeHost} пойдёт через {report.XboxDohSignonIp} вместо {report.SystemSignonIp}.";
        }
        else if (hasSmartDnsDiff)
        {
            report.Summary = $"Marathon идёт напрямую ({report.SystemSignonIp}) вместо SmartDNS ({report.XboxDohSignonIp})";
            report.Recommendation = "Включите Xbox-DNS DoH, чтобы обойти геоблокировку Bungie (ошибка tapir).";
        }
        else
        {
            report.Summary = string.IsNullOrEmpty(report.SystemSignonIp)
                ? "Не удалось проверить DNS для Bungie signon2."
                : $"DNS работает: {MarathonSignonProbeHost} → {report.SystemSignonIp}";
            report.Recommendation = string.IsNullOrEmpty(report.XboxDohSignonIp)
                ? "Xbox-DNS DoH временно недоступен — проверьте подключение или используйте резервный канал."
                : "Дополнительная настройка DNS не требуется.";
        }

        return report;
    }

    public static (bool Active, string Detail) DetectGlobalNrptOverride()
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig");
            if (root == null) return (false, "");

            foreach (var sub in root.GetSubKeyNames())
            {
                using var sk = root.OpenSubKey(sub);
                if (sk == null) continue;

                var rawName = sk.GetValue("Name");
                var names = rawName switch
                {
                    string[] arr => arr,
                    string s => new[] { s },
                    _ => Array.Empty<string>()
                };
                var isGlobal = names.Any(n =>
                {
                    var trimmed = (n ?? "").Trim();
                    return trimmed == "." || trimmed == "*";
                });
                if (!isGlobal) continue;

                var rawServers = (sk.GetValue("GenericDNSServers") as string ?? "").Trim();
                if (string.IsNullOrEmpty(rawServers)) continue;

                var servers = rawServers
                    .Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (servers.Length == 0) continue;

                var pointsToXbox = servers.All(s =>
                    s.Equals(XboxDnsPrimary, StringComparison.OrdinalIgnoreCase) ||
                    s.Equals(XboxDnsSecondary, StringComparison.OrdinalIgnoreCase));
                if (pointsToXbox) continue;

                return (true, $"{sub} → {string.Join(", ", servers)}");
            }
        }
        catch { }

        return (false, "");
    }

    public static bool IsXboxDohRegistryEnabled(string adapterGuid, string[] adapterDns)
    {
        var hasIps = adapterDns.Contains(XboxDnsPrimary, StringComparer.OrdinalIgnoreCase);
        if (!hasIps) return false;

        try
        {
            using var wk = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DohWellKnownServers\{XboxDnsPrimary}");
            var wkTmpl = wk?.GetValue("Template") as string ?? "";
            var wkOk = wkTmpl.Contains("xbox-dns.ru", StringComparison.OrdinalIgnoreCase);

            var ifaceExplicit = false;
            var ifaceOk = false;
            if (!string.IsNullOrWhiteSpace(adapterGuid))
            {
                using var iface = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\{adapterGuid}\DohInterfaceSettings\Doh\{XboxDnsPrimary}");
                if (iface != null)
                {
                    ifaceExplicit = true;
                    var flags = iface.GetValue("DohFlags");
                    var tmpl = iface.GetValue("DohTemplate") as string ?? "";
                    var flagsNum = flags is long l ? l : flags is int i ? i : 0;
                    ifaceOk = (flagsNum & 1) == 1 && (string.IsNullOrEmpty(tmpl) || tmpl.Contains("xbox-dns.ru", StringComparison.OrdinalIgnoreCase));
                }
            }

            return ifaceExplicit ? ifaceOk : wkOk;
        }
        catch { return false; }
    }

    public static async Task<(bool Ok, string Message)> EnableXboxDohAsync(string? interfaceAlias = null, CancellationToken ct = default)
    {
        if (!ZapretServiceManager.IsAdministrator())
            return (false, "Нужны права администратора для настройки системного DNS/DoH.");

        var (detectedName, detectedGuid, currentDns) = GetActivePhysicalAdapter();
        var alias = string.IsNullOrWhiteSpace(interfaceAlias) ? detectedName : interfaceAlias.Trim();
        if (string.IsNullOrWhiteSpace(alias))
            return (false, "Не найден активный сетевой адаптер Ethernet или Wi-Fi.");

        // Resolve GUID and current DNS of the TARGET adapter (not always the auto-detected one)
        var targetGuid = alias.Equals(detectedName, StringComparison.OrdinalIgnoreCase) ? detectedGuid : "";
        var targetDns = alias.Equals(detectedName, StringComparison.OrdinalIgnoreCase) ? currentDns : Array.Empty<string>();
        try
        {
            var targetNic = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => n.Name.Equals(alias, StringComparison.OrdinalIgnoreCase));
            if (targetNic != null)
            {
                targetGuid = targetNic.Id;
                targetDns = targetNic.GetIPProperties().DnsAddresses
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.ToString())
                    .Distinct()
                    .ToArray();
            }
        }
        catch { }

        // Save backup once before overriding non-Xbox DNS
        SaveBackupIfNeeded(alias, targetDns);

        var build = Environment.OSVersion.Version.Build;
        var escapedAlias = alias.Replace("'", "''");
        var escapedGuid = targetGuid.Replace("'", "''");

        if (build < 22000)
        {
            var script10 = $@"
$ErrorActionPreference = 'Stop'
Set-DnsClientServerAddress -InterfaceAlias '{escapedAlias}' -ServerAddresses @('{XboxDnsPrimary}','{XboxDnsSecondary}')
ipconfig /flushdns | Out-Null
Write-Output 'WIN10_PLAIN_SET'
";
            var (ok10, _, err10) = await RunPowerShellEncodedAsync(script10, ct);
            if (!ok10) return (false, $"Не удалось обновить DNS: {err10}");
            return (true, $"На Windows 10 (build {build}) нет системного DoH — прописаны {XboxDnsPrimary}/{XboxDnsSecondary}. Если провайдер перехватывает UDP/53, включите DoH ({XboxDohTemplate}) в роутере или браузере, либо используйте резервный канал.");
        }

        var script = $@"
$ErrorActionPreference = 'Stop'
$ips = @('{XboxDnsPrimary}','{XboxDnsSecondary}')
$tmpl = '{XboxDohTemplate}'
foreach ($ip in $ips) {{
    $existing = Get-DnsClientDohServerAddress -ServerAddress $ip -ErrorAction SilentlyContinue
    if ($existing) {{
        Set-DnsClientDohServerAddress -ServerAddress $ip -DohTemplate $tmpl -AllowFallbackToUdp $false -AutoUpgrade $true | Out-Null
    }} else {{
        Add-DnsClientDohServerAddress -ServerAddress $ip -DohTemplate $tmpl -AllowFallbackToUdp $false -AutoUpgrade $true | Out-Null
    }}
}}
Set-DnsClientServerAddress -InterfaceAlias '{escapedAlias}' -ServerAddresses $ips
$guid = '{escapedGuid}'
if (-not $guid) {{
    $ad = Get-NetAdapter -Name '{escapedAlias}' -ErrorAction SilentlyContinue
    if ($ad) {{ $guid = $ad.InterfaceGuid }}
}}
if ($guid) {{
    foreach ($ip in $ips) {{
        $key = ""HKLM:\SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\$guid\DohInterfaceSettings\Doh\$ip""
        if (-not (Test-Path $key)) {{ New-Item -Path $key -Force | Out-Null }}
        New-ItemProperty -Path $key -Name 'DohFlags' -PropertyType QWord -Value 1 -Force | Out-Null
        New-ItemProperty -Path $key -Name 'DohTemplate' -PropertyType String -Value $tmpl -Force | Out-Null
    }}
}}
ipconfig /flushdns | Out-Null
Write-Output 'DOH_OK'
";

        var (ok, _, err) = await RunPowerShellEncodedAsync(script, ct);
        if (!ok) return (false, $"Ошибка включения Xbox-DNS DoH: {err}");

        await Task.Delay(1200, ct);
        var check = await CheckDnsHealthAsync(ct);
        if (check.MarathonSignonViaSmartDns)
            return (true, $"Xbox-DNS DoH включён на «{alias}». Проверка: {MarathonSignonProbeHost} → {check.SystemSignonIp}. Перезапустите Steam и Marathon.");

        if (check.NrptOverrideActive)
            return (true, $"Xbox-DNS DoH настроен на «{alias}», НО его перебивает правило NRPT ({check.NrptOverrideDetail}). Отключите OpenVPN Connect / конфликтующий VPN или переключите его на не-RU сервер.");

        return (true, $"Xbox-DNS DoH применён на «{alias}» ({XboxDnsPrimary}/{XboxDnsSecondary}). Текущий ответ {MarathonSignonProbeHost}: {check.SystemSignonIp}. Если старый IP ещё в кэше — перезапустите Steam/игру.");
    }

    public static async Task<(bool Ok, string Message)> RestoreDnsAsync(string? interfaceAlias = null, CancellationToken ct = default)
    {
        if (!ZapretServiceManager.IsAdministrator())
            return (false, "Нужны права администратора для восстановления DNS.");

        var (detectedName, detectedGuid, _) = GetActivePhysicalAdapter();
        var backup = LoadBackup();
        var alias = !string.IsNullOrWhiteSpace(interfaceAlias) ? interfaceAlias.Trim()
            : (!string.IsNullOrWhiteSpace(backup?.InterfaceAlias) ? backup!.InterfaceAlias : detectedName);
        if (string.IsNullOrWhiteSpace(alias))
            return (false, "Не найден сетевой адаптер для восстановления.");

        var targetGuid = alias.Equals(detectedName, StringComparison.OrdinalIgnoreCase) ? detectedGuid : "";
        try
        {
            var targetNic = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => n.Name.Equals(alias, StringComparison.OrdinalIgnoreCase));
            if (targetNic != null) targetGuid = targetNic.Id;
        }
        catch { }

        var escapedAlias = alias.Replace("'", "''");
        var escapedGuid = targetGuid.Replace("'", "''");

        string setCmd;
        string desc;
        if (backup != null && !backup.WasAutomatic && backup.PreviousServers.Length > 0 &&
            backup.InterfaceAlias.Equals(alias, StringComparison.OrdinalIgnoreCase))
        {
            var servers = string.Join(",", backup.PreviousServers.Select(s => $"'{s.Replace("'", "''")}'"));
            setCmd = $"Set-DnsClientServerAddress -InterfaceAlias '{escapedAlias}' -ServerAddresses @({servers})";
            desc = string.Join(", ", backup.PreviousServers);
        }
        else
        {
            setCmd = $"Set-DnsClientServerAddress -InterfaceAlias '{escapedAlias}' -ResetServerAddresses";
            desc = "авто (DHCP)";
        }

        var script = $@"
$ErrorActionPreference = 'Stop'
{setCmd}
$guid = '{escapedGuid}'
if (-not $guid) {{
    $ad = Get-NetAdapter -Name '{escapedAlias}' -ErrorAction SilentlyContinue
    if ($ad) {{ $guid = $ad.InterfaceGuid }}
}}
if ($guid) {{
    foreach ($ip in @('{XboxDnsPrimary}','{XboxDnsSecondary}')) {{
        $key = ""HKLM:\SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\$guid\DohInterfaceSettings\Doh\$ip""
        if (Test-Path $key) {{ Remove-Item -Path $key -Recurse -Force -ErrorAction SilentlyContinue }}
    }}
}}
ipconfig /flushdns | Out-Null
Write-Output 'RESTORED'
";

        var (ok, _, err) = await RunPowerShellEncodedAsync(script, ct);
        if (!ok) return (false, $"Не удалось восстановить DNS: {err}");

        try { if (File.Exists(BackupFilePath)) File.Delete(BackupFilePath); } catch { }
        return (true, $"DNS на «{alias}» восстановлен: {desc}.");
    }

    public static async Task<List<string>> QueryDoHAsync(string dohUrl, string domain, ushort qtype = 1, CancellationToken ct = default)
    {
        try
        {
            var (packet, txid) = BuildDnsQuery(domain, qtype);
            var b64 = Convert.ToBase64String(packet).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{dohUrl}?dns={b64}");
            req.Headers.Accept.ParseAdd("application/dns-message");
            using var resp = await DohClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new List<string>();
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            return ParseDnsResponse(bytes, qtype, txid);
        }
        catch { return new List<string>(); }
    }

    public static async Task<List<string>> QueryUdpDnsAsync(string serverIp, string domain, ushort qtype = 1, int timeoutMs = 2000, CancellationToken ct = default)
    {
        try
        {
            var (query, txid) = BuildDnsQuery(domain, qtype);
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            var endpoint = new IPEndPoint(IPAddress.Parse(serverIp), 53);
            await udp.SendAsync(query, query.Length, endpoint);
            var recv = await udp.ReceiveAsync(cts.Token);
            return ParseDnsResponse(recv.Buffer, qtype, txid);
        }
        catch { return new List<string>(); }
    }

    public static async Task<string> ResolveOsIpv4Async(string host, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(2500);
            var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cts.Token);
            return addrs.FirstOrDefault()?.ToString() ?? "";
        }
        catch { return ""; }
    }

    private static (byte[] Packet, ushort TxId) BuildDnsQuery(string domain, ushort qtype)
    {
        var txBytes = new byte[2];
        RandomNumberGenerator.Fill(txBytes);
        var txId = (ushort)((txBytes[0] << 8) | txBytes[1]);
        using var ms = new MemoryStream();
        ms.Write(txBytes, 0, 2);
        ms.Write(new byte[] { 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });
        foreach (var label in domain.Trim('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var b = Encoding.ASCII.GetBytes(label);
            if (b.Length is < 1 or > 63) throw new ArgumentException($"Некорректная метка DNS: {label}");
            ms.WriteByte((byte)b.Length);
            ms.Write(b, 0, b.Length);
        }
        ms.WriteByte(0);
        ms.WriteByte((byte)(qtype >> 8));
        ms.WriteByte((byte)(qtype & 0xFF));
        ms.Write(new byte[] { 0x00, 0x01 }); // IN
        return (ms.ToArray(), txId);
    }

    private static List<string> ParseDnsResponse(byte[] buf, ushort wantedType, ushort expectedTxId)
    {
        var results = new List<string>();
        if (buf.Length < 12) return results;
        var respTxId = (ushort)((buf[0] << 8) | buf[1]);
        if (respTxId != expectedTxId) return results;
        int qdCount = (buf[4] << 8) | buf[5];
        int anCount = (buf[6] << 8) | buf[7];
        int pos = 12;

        for (int q = 0; q < qdCount; q++)
        {
            pos = SkipDnsName(buf, pos);
            pos += 4;
            if (pos > buf.Length) return results;
        }

        for (int i = 0; i < anCount && pos < buf.Length; i++)
        {
            pos = SkipDnsName(buf, pos);
            if (pos + 10 > buf.Length) break;
            int rtype = (buf[pos] << 8) | buf[pos + 1];
            int rdlen = (buf[pos + 8] << 8) | buf[pos + 9];
            pos += 10;
            if (rdlen < 0 || pos + rdlen > buf.Length) break;

            if (rtype == wantedType)
            {
                if (wantedType == 1 && rdlen == 4)
                {
                    results.Add($"{buf[pos]}.{buf[pos + 1]}.{buf[pos + 2]}.{buf[pos + 3]}");
                }
                else if (wantedType == 16 && rdlen >= 2)
                {
                    var sb = new StringBuilder();
                    int off = pos;
                    int end = pos + rdlen;
                    while (off < end)
                    {
                        int chunkLen = buf[off++];
                        if (off + chunkLen > end) break;
                        sb.Append(Encoding.UTF8.GetString(buf, off, chunkLen));
                        off += chunkLen;
                    }
                    if (sb.Length > 0) results.Add(sb.ToString());
                }
            }
            pos += rdlen;
        }
        return results;
    }

    private static int SkipDnsName(byte[] buf, int pos)
    {
        int guard = 0;
        while (pos >= 0 && pos < buf.Length && guard++ < 64)
        {
            byte len = buf[pos];
            if (len == 0) return pos + 1;
            if ((len & 0xC0) == 0xC0) return pos + 2 <= buf.Length ? pos + 2 : buf.Length;
            if ((len & 0xC0) != 0) return buf.Length;
            pos += 1 + len;
        }
        return buf.Length;
    }

    private static void SaveBackupIfNeeded(string alias, string[] currentDns)
    {
        try
        {
            if (currentDns.Length > 0 && currentDns.All(d => d == XboxDnsPrimary || d == XboxDnsSecondary))
                return; // already pointing to Xbox-DNS DoH, keep older backup

            if (File.Exists(BackupFilePath))
            {
                var existing = LoadBackup();
                if (existing != null && existing.InterfaceAlias.Equals(alias, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            var wasAuto = false;
            try
            {
                var nic = NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n => n.Name.Equals(alias, StringComparison.OrdinalIgnoreCase));
                if (nic != null)
                {
                    using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{nic.Id}");
                    var ns = key?.GetValue("NameServer") as string ?? "";
                    wasAuto = string.IsNullOrWhiteSpace(ns);
                }
            }
            catch { }

            Directory.CreateDirectory(Path.GetDirectoryName(BackupFilePath)!);
            var state = new DnsBackupState
            {
                InterfaceAlias = alias,
                WasAutomatic = wasAuto,
                PreviousServers = wasAuto ? Array.Empty<string>() : currentDns,
                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
            FileIo.WriteAllTextAtomic(BackupFilePath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
        catch { }
    }

    private static DnsBackupState? LoadBackup()
    {
        try
        {
            if (!File.Exists(BackupFilePath)) return null;
            return JsonSerializer.Deserialize<DnsBackupState>(File.ReadAllText(BackupFilePath, Encoding.UTF8));
        }
        catch { return null; }
    }

    private static async Task<(bool Ok, string StdOut, string StdErr)> RunPowerShellEncodedAsync(string script, CancellationToken ct)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var res = await ProcessRunner.RunAsync(
            "powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded },
            timeoutMs: 25000,
            ct: ct);
        return (res.ExitCode == 0 && !res.TimedOut, res.StdOut, res.TimedOut ? "таймаут PowerShell" : res.StdErr);
    }
}
