using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ZapretHub.Services;

/// <summary>
/// Smart Geo-Bypass Split-PAC: routes ONLY geo-blocked websites and Kick metadata hosts
/// through the embedded official Psiphon 3 local HTTP/SOCKS5 proxy via an in-process PAC server.
/// Automatically chains Psiphon through local Cloudflare WARP Proxy (embedded usque HTTP/2
/// or Cloudflare WARP Desktop MASQUE h2) when available so Psiphon connects past TSPU quickly
/// with zero TUN adapter conflict.
/// Heavy video streams (stream.kick.com 1080p60, *.live-video.net, googlevideo.com), games,
/// YouTube 4K, Twitch, Discord, banking, and .ru/.su/.рф sites stay DIRECT at full ISP speed.
/// </summary>
public static class KickGeoBypassService
{
    private const string PsiphonRegPath = @"Software\Psiphon3";
    private const string InternetSettingsRegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string PacPathMarker = "/zaprethub.pac";

    private static readonly Regex SafeDomainRegex = new(@"^[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?\.[a-z]{2,}$", RegexOptions.Compiled);

    private static readonly HashSet<string> ExactOnlyKickHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "kick.com", "www.kick.com", "web.kick.com", "api.kick.com", "player.kick.com"
    };

    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_REFRESH = 37;
    private const int SW_HIDE = 0;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;

    private static readonly object Sync = new();
    private static Process? _proc;
    private static TcpListener? _pacListener;
    private static CancellationTokenSource? _pacCts;
    private static CancellationTokenSource? _hideCts;
    private static int _httpPort;
    private static int _socksPort;
    private static int _pacPort;
    private static volatile string _pacScript = "";
    private static bool _hasRegBackup;
    private static object? _origSkipProxy;
    private static object? _origSkipAuto;
    private static object? _origSkipBrowser;
    private static object? _origUiPlacement;
    private static object? _origHttpPort;
    private static object? _origSocksPort;
    private static object? _origParentProxy;
    private static object? _origAutoConfigUrl;
    private static bool _autoConfigWasOwned;
    private static bool _usedWarpChain;
    private static bool _usedHeadlessCore;
    private static string _warpChainKind = "";

    public static bool IsRunning
    {
        get
        {
            lock (Sync)
                return (_proc is { HasExited: false } || PsiphonCoreService.IsRunning) && _pacListener != null;
        }
    }

    public static string EgressLocation { get; private set; } = "";
    public static int HttpPort => _httpPort;
    public static int SocksPort => _socksPort;
    public static bool UsedWarpChain => _usedWarpChain;
    public static string PacUrl { get; private set; } = "";
    public static string LastStatus { get; private set; } = "Остановлен";
    public static event Action<string>? StatusChanged;

    public static string ExtensionDir => Path.Combine(ConfigService.AppBaseDir, "extensions", "kick-bypass");

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOptionW(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static void NotifyWinInet()
    {
        try
        {
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }
        catch { }
    }

    public static void CleanupStalePacOnStartup()
    {
        try
        {
            using var inet = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, true);
            var cur = inet?.GetValue("AutoConfigURL") as string ?? "";
            if (cur.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
                cur.Contains(PacPathMarker, StringComparison.OrdinalIgnoreCase))
            {
                inet?.DeleteValue("AutoConfigURL", false);
                NotifyWinInet();
            }
        }
        catch { }
    }

    public static string[] NormalizeDomains(IEnumerable<string>? domains)
    {
        if (domains == null) return Array.Empty<string>();
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in domains)
        {
            var d = raw.Trim().ToLowerInvariant();
            if (d.StartsWith("http://", StringComparison.Ordinal)) d = d[7..];
            else if (d.StartsWith("https://", StringComparison.Ordinal)) d = d[8..];
            var slash = d.IndexOf('/');
            if (slash >= 0) d = d[..slash];
            var colon = d.IndexOf(':');
            if (colon >= 0) d = d[..colon];
            if (d.StartsWith("*.", StringComparison.Ordinal)) d = d[2..];
            d = d.Trim('.');
            if (string.IsNullOrEmpty(d) || d.EndsWith(".ru", StringComparison.Ordinal) || d.EndsWith(".su", StringComparison.Ordinal))
                continue;
            if (!SafeDomainRegex.IsMatch(d)) continue;
            if (seen.Add(d)) list.Add(d);
        }
        return list.ToArray();
    }

    public static string BuildPacScript(IEnumerable<string> domains, int httpPort, int socksPort)
    {
        var clean = NormalizeDomains(domains);
        var exact = clean.Where(d => ExactOnlyKickHosts.Contains(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var suffixes = clean.Where(d => !ExactOnlyKickHosts.Contains(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var sb = new StringBuilder();
        sb.AppendLine("function FindProxyForURL(url, host) {");
        sb.AppendLine("  host = (host || \"\").toLowerCase();");
        sb.AppendLine("  if (isPlainHostName(host) || host === \"localhost\" || host === \"127.0.0.1\" || host === \"::1\") return \"DIRECT\";");
        sb.AppendLine("  if (dnsDomainIs(host, \".ru\") || dnsDomainIs(host, \".su\") || host === \"stream.kick.com\" || host === \"files.kick.com\" || host === \"assets.kick.com\" || host === \"static.kick.com\" || dnsDomainIs(host, \".live-video.net\")) return \"DIRECT\";");
        sb.AppendLine($"  var p = \"PROXY 127.0.0.1:{httpPort}; SOCKS5 127.0.0.1:{socksPort}; DIRECT\";");
        if (exact.Length > 0)
        {
            sb.Append("  if (");
            sb.Append(string.Join(" || ", exact.Select(h => $"host === \"{h}\"")));
            sb.AppendLine(") return p;");
        }
        if (suffixes.Length > 0)
        {
            sb.Append("  var sfx = [");
            sb.Append(string.Join(",", suffixes.Select(d => $"\"{d}\"")));
            sb.AppendLine("];");
            sb.AppendLine("  for (var i = 0; i < sfx.length; i++) {");
            sb.AppendLine("    var d = sfx[i];");
            sb.AppendLine("    if (host === d || dnsDomainIs(host, \".\" + d)) return p;");
            sb.AppendLine("  }");
        }
        sb.AppendLine("  return \"DIRECT\";");
        sb.AppendLine("}");
        return sb.ToString();
    }

    public static void UpdateDomainsLive(IEnumerable<string> domains)
    {
        lock (Sync)
        {
            if (_pacListener == null || _httpPort <= 0) return;
            _pacScript = BuildPacScript(domains, _httpPort, _socksPort);
            PacUrl = $"http://127.0.0.1:{_pacPort}{PacPathMarker}?t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        }
        ApplyAutoConfigUrl(PacUrl);
    }

    public static async Task<(bool Ok, string Message)> StartAsync(
        string customPsiphonPath,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        IEnumerable<string>? geoDomains = null,
        bool chainViaWarpProxy = true,
        int warpProxyPort = 40000)
    {
        if (IsRunning && !string.IsNullOrEmpty(EgressLocation))
        {
            if (geoDomains != null) UpdateDomainsLive(geoDomains);
            return (true, LastStatus);
        }

        var useHeadlessCore = PsiphonCoreService.IsConfigured;
        var exe = useHeadlessCore ? "" : PsiphonService.FindPsiphonExe(customPsiphonPath);
        if (!useHeadlessCore && string.IsNullOrEmpty(exe))
        {
            LastStatus = "psiphon3.exe не найден";
            StatusChanged?.Invoke(LastStatus);
            return (false, "Не найден ни headless psiphon-tunnel-core + data\\psiphon.config, ни встроенный core\\psiphon3.exe.");
        }

        var domainList = NormalizeDomains(geoDomains);
        if (domainList.Length == 0)
            domainList = ExactOnlyKickHosts.ToArray();

        Stop();
        PsiphonService.Stop();
        await Task.Delay(250, ct);

        try
        {
            BackupRegistryOnce();

            // Optionally accelerate Psiphon bootstrap via local WARP Proxy (no TUN adapter conflict!).
            // Priority: existing loopback WARP -> embedded portable usque (HTTP/2) -> WARP Desktop CLI -> direct Psiphon.
            string parentProxy = "";
            _usedWarpChain = false;
            _warpChainKind = "";
            if (chainViaWarpProxy && warpProxyPort is >= 1024 and <= 65535)
            {
                if (await CanConnectLoopbackAsync(warpProxyPort, 300))
                {
                    parentProxy = $"127.0.0.1:{warpProxyPort}";
                    _usedWarpChain = true;
                    _warpChainKind = "WARP→Psiphon";
                }
                else
                {
                    if (!string.IsNullOrEmpty(UsqueService.FindUsqueExe()))
                    {
                        var (usqueOk, usquePort, usqueMsg) = await UsqueService.StartAsync(warpProxyPort, progress, ct);
                        if (usqueOk && usquePort > 0)
                        {
                            parentProxy = $"127.0.0.1:{usquePort}";
                            _usedWarpChain = true;
                            _warpChainKind = "usque→Psiphon";
                        }
                        else
                        {
                            progress?.Report($"Встроенный WARP (usque) недоступен ({usqueMsg}), пробую резерв...");
                        }
                    }

                    if (string.IsNullOrEmpty(parentProxy))
                    {
                        var warpStatus = await VpnHybridService.GetWarpStatusAsync();
                        if (warpStatus.Equals("Disconnected", StringComparison.OrdinalIgnoreCase))
                        {
                            progress?.Report("Поднимаю WARP Proxy (MASQUE h2) для быстрого старта Psiphon...");
                            await VpnHybridService.StartWarpProxyCoexistAsync(warpProxyPort, "MASQUE", "h2-only");
                            for (int w = 0; w < 6; w++)
                            {
                                if (await CanConnectLoopbackAsync(warpProxyPort, 300))
                                {
                                    parentProxy = $"127.0.0.1:{warpProxyPort}";
                                    _usedWarpChain = true;
                                    _warpChainKind = "WARP→Psiphon";
                                    break;
                                }
                                await Task.Delay(500, ct);
                            }
                        }
                    }
                }
            }

            _httpPort = PickFreePort(18081);
            _socksPort = PickFreePort(18082, _httpPort);
            _usedHeadlessCore = false;

            string loc = "";
            string modeNote = _usedWarpChain ? _warpChainKind : "Psiphon";

            // Priority 1: 100% headless psiphon-tunnel-core (ConsoleClient) if binary + data\psiphon.config are present.
            if (useHeadlessCore)
            {
                var upstreamUrl = string.IsNullOrEmpty(parentProxy) ? "" : $"http://{parentProxy}";
                var coreMode = _usedWarpChain ? _warpChainKind.Replace("Psiphon", "Core") : "psiphon-core";
                LastStatus = $"Запуск {coreMode} (headless)...";
                StatusChanged?.Invoke(LastStatus);

                var (coreOk, coreMsg) = await PsiphonCoreService.StartAsync(_httpPort, _socksPort, upstreamUrl, progress, ct);
                if (coreOk)
                {
                    _usedHeadlessCore = true;
                    modeNote = coreMode;
                    loc = await WaitForNonRuEgressAsync(_httpPort, null, progress, modeNote, ct);
                }
                else
                {
                    progress?.Report($"Headless psiphon-tunnel-core не запустился ({coreMsg}), пробую скрытый psiphon3.exe...");
                    exe = PsiphonService.FindPsiphonExe(customPsiphonPath);
                    if (string.IsNullOrEmpty(exe))
                    {
                        Stop();
                        LastStatus = coreMsg;
                        StatusChanged?.Invoke(LastStatus);
                        return (false, coreMsg);
                    }
                }
            }

            // Priority 2: official signed psiphon3.exe with GUI completely hidden (SkipBrowser=1 + showCmd=2 + SW_HIDE).
            if (!_usedHeadlessCore)
            {
                using (var key = Registry.CurrentUser.CreateSubKey(PsiphonRegPath))
                {
                    key.SetValue("SkipProxySettings", 1, RegistryValueKind.DWord);
                    key.SetValue("SkipAutoConnect", 0, RegistryValueKind.DWord);
                    key.SetValue("SkipBrowser", 1, RegistryValueKind.DWord);
                    key.SetValue("LocalHttpProxyPort", _httpPort, RegistryValueKind.DWord);
                    key.SetValue("LocalSocksProxyPort", _socksPort, RegistryValueKind.DWord);
                    key.SetValue("SSHParentProxyHost", parentProxy, RegistryValueKind.String);
                    key.SetValue("UIWindowPlacement", "{\"rcNormalPosition.bottom\":600,\"rcNormalPosition.left\":100,\"rcNormalPosition.right\":600,\"rcNormalPosition.top\":100,\"showCmd\":2}", RegistryValueKind.String);
                }

                modeNote = _usedWarpChain ? _warpChainKind : "Psiphon";
                LastStatus = $"Запуск {modeNote} для гео-сайтов...";
                progress?.Report(LastStatus);
                StatusChanged?.Invoke(LastStatus);

                var psi = new ProcessStartInfo(exe)
                {
                    WorkingDirectory = Path.GetDirectoryName(exe)!,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Minimized
                };

                var proc = Process.Start(psi);
                if (proc == null)
                {
                    RestoreRegistry();
                    LastStatus = "Не удалось запустить psiphon3.exe";
                    StatusChanged?.Invoke(LastStatus);
                    return (false, LastStatus);
                }

                proc.EnableRaisingEvents = true;
                proc.Exited += (_, _) =>
                {
                    bool shouldCleanup;
                    lock (Sync) shouldCleanup = ReferenceEquals(_proc, proc);
                    if (shouldCleanup) Stop();
                };

                var hideCts = new CancellationTokenSource();
                lock (Sync)
                {
                    _proc = proc;
                    _hideCts = hideCts;
                }

                _ = HideProcessWindowsLoopAsync((uint)proc.Id, hideCts.Token);

                loc = await WaitForNonRuEgressAsync(_httpPort, proc, progress, modeNote, ct);
            }

            if (string.IsNullOrEmpty(loc))
            {
                Stop();
                LastStatus = $"{modeNote} не успел подключиться";
                StatusChanged?.Invoke(LastStatus);
                return (false, $"{modeNote} не смог установить соединение (попробуйте повторить или включить WARP Proxy).");
            }

            EgressLocation = loc;
            StartPacServer(domainList, _httpPort, _socksPort);
            ApplyAutoConfigUrl(PacUrl);

            LastStatus = $"Активен ({loc}, {modeNote} • {domainList.Length} доменов • игры/видео напрямую)";
            progress?.Report($"Geo-Bypass активен ({loc}, {modeNote})");
            StatusChanged?.Invoke(LastStatus);
            return (true, LastStatus);
        }
        catch (OperationCanceledException)
        {
            Stop();
            return (false, "Отменено.");
        }
        catch (Exception ex)
        {
            Stop();
            LastStatus = $"Ошибка Geo-Bypass: {ex.Message}";
            StatusChanged?.Invoke(LastStatus);
            return (false, LastStatus);
        }
    }

    public static void Stop()
    {
        Process? procToKill;
        TcpListener? listener;
        CancellationTokenSource? cts;
        CancellationTokenSource? hideCts;
        bool needRestore;

        lock (Sync)
        {
            procToKill = _proc;
            _proc = null;
            listener = _pacListener;
            _pacListener = null;
            cts = _pacCts;
            _pacCts = null;
            hideCts = _hideCts;
            _hideCts = null;
            needRestore = _hasRegBackup || _autoConfigWasOwned;
        }

        try { hideCts?.Cancel(); } catch { }
        try { hideCts?.Dispose(); } catch { }
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }

        PsiphonCoreService.Stop();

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

        if (needRestore) RestoreRegistry();

        UsqueService.Stop();

        EgressLocation = "";
        PacUrl = "";
        _httpPort = 0;
        _socksPort = 0;
        _pacPort = 0;
        _usedWarpChain = false;
        _usedHeadlessCore = false;
        _warpChainKind = "";
        LastStatus = "Остановлен";
        StatusChanged?.Invoke(LastStatus);
    }

    private static async Task HideProcessWindowsLoopAsync(uint targetPid, CancellationToken ct)
    {
        // Fast scan for the first ~3s to catch initial window creation immediately, then gentle checks up to ~15s.
        bool hidAny = false;
        for (int i = 0; i < 60 && !ct.IsCancellationRequested; i++)
        {
            try
            {
                EnumWindows((hWnd, _) =>
                {
                    GetWindowThreadProcessId(hWnd, out var pid);
                    if (pid == targetPid && IsWindowVisible(hWnd))
                    {
                        var exStyle = GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64();
                        if ((exStyle & WS_EX_TOOLWINDOW) == 0 || (exStyle & WS_EX_APPWINDOW) != 0)
                        {
                            var next = (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
                            SetWindowLongPtr(hWnd, GWL_EXSTYLE, new IntPtr(next));
                        }
                        ShowWindow(hWnd, SW_HIDE);
                        hidAny = true;
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            var delayMs = i < 30 ? 80 : 250;
            try { await Task.Delay(delayMs, ct); } catch { break; }
            if (hidAny && i > 45) break;
        }
    }

    private static void StartPacServer(IEnumerable<string> domains, int httpPort, int socksPort)
    {
        _pacScript = BuildPacScript(domains, httpPort, socksPort);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _pacPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        PacUrl = $"http://127.0.0.1:{_pacPort}{PacPathMarker}?t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

        var cts = new CancellationTokenSource();
        lock (Sync)
        {
            _pacListener = listener;
            _pacCts = cts;
        }

        _ = Task.Run(() => ServePacLoopAsync(listener, cts), cts.Token);
    }

    private static async Task ServePacLoopAsync(TcpListener listener, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        using var gate = new SemaphoreSlim(16);
        var inFlight = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(ct); }
                catch { break; }

                // Bound concurrent PAC responses so runaway browser loops cannot spike thread pool/memory
                if (!await gate.WaitAsync(500, ct))
                {
                    client.Dispose();
                    continue;
                }

                var task = Task.Run(async () =>
                {
                    try
                    {
                        using (client)
                        {
                            client.ReceiveTimeout = 1500;
                            client.SendTimeout = 1500;
                            await using var stream = client.GetStream();
                            var buf = new byte[512];
                            using var readCts = new CancellationTokenSource(1200);
                            try { _ = await stream.ReadAsync(buf, readCts.Token); } catch { }

                            var bodyBytes = Encoding.UTF8.GetBytes(_pacScript);
                            var headerBytes = Encoding.ASCII.GetBytes(
                                "HTTP/1.1 200 OK\r\n" +
                                "Content-Type: application/x-ns-proxy-autoconfig\r\n" +
                                "Cache-Control: no-store, no-cache, must-revalidate\r\n" +
                                $"Content-Length: {bodyBytes.Length}\r\n" +
                                "Connection: close\r\n\r\n");

                            await stream.WriteAsync(headerBytes, ct);
                            await stream.WriteAsync(bodyBytes, ct);
                            await stream.FlushAsync(ct);
                        }
                    }
                    catch { }
                    finally { gate.Release(); }
                });
                inFlight.RemoveAll(t => t.IsCompleted);
                inFlight.Add(task);
            }
        }
        finally
        {
            if (inFlight.Count > 0)
            {
                try { await Task.WhenAll(inFlight); } catch { }
            }
            cts.Dispose();
        }
    }

    private static async Task<string> WaitForNonRuEgressAsync(int httpPort, Process? proc, IProgress<string>? progress, string modeNote, CancellationToken ct)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy($"http://127.0.0.1:{httpPort}"),
            ConnectTimeout = TimeSpan.FromSeconds(4)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };

        for (int attempt = 1; attempt <= 50; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (proc != null && proc.HasExited) return "";
            if (proc == null && !PsiphonCoreService.IsRunning) return "";

            if (attempt == 1 || attempt % 4 == 0)
                progress?.Report($"Подключаю Smart Geo-Bypass ({modeNote}, {attempt}с)...");

            if (await CanConnectLoopbackAsync(httpPort, 300))
            {
                try
                {
                    var trace = await client.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", ct);
                    foreach (var line in trace.Split('\n'))
                    {
                        if (line.StartsWith("loc=", StringComparison.OrdinalIgnoreCase))
                        {
                            var loc = line[4..].Trim().ToUpperInvariant();
                            if (!string.IsNullOrEmpty(loc) && loc != "RU")
                                return loc;
                        }
                    }
                }
                catch { }
            }

            await Task.Delay(1000, ct);
        }
        return "";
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

    private static int PickFreePort(int preferred, int avoid = -1)
    {
        if (preferred != avoid && IsPortAvailable(preferred))
            return preferred;
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port == avoid ? PickFreePort(preferred + 2, avoid) : port;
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

    private static void BackupRegistryOnce()
    {
        lock (Sync)
        {
            if (_hasRegBackup) return;
            using (var pk = Registry.CurrentUser.OpenSubKey(PsiphonRegPath, false))
            {
                _origSkipProxy = pk?.GetValue("SkipProxySettings");
                _origSkipAuto = pk?.GetValue("SkipAutoConnect");
                _origSkipBrowser = pk?.GetValue("SkipBrowser");
                _origUiPlacement = pk?.GetValue("UIWindowPlacement");
                _origHttpPort = pk?.GetValue("LocalHttpProxyPort");
                _origSocksPort = pk?.GetValue("LocalSocksProxyPort");
                _origParentProxy = pk?.GetValue("SSHParentProxyHost");
            }
            using (var ik = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, false))
            {
                var cur = ik?.GetValue("AutoConfigURL") as string;
                _origAutoConfigUrl = (!string.IsNullOrEmpty(cur) && cur.Contains(PacPathMarker, StringComparison.OrdinalIgnoreCase))
                    ? null
                    : cur;
            }
            _hasRegBackup = true;
        }
    }

    private static void ApplyAutoConfigUrl(string pacUrl)
    {
        using var ik = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, true);
        ik?.SetValue("AutoConfigURL", pacUrl, RegistryValueKind.String);
        lock (Sync) _autoConfigWasOwned = true;
        NotifyWinInet();
    }

    private static void RestoreRegistry()
    {
        object? skipProxy, skipAuto, skipBrowser, uiPlacement, httpPort, socksPort, parentProxy, autoCfg;
        bool hadBackup, ownedAuto;
        lock (Sync)
        {
            hadBackup = _hasRegBackup;
            ownedAuto = _autoConfigWasOwned;
            skipProxy = _origSkipProxy;
            skipAuto = _origSkipAuto;
            skipBrowser = _origSkipBrowser;
            uiPlacement = _origUiPlacement;
            httpPort = _origHttpPort;
            socksPort = _origSocksPort;
            parentProxy = _origParentProxy;
            autoCfg = _origAutoConfigUrl;
            _hasRegBackup = false;
            _autoConfigWasOwned = false;
        }

        if (hadBackup)
        {
            try
            {
                using var pk = Registry.CurrentUser.OpenSubKey(PsiphonRegPath, true);
                if (pk != null)
                {
                    RestoreValue(pk, "SkipProxySettings", skipProxy, RegistryValueKind.DWord);
                    RestoreValue(pk, "SkipAutoConnect", skipAuto, RegistryValueKind.DWord);
                    RestoreValue(pk, "SkipBrowser", skipBrowser, RegistryValueKind.DWord);
                    RestoreValue(pk, "UIWindowPlacement", uiPlacement, RegistryValueKind.String);
                    RestoreValue(pk, "LocalHttpProxyPort", httpPort, RegistryValueKind.DWord);
                    RestoreValue(pk, "LocalSocksProxyPort", socksPort, RegistryValueKind.DWord);
                    RestoreValue(pk, "SSHParentProxyHost", parentProxy, RegistryValueKind.String);
                }
            }
            catch { }
        }

        if (ownedAuto)
        {
            try
            {
                using var ik = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, true);
                if (ik != null)
                {
                    if (autoCfg is string s && !string.IsNullOrEmpty(s))
                        ik.SetValue("AutoConfigURL", s, RegistryValueKind.String);
                    else
                        ik.DeleteValue("AutoConfigURL", false);
                }
            }
            catch { }
            NotifyWinInet();
        }
    }

    private static void RestoreValue(RegistryKey key, string name, object? value, RegistryValueKind kind)
    {
        if (value != null)
            key.SetValue(name, value, kind);
        else
            key.DeleteValue(name, false);
    }
}
