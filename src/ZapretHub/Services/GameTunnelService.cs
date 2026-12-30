using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;

namespace ZapretHub.Services;

/// <summary>
/// Manages a selective Layer-3 game-only Cloudflare WARP tunnel (Diniboy1123/usque nativetun over HTTP/2
/// using official unaltered WireGuard LLC wintun.dll) that routes ONLY compact game/AWS-EU/EA CIDRs
/// (zapret\lists\ipset-game-eu.txt) through the tunnel via netsh stdin (no %TEMP% script races).
/// Never sets a 0.0.0.0/0 default route, so .ru, banks, YouTube, Discord, Twitch, Steam, Akamai,
/// Marathon, and Back 4 Blood stay 100% DIRECT.
/// </summary>
public static class GameTunnelService
{
    public const string InterfaceName = "ZapretHubGame";
    private static readonly string NetshPath = Path.Combine(Environment.SystemDirectory, "netsh.exe");
    private static readonly SemaphoreSlim LifecycleGate = new(1, 1);
    private static readonly object Sync = new();
    private static Process? _proc;
    private static int _appliedIfIndex = -1;
    private static List<string> _appliedCidrs = new();
    private static string _lastLogLine = "";
    private static string _lastStatus = "Остановлен";

    public static event Action<string>? StatusChanged;

    public static string ConfigPath => Path.Combine(ConfigService.AppDataDir, "usque-game-config.json");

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

    public static int ActiveRouteCount { get { lock (Sync) return _appliedCidrs.Count; } }
    public static string LastStatus { get { lock (Sync) return _lastStatus; } }

    public static List<string> FindGamesRequiringTunnel()
    {
        try
        {
            return GameScannerService.DiscoverInstalledGames()
                .Where(g =>
                    g.Signature?.Id is "bf6" or "fortnite" or "apex" ||
                    g.Name.Contains("Fortnite", StringComparison.OrdinalIgnoreCase) ||
                    g.Name.Contains("Battlefield", StringComparison.OrdinalIgnoreCase))
                .Select(g => g.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch { return new List<string>(); }
    }

    public static string FindIpsetGamePath(string? zapretDir = null)
    {
        if (!string.IsNullOrWhiteSpace(zapretDir))
        {
            var custom = Path.Combine(zapretDir, "lists", "ipset-game-eu.txt");
            if (File.Exists(custom)) return custom;
        }
        return Path.Combine(ConfigService.AppBaseDir, "zapret", "lists", "ipset-game-eu.txt");
    }

    public static List<string> LoadSafeGameCidrs(string? zapretDir = null, IEnumerable<string>? extraCidrs = null)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = FindIpsetGamePath(zapretDir);
        if (File.Exists(path))
        {
            foreach (var raw in File.ReadLines(path, Encoding.UTF8))
            {
                var line = raw.Split('#', 2)[0].Trim();
                if (TryNormalizeAllowedGameCidr(line, out var canonical))
                    set.Add(canonical);
            }
        }
        if (extraCidrs != null)
        {
            foreach (var raw in extraCidrs)
            {
                var line = (raw ?? "").Split('#', 2)[0].Trim();
                if (TryNormalizeAllowedGameCidr(line, out var canonical))
                    set.Add(canonical);
            }
        }
        return set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool IsAllowedGameCidr(string cidr) => TryNormalizeAllowedGameCidr(cidr, out _);

    private static bool TryNormalizeAllowedGameCidr(string cidr, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(cidr)) return false;
        var slash = cidr.IndexOf('/');
        if (slash <= 0 || slash >= cidr.Length - 1) return false;
        var ipPart = cidr[..slash];
        // Require strict dotted-quad IPv4 (reject shorthand like "10/8")
        if (ipPart.Split('.').Length != 4) return false;
        if (!IPAddress.TryParse(ipPart, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        if (!int.TryParse(cidr[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) || prefix is < 8 or > 32)
            return false;

        var b = ip.GetAddressBytes();
        uint val = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];

        // Reject RFC 6890 reserved/private/loopback/link-local/CGNAT/TEST-NET/benchmark, Akamai (2.0.0.0/8),
        // Cloudflare WARP endpoints (162.159.0.0/16), Xbox-DNS DoH (111.88.96.0/24), and SmartDNS (87.228.47.0/24).
        if (Overlaps(val, prefix, 0x00000000u, 8)) return false;  // 0.0.0.0/8
        if (Overlaps(val, prefix, 0x02000000u, 8)) return false;  // 2.0.0.0/8 (Akamai)
        if (Overlaps(val, prefix, 0x0A000000u, 8)) return false;  // 10.0.0.0/8
        if (Overlaps(val, prefix, 0x64400000u, 10)) return false; // 100.64.0.0/10
        if (Overlaps(val, prefix, 0x7F000000u, 8)) return false;  // 127.0.0.0/8
        if (Overlaps(val, prefix, 0xA9FE0000u, 16)) return false; // 169.254.0.0/16
        if (Overlaps(val, prefix, 0xAC100000u, 12)) return false; // 172.16.0.0/12
        if (Overlaps(val, prefix, 0xC0000000u, 24)) return false; // 192.0.0.0/24
        if (Overlaps(val, prefix, 0xC0000200u, 24)) return false; // 192.0.2.0/24
        if (Overlaps(val, prefix, 0xC0A80000u, 16)) return false; // 192.168.0.0/16
        if (Overlaps(val, prefix, 0xC6120000u, 15)) return false; // 198.18.0.0/15
        if (Overlaps(val, prefix, 0xC6336400u, 24)) return false; // 198.51.100.0/24
        if (Overlaps(val, prefix, 0xCB007100u, 24)) return false; // 203.0.113.0/24
        if (Overlaps(val, prefix, 0xE0000000u, 4)) return false;  // 224.0.0.0/4
        if (Overlaps(val, prefix, 0xF0000000u, 4)) return false;  // 240.0.0.0/4
        if (Overlaps(val, prefix, 0xA29F0000u, 16)) return false; // 162.159.0.0/16 (Cloudflare WARP endpoint)
        if (Overlaps(val, prefix, 0x6F586000u, 24)) return false; // 111.88.96.0/24 (Xbox-DNS DoH)
        if (Overlaps(val, prefix, 0x57E42F00u, 24)) return false; // 87.228.47.0/24 (Xbox-DNS SmartDNS)

        uint mask = 0xFFFFFFFFu << (32 - prefix);
        uint net = val & mask;
        var netIp = new IPAddress(new[] { (byte)(net >> 24), (byte)(net >> 16), (byte)(net >> 8), (byte)net });
        canonical = $"{netIp}/{prefix}";
        return true;
    }

    private static bool Overlaps(uint addrA, int prefA, uint addrB, int prefB)
    {
        int minPref = Math.Min(prefA, prefB);
        uint mask = minPref == 0 ? 0u : (0xFFFFFFFFu << (32 - minPref));
        return (addrA & mask) == (addrB & mask);
    }

    public static bool IsCloudflareWarpTunActive()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(n =>
                n.OperationalStatus == OperationalStatus.Up &&
                n.Name.Contains("CloudflareWARP", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    public static async Task<(bool Ok, string Message)> StartAsync(
        string? zapretDir = null,
        IEnumerable<string>? extraCidrs = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await LifecycleGate.WaitAsync(ct);
        try
        {
            if (!ZapretServiceManager.IsAdministrator())
                return (false, "Для игрового туннеля нужны права администратора (создание Wintun-адаптера и маршрутов).");

            if (IsCloudflareWarpTunActive())
                return (false, "Обнаружен активный системный Cloudflare WARP TUN. Сначала отключите его (warp-cli disconnect).");

            var usqueExe = ConfigService.EmbeddedUsquePath;
            if (!File.Exists(usqueExe))
                return (false, "Не найден core\\usque.exe.");

            if (!File.Exists(ConfigService.EmbeddedWintunPath))
                return (false, "Не найден core\\wintun.dll.");

            var cidrs = LoadSafeGameCidrs(zapretDir, extraCidrs);
            if (cidrs.Count == 0)
                return (false, "Список игровых подсетей ipset-game-eu.txt пуст или не найден.");

            if (IsRunning && ActiveRouteCount > 0)
                return (true, LastStatus);

            await StopCoreAsync();

            SetStatus("Регистрация игрового канала WARP...");
            progress?.Report(LastStatus);
            var (regOk, regErr) = await UsqueHelper.EnsureRegisteredAsync(usqueExe, ConfigPath, ct);
            if (!regOk)
            {
                SetStatus($"Ошибка регистрации: {regErr}");
                return (false, LastStatus);
            }

            SetStatus($"Поднимаю адаптер {InterfaceName} (HTTP/2)...");
            progress?.Report(LastStatus);
            lock (Sync) _lastLogLine = "";

            var psi = new ProcessStartInfo(usqueExe)
            {
                WorkingDirectory = Path.GetDirectoryName(usqueExe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(ConfigPath);
            psi.ArgumentList.Add("nativetun");
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add(InterfaceName);
            psi.ArgumentList.Add("--http2");
            psi.ArgumentList.Add("--no-tunnel-ipv6");
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add("1280");
            psi.ArgumentList.Add("--always-reconnect");

            var proc = Process.Start(psi);
            if (proc == null)
            {
                SetStatus("Не удалось запустить usque nativetun.");
                return (false, LastStatus);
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
                int oldIf;
                List<string> oldCidrs;
                bool owned;
                lock (Sync)
                {
                    owned = ReferenceEquals(_proc, proc);
                    if (!owned) { oldIf = -1; oldCidrs = new(); }
                    else
                    {
                        _proc = null;
                        oldIf = _appliedIfIndex;
                        oldCidrs = _appliedCidrs;
                        _appliedIfIndex = -1;
                        _appliedCidrs = new List<string>();
                    }
                }
                try { proc.Dispose(); } catch { }
                if (owned)
                {
                    if (oldIf > 0 && oldCidrs.Count > 0)
                        _ = RemoveActiveRoutesAsync(oldIf, oldCidrs);
                    SetStatus("Остановлен");
                }
            };
            proc.EnableRaisingEvents = true;
            if (proc.HasExited)
            {
                try { proc.Dispose(); } catch { }
                SetStatus("usque nativetun завершился сразу после запуска.");
                return (false, LastStatus);
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            lock (Sync) _proc = proc;

            var ifIndex = await WaitForTunnelInterfaceAsync(proc, ct);
            if (ifIndex <= 0)
            {
                string detail;
                lock (Sync) detail = _lastLogLine;
                await StopCoreAsync();
                SetStatus(string.IsNullOrEmpty(detail)
                    ? "Адаптер ZapretHubGame не поднялся за 15 с."
                    : $"Ошибка адаптера: {NetworkHelpers.Truncate(detail, 120)}");
                return (false, LastStatus);
            }

            await RemoveDefaultRoutesIfPresentAsync(ifIndex, ct);

            SetStatus($"Добавляю {cidrs.Count} игровых маршрутов AWS EU / EA...");
            progress?.Report(LastStatus);
            var (routeOk, routeErr) = await ApplyActiveRoutesAsync(ifIndex, cidrs, ct);
            if (!routeOk)
            {
                await StopCoreAsync();
                SetStatus($"Ошибка маршрутизации: {routeErr}");
                return (false, LastStatus);
            }

            lock (Sync)
            {
                _appliedIfIndex = ifIndex;
                _appliedCidrs = cidrs;
            }

            SetStatus($"Активен ({cidrs.Count} подсетей AWS EU / EA, HTTP/2)");
            progress?.Report(LastStatus);
            return (true, LastStatus);
        }
        catch (OperationCanceledException)
        {
            await StopCoreAsync();
            return (false, "Отменено.");
        }
        catch (Exception ex)
        {
            await StopCoreAsync();
            SetStatus($"Ошибка игрового туннеля: {ex.Message}");
            return (false, LastStatus);
        }
        finally
        {
            LifecycleGate.Release();
        }
    }

    public static void Stop()
    {
        if (!LifecycleGate.Wait(TimeSpan.FromSeconds(5)))
        {
            StopCoreSync();
            return;
        }
        try { StopCoreSync(); }
        finally { LifecycleGate.Release(); }
    }

    private static Task StopCoreAsync() => Task.Run(StopCoreSync);

    private static void StopCoreSync()
    {
        Process? procToKill;
        int ifIndex;
        List<string> cidrs;
        lock (Sync)
        {
            procToKill = _proc;
            _proc = null;
            ifIndex = _appliedIfIndex;
            cidrs = _appliedCidrs;
            _appliedIfIndex = -1;
            _appliedCidrs = new List<string>();
        }

        if (ifIndex > 0 && cidrs.Count > 0)
        {
            try { Task.Run(() => RemoveActiveRoutesAsync(ifIndex, cidrs)).Wait(TimeSpan.FromSeconds(10)); } catch { }
        }

        FileIo.KillAndDispose(ref procToKill, 2500);
        SetStatus("Остановлен");
    }

    private static async Task<int> WaitForTunnelInterfaceAsync(Process proc, CancellationToken ct)
    {
        for (int i = 0; i < 30; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited) return -1;

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (!ni.Name.Equals(InterfaceName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    var ipProps = ni.GetIPProperties();
                    var hasIpv4 = ipProps.UnicastAddresses.Any(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                    if (!hasIpv4) continue;
                    var v4 = ipProps.GetIPv4Properties();
                    if (v4 != null && v4.Index > 0) return v4.Index;
                }
            }
            catch { }

            await Task.Delay(500, ct);
        }
        return -1;
    }

    private static async Task RemoveDefaultRoutesIfPresentAsync(int ifIndex, CancellationToken ct)
    {
        var cmds = new StringBuilder();
        cmds.Append($"interface ipv4 delete route prefix=0.0.0.0/0 interface={ifIndex} store=active\r\n");
        cmds.Append($"interface ipv4 delete route prefix=0.0.0.0/1 interface={ifIndex} store=active\r\n");
        cmds.Append($"interface ipv4 delete route prefix=128.0.0.0/1 interface={ifIndex} store=active\r\n");
        cmds.Append("bye\r\n");
        try { await ProcessRunner.RunAsync(NetshPath, Array.Empty<string>(), 8000, cmds.ToString(), ct).ConfigureAwait(false); }
        catch { }
    }

    private static async Task<(bool Ok, string Error)> ApplyActiveRoutesAsync(int ifIndex, List<string> cidrs, CancellationToken ct)
    {
        var sb = new StringBuilder(cidrs.Count * 96 + 8);
        foreach (var cidr in cidrs)
        {
            sb.Append("interface ipv4 add route prefix=").Append(cidr)
              .Append(" interface=").Append(ifIndex)
              .Append(" nexthop=0.0.0.0 metric=5 store=active\r\n");
        }
        sb.Append("bye\r\n");

        var res = await ProcessRunner.RunAsync(NetshPath, Array.Empty<string>(), 15000, sb.ToString(), ct).ConfigureAwait(false);
        if (res.TimedOut) return (false, "таймаут netsh при добавлении маршрутов");
        if (res.ExitCode != 0 && !string.IsNullOrWhiteSpace(res.StdErr))
            return (false, NetworkHelpers.Truncate(res.StdErr, 140));

        // Verify at least the primary AWS EU prefix actually exists on our TUN interface
        var check = await ProcessRunner.RunAsync(NetshPath,
            new[] { "interface", "ipv4", "show", "route", $"interface={ifIndex}" }, 5000, null, ct).ConfigureAwait(false);
        if (check.ExitCode == 0 && check.StdOut.Contains("18.156.0.0/14", StringComparison.OrdinalIgnoreCase))
            return (true, "");

        return res.ExitCode == 0
            ? (true, "")
            : (false, NetworkHelpers.Truncate(string.IsNullOrWhiteSpace(res.StdErr) ? res.StdOut : res.StdErr, 140));
    }

    private static async Task RemoveActiveRoutesAsync(int ifIndex, List<string> cidrs)
    {
        var sb = new StringBuilder(cidrs.Count * 90 + 8);
        foreach (var cidr in cidrs)
        {
            sb.Append("interface ipv4 delete route prefix=").Append(cidr)
              .Append(" interface=").Append(ifIndex)
              .Append(" store=active\r\n");
        }
        sb.Append("bye\r\n");
        try { await ProcessRunner.RunAsync(NetshPath, Array.Empty<string>(), 10000, sb.ToString()).ConfigureAwait(false); }
        catch { }
    }

    private static void SetStatus(string status)
    {
        lock (Sync) _lastStatus = status;
        StatusChanged?.Invoke(status);
    }
}
