using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace ZapretHub.Services;

/// <summary>
/// Smart Geo-Bypass Split-PAC + On-Demand Loopback Router:
/// - On ZapretHub startup (allowGuiPsiphon=false), starts silently over embedded usque HTTP/2
///   (zero Psiphon window, zero browser popup) with an in-process loopback HTTP/CONNECT router.
/// - The instant the browser opens Kick (kick.com/web.kick.com/api.kick.com/player.kick.com —
///   needed for slots/casino geo-bypass) or Miro/OpenAI/DeepL/Notion, the router automatically
///   promotes to hidden usque->psiphon3.exe (non-RU egress, zero Psiphon window!).
/// - Heavy video streams (stream.kick.com 1080p60, *.live-video.net, googlevideo.com), games,
///   YouTube 4K, Twitch, Discord, banking, and .ru/.su/.рф sites stay DIRECT at full ISP speed.
/// </summary>
public static class KickGeoBypassService
{
    private const string PsiphonRegPath = @"Software\Psiphon3";
    private const string InternetSettingsRegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string PacPathMarker = "/zaprethub.pac";

    private static readonly HashSet<string> ExactOnlyKickHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "kick.com", "www.kick.com", "web.kick.com", "api.kick.com", "player.kick.com"
    };

    private static readonly HashSet<string> AutoPromoteNonRuHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "kick.com", "www.kick.com", "web.kick.com", "api.kick.com", "player.kick.com",
        "miro.com", "mirostatic.com", "realtimeboard.com",
        "openai.com", "chatgpt.com", "oaistatic.com", "oaiusercontent.com", "sora.com",
        "deepl.com", "notion.so", "notion.site",
        "netflix.com", "instagram.com", "cdninstagram.com", "threads.net",
        "facebook.com", "fbcdn.net", "patreon.com"
    };

    private const int SW_HIDE = 0;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;

    private static readonly SemaphoreSlim LifecycleGate = new(1, 1);
    private static readonly object Sync = new();
    private static Process? _proc;
    private static TcpListener? _pacListener;
    private static TcpListener? _routerListener;
    private static CancellationTokenSource? _pacCts;
    private static CancellationTokenSource? _routerCts;
    private static CancellationTokenSource? _hideCts;
    private static Task? _pacTask;
    private static Task? _routerTask;
    private static int _httpPort;       // Upstream Psiphon/Core HTTP port (0 when silent-WARP only)
    private static int _socksPort;      // Upstream Psiphon/Core SOCKS5 port (0 when silent-WARP only)
    private static int _warpPort;       // Upstream silent usque/WARP HTTP port
    private static int _routerPort;     // Our in-process loopback HTTP/CONNECT router port
    private static int _pacPort;
    private static volatile byte[] _pacScriptBytes = Array.Empty<byte>();
    private static string[] _activeDomains = Array.Empty<string>();
    private static bool _autoPromoteOnKick = true;
    private static string _customPsiphonPath = "";
    private static bool _chainViaWarp = true;
    private static int _configuredWarpPort = 40000;
    private static string _egressRegion = "";
    private static bool _ownsUsque;
    private static bool _hasRegBackup;
    private static object? _origSkipProxy;
    private static object? _origSkipAuto;
    private static object? _origSkipBrowser;
    private static object? _origUiPlacement;
    private static object? _origHttpPort;
    private static object? _origSocksPort;
    private static object? _origParentProxy;
    private static object? _origEgressRegion;
    private static object? _origAutoConfigUrl;
    private static bool _autoConfigWasOwned;
    private static bool _usedWarpChain;
    private static string _warpChainKind = "";
    private static string _egressLocation = "";
    private static string _pacUrl = "";
    private static string _lastStatus = "Остановлен";
    private static Task<bool>? _promoteTask;

    public static bool IsRunning
    {
        get
        {
            var hasProc = false;
            var hasPac = false;
            string loc;
            lock (Sync)
            {
                hasPac = _pacListener != null;
                loc = _egressLocation;
                try { hasProc = _proc is { HasExited: false }; } catch { }
            }
            if (!hasPac) return false;
            if (hasProc || PsiphonCoreService.IsRunning) return true;
            return loc == "WARP" && (_ownsUsque ? UsqueService.IsRunning : _warpPort > 0);
        }
    }

    public static bool HasNonRuEgress
    {
        get
        {
            string loc;
            lock (Sync) loc = _egressLocation;
            return !string.IsNullOrEmpty(loc) && !loc.Equals("WARP", StringComparison.OrdinalIgnoreCase) && !loc.Equals("RU", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static string EgressLocation { get { lock (Sync) return _egressLocation; } }
    public static int HttpPort { get { lock (Sync) return _routerPort > 0 ? _routerPort : _httpPort; } }
    public static int SocksPort { get { lock (Sync) return _socksPort; } }
    public static bool UsedWarpChain { get { lock (Sync) return _usedWarpChain; } }
    public static string PacUrl { get { lock (Sync) return _pacUrl; } }
    public static string LastStatus { get { lock (Sync) return _lastStatus; } }
    public static event Action<string>? StatusChanged;

    public static string ExtensionDir => Path.Combine(ConfigService.AppBaseDir, "extensions", "kick-bypass");

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static long GetExStyle(IntPtr hWnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, GWL_EXSTYLE).ToInt64() : GetWindowLong32(hWnd, GWL_EXSTYLE);

    private static void SetExStyle(IntPtr hWnd, long style)
    {
        if (IntPtr.Size == 8) SetWindowLongPtr64(hWnd, GWL_EXSTYLE, new IntPtr(style));
        else SetWindowLong32(hWnd, GWL_EXSTYLE, unchecked((int)style));
    }

    public static CancellationTokenSource StartHideWindowLoop(uint targetPid)
    {
        var cts = new CancellationTokenSource();
        _ = Task.Run(() => HideProcessWindowsLoopAsync(targetPid, cts));
        return cts;
    }

    private const string RecoveryKey = @"Software\ZapretHub\Recovery";
    private const string PreviousPac = "PreviousAutoConfigURL";

    private static bool IsOurPac(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" &&
        uri.AbsolutePath.Equals(PacPathMarker, StringComparison.OrdinalIgnoreCase);

    public static void CleanupStalePacOnStartup()
    {
        try
        {
            using var inet = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, true);
            if (inet == null) return;
            using var journal = Registry.CurrentUser.OpenSubKey(RecoveryKey, true);
            if (IsOurPac(inet.GetValue("AutoConfigURL") as string))
            {
                var previous = journal?.GetValue(PreviousPac) as string;
                RestoreValue(inet, "AutoConfigURL", string.IsNullOrEmpty(previous) ? null : previous, RegistryValueKind.String);
                inet.Flush();
                WinInetHelper.NotifySettingsChanged();
            }
            journal?.DeleteValue(PreviousPac, false);
        }
        catch (Exception ex) { Trace.TraceWarning("PAC recovery failed: {0}", ex.GetType().Name); }
    }

    public static string[] NormalizeDomains(IEnumerable<string>? domains) =>
        NetworkHelpers.NormalizeDomains(domains, excludeRussian: true);

    public static string BuildPacScript(IEnumerable<string> domains, int httpPort, int socksPort)
    {
        var clean = NormalizeDomains(domains);
        var exact = clean.Where(d => ExactOnlyKickHosts.Contains(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var suffixes = clean.Where(d => !ExactOnlyKickHosts.Contains(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var sb = new StringBuilder();
        sb.AppendLine("function FindProxyForURL(url, host) {");
        sb.AppendLine("  host = (host || \"\").toLowerCase().replace(/\\.+$/, \"\");");
        sb.AppendLine("  if (isPlainHostName(host) || host === \"localhost\" || host === \"127.0.0.1\" || host === \"::1\") return \"DIRECT\";");
        sb.AppendLine("  if (dnsDomainIs(host, \".ru\") || dnsDomainIs(host, \".su\") || dnsDomainIs(host, \".xn--p1ai\") || dnsDomainIs(host, \".рф\") || host === \"stream.kick.com\" || host === \"files.kick.com\" || host === \"assets.kick.com\" || host === \"static.kick.com\" || dnsDomainIs(host, \".live-video.net\")) return \"DIRECT\";");
        sb.AppendLine(socksPort > 0
            ? $"  var p = \"PROXY 127.0.0.1:{httpPort}; SOCKS5 127.0.0.1:{socksPort}; DIRECT\";"
            : $"  var p = \"PROXY 127.0.0.1:{httpPort}; DIRECT\";");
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
        var clean = NormalizeDomains(domains);
        if (clean.Length == 0) clean = ExactOnlyKickHosts.ToArray();

        string? newPacUrl = null;
        lock (Sync)
        {
            if (_pacListener == null || (_routerPort <= 0 && _httpPort <= 0)) return;
            _activeDomains = clean;
            var targetPort = _routerPort > 0 ? _routerPort : _httpPort;
            var fallbackSocks = _routerPort > 0 ? 0 : _socksPort;
            _pacScriptBytes = Encoding.UTF8.GetBytes(BuildPacScript(clean, targetPort, fallbackSocks));
            newPacUrl = $"http://127.0.0.1:{_pacPort}{PacPathMarker}?t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            _pacUrl = newPacUrl;
        }
        if (!string.IsNullOrEmpty(newPacUrl))
            ApplyAutoConfigUrl(newPacUrl);
    }

    public static async Task<(bool Ok, string Message)> StartAsync(
        string customPsiphonPath,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        IEnumerable<string>? geoDomains = null,
        bool chainViaWarpProxy = true,
        int warpProxyPort = 40000,
        bool allowGuiPsiphon = true,
        bool autoPromoteOnKick = true,
        string egressRegion = "")
    {
        await LifecycleGate.WaitAsync(ct);
        try
        {
            if (IsRunning && HasNonRuEgress)
            {
                if (geoDomains != null) UpdateDomainsLive(geoDomains);
                return (true, LastStatus);
            }

            if (IsRunning && !allowGuiPsiphon)
            {
                if (geoDomains != null) UpdateDomainsLive(geoDomains);
                return (true, LastStatus);
            }

            var useHeadlessCore = PsiphonCoreService.IsConfigured;
            var exe = (useHeadlessCore || !allowGuiPsiphon) ? "" : PsiphonService.FindPsiphonExe(customPsiphonPath);
            if (!useHeadlessCore && allowGuiPsiphon && string.IsNullOrEmpty(exe))
            {
                SetStatus("psiphon3.exe не найден");
                return (false, "Не найден ни headless psiphon-tunnel-core + data\\psiphon.config, ни встроенный core\\psiphon3.exe.");
            }

            var domainList = NormalizeDomains(geoDomains);
            if (domainList.Length == 0)
                domainList = ExactOnlyKickHosts.ToArray();

            lock (Sync)
            {
                _activeDomains = domainList;
                _autoPromoteOnKick = autoPromoteOnKick;
                _customPsiphonPath = customPsiphonPath;
                _chainViaWarp = chainViaWarpProxy;
                _configuredWarpPort = warpProxyPort;
                _egressRegion = (egressRegion ?? "").Trim().ToUpperInvariant();
            }

            // If we already have a silent router running and caller wants promotion to non-RU Psiphon,
            // keep the router and PAC alive so browser tabs never break!
            if (allowGuiPsiphon && IsRunning && !HasNonRuEgress)
            {
                var okProm = await StartNonRuBackendLockedAsync(customPsiphonPath, chainViaWarpProxy, warpProxyPort, _egressRegion, domainList, progress, ct);
                return okProm
                    ? (true, LastStatus)
                    : (false, LastStatus);
            }

            await StopCoreAsync();
            PsiphonService.Stop();
            await Task.Delay(150, ct);

            BackupRegistryOnce();

            // Resolve/start optional WARP HTTP/2 loopback proxy (verified with warp=on).
            var (parentProxy, warpPort, warpKind, ownsUsque) = await EnsureWarpParentAsync(chainViaWarpProxy, warpProxyPort, progress, ct);
            lock (Sync)
            {
                _warpPort = warpPort;
                _ownsUsque = ownsUsque;
                _usedWarpChain = warpPort > 0;
                _warpChainKind = warpKind;
            }

            // Always start our lightweight loopback router so Kick/geo-hosts can auto-promote seamlessly without changing PAC.
            var routerPort = NetworkHelpers.PickFreePort(18080);
            StartRouterServer(routerPort);
            StartPacServer(domainList, routerPort, 0);
            ApplyAutoConfigUrl(PacUrl);

            if (useHeadlessCore || allowGuiPsiphon)
            {
                var okBackend = await StartNonRuBackendLockedAsync(customPsiphonPath, chainViaWarpProxy, warpProxyPort, _egressRegion, domainList, progress, ct);
                if (okBackend) return (true, LastStatus);
                if (allowGuiPsiphon)
                {
                    await StopCoreAsync();
                    return (false, LastStatus);
                }
                // Silent mode: fall through to WARP HTTP/2 router below!
            }

            if (warpPort > 0)
            {
                lock (Sync)
                {
                    _egressLocation = "WARP";
                    _httpPort = 0;
                    _socksPort = 0;
                }
                var promoteNote = autoPromoteOnKick ? " • авто-обход при открытии Kick" : "";
                SetStatus($"Активен (WARP HTTP/2 • {domainList.Length} доменов{promoteNote})");
                progress?.Report("Geo-Bypass активен (тихий режим, без браузера)");
                return (true, LastStatus);
            }

            await StopCoreAsync();
            SetStatus("Тихий Geo-Bypass недоступен (usque/WARP не подключился)");
            return (false, LastStatus);
        }
        catch (OperationCanceledException)
        {
            await StopCoreAsync();
            return (false, "Отменено.");
        }
        catch (Exception ex)
        {
            await StopCoreAsync();
            SetStatus($"Ошибка Geo-Bypass: {ex.Message}");
            return (false, LastStatus);
        }
        finally
        {
            LifecycleGate.Release();
        }
    }

    public static async Task<bool> PromoteToPsiphonAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        Task<bool> activeTask;
        lock (Sync)
        {
            if (HasNonRuEgress && IsRunning) return true;
            if (_promoteTask is { IsCompleted: false })
            {
                activeTask = _promoteTask;
            }
            else
            {
                _promoteTask = PromoteCoreAsync(progress, ct);
                activeTask = _promoteTask;
            }
        }
        return await activeTask;
    }

    private static async Task<bool> PromoteCoreAsync(IProgress<string>? progress, CancellationToken ct)
    {
        await LifecycleGate.WaitAsync(ct);
        try
        {
            if (HasNonRuEgress && IsRunning) return true;
            string customPath, region;
            bool chainWarp;
            int warpCfgPort;
            string[] domains;
            lock (Sync)
            {
                if (_pacListener == null) return false;
                customPath = _customPsiphonPath;
                chainWarp = _chainViaWarp;
                warpCfgPort = _configuredWarpPort;
                region = _egressRegion;
                domains = _activeDomains;
            }
            return await StartNonRuBackendLockedAsync(customPath, chainWarp, warpCfgPort, region, domains, progress, ct);
        }
        catch { return false; }
        finally { LifecycleGate.Release(); }
    }

    private static async Task<(string ParentProxy, int Port, string Kind, bool OwnsUsque)> EnsureWarpParentAsync(
        bool chainViaWarpProxy,
        int warpProxyPort,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (!chainViaWarpProxy || warpProxyPort is < 1024 or > 65535)
            return ("", 0, "", false);

        if (await VerifyWarpTraceAsync(warpProxyPort, 2500, ct))
            return ($"127.0.0.1:{warpProxyPort}", warpProxyPort, "WARP→Psiphon", false);

        if (!string.IsNullOrEmpty(UsqueService.FindUsqueExe()))
        {
            var (usqueOk, usquePort, usqueMsg) = await UsqueService.StartAsync(warpProxyPort, progress, ct);
            if (usqueOk && usquePort > 0)
                return ($"127.0.0.1:{usquePort}", usquePort, "usque→Psiphon", true);
            progress?.Report($"Встроенный WARP (usque) недоступен ({usqueMsg}), пробую резерв...");
        }

        var warpStatus = await VpnHybridService.GetWarpStatusAsync(ct);
        if (warpStatus.Equals("Disconnected", StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report("Поднимаю WARP Proxy (MASQUE h2) для быстрого старта...");
            await VpnHybridService.StartWarpProxyCoexistAsync(warpProxyPort, "MASQUE", "h2-only", ct);
            for (int w = 0; w < 6; w++)
            {
                if (await VerifyWarpTraceAsync(warpProxyPort, 1500, ct))
                    return ($"127.0.0.1:{warpProxyPort}", warpProxyPort, "WARP→Psiphon", false);
                await Task.Delay(500, ct);
            }
        }
        return ("", 0, "", false);
    }

    private static async Task<bool> StartNonRuBackendLockedAsync(
        string customPsiphonPath,
        bool chainViaWarpProxy,
        int warpProxyPort,
        string egressRegion,
        string[] domainList,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        int currentWarpPort;
        string warpKind;
        lock (Sync)
        {
            currentWarpPort = _warpPort;
            warpKind = _warpChainKind;
        }
        var parentProxy = currentWarpPort > 0 ? $"127.0.0.1:{currentWarpPort}" : "";
        if (string.IsNullOrEmpty(parentProxy) && chainViaWarpProxy)
        {
            var (pp, wp, wk, ow) = await EnsureWarpParentAsync(true, warpProxyPort, progress, ct);
            parentProxy = pp;
            warpKind = wk;
            lock (Sync)
            {
                _warpPort = wp;
                _ownsUsque = _ownsUsque || ow;
                _usedWarpChain = wp > 0;
                _warpChainKind = wk;
            }
        }

        var httpPort = NetworkHelpers.PickFreePort(18081, _routerPort);
        var socksPort = NetworkHelpers.PickFreePort(18082, httpPort);
        var usedHeadless = false;
        string loc = "";
        string modeNote = !string.IsNullOrEmpty(warpKind) ? warpKind : "Psiphon";

        // 1. Headless psiphon-tunnel-core (BYOC: binary + data\psiphon.config — zero GUI, zero browser!)
        if (PsiphonCoreService.IsConfigured)
        {
            var upstreamUrl = string.IsNullOrEmpty(parentProxy) ? "" : $"http://{parentProxy}";
            var coreMode = !string.IsNullOrEmpty(warpKind) ? warpKind.Replace("Psiphon", "Core") : "psiphon-core";
            SetStatus($"Запуск {coreMode} (headless)...");
            var (coreOk, coreMsg) = await PsiphonCoreService.StartAsync(httpPort, socksPort, upstreamUrl, progress, ct);
            if (coreOk)
            {
                usedHeadless = true;
                modeNote = coreMode;
                loc = await WaitForNonRuEgressAsync(httpPort, null, progress, modeNote, ct);
            }
            else
            {
                progress?.Report($"Headless psiphon-tunnel-core не запустился ({coreMsg}), пробую скрытый psiphon3.exe...");
            }
        }

        // 2. Official signed psiphon3.exe with GUI completely hidden (0 visible window).
        if (!usedHeadless)
        {
            var exe = PsiphonService.FindPsiphonExe(customPsiphonPath);
            if (string.IsNullOrEmpty(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                SetStatus("psiphon3.exe не найден");
                return false;
            }

            using (var key = Registry.CurrentUser.CreateSubKey(PsiphonRegPath))
            {
                key.SetValue("SkipProxySettings", 1, RegistryValueKind.DWord);
                key.SetValue("SkipAutoConnect", 0, RegistryValueKind.DWord);
                key.SetValue("SkipBrowser", 1, RegistryValueKind.DWord);
                key.SetValue("LocalHttpProxyPort", httpPort, RegistryValueKind.DWord);
                key.SetValue("LocalSocksProxyPort", socksPort, RegistryValueKind.DWord);
                key.SetValue("SSHParentProxyHost", parentProxy, RegistryValueKind.String);
                key.SetValue("EgressRegion", egressRegion, RegistryValueKind.String);
                key.SetValue("UIWindowPlacement", "{\"rcNormalPosition.bottom\":600,\"rcNormalPosition.left\":100,\"rcNormalPosition.right\":600,\"rcNormalPosition.top\":100,\"showCmd\":2}", RegistryValueKind.String);
            }

            modeNote = !string.IsNullOrEmpty(warpKind) ? warpKind : "Psiphon";
            SetStatus($"Запуск {modeNote} для гео-сайтов (скрыто)...");
            progress?.Report(LastStatus);

            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Minimized
            };
            var proc = Process.Start(psi);
            if (proc == null)
            {
                SetStatus("Не удалось запустить psiphon3.exe");
                return false;
            }

            proc.Exited += (_, _) =>
            {
                bool shouldCleanup;
                lock (Sync)
                {
                    shouldCleanup = ReferenceEquals(_proc, proc);
                    if (shouldCleanup)
                    {
                        _proc = null;
                        _httpPort = 0;
                        _socksPort = 0;
                        if (_warpPort > 0) _egressLocation = "WARP";
                    }
                }
                try { proc.Dispose(); } catch { }
                if (shouldCleanup && _warpPort <= 0) _ = Task.Run(Stop);
            };
            proc.EnableRaisingEvents = true;
            if (proc.HasExited)
            {
                try { proc.Dispose(); } catch { }
                SetStatus("psiphon3.exe завершился сразу после запуска");
                return false;
            }

            var hideCts = StartHideWindowLoop((uint)proc.Id);
            lock (Sync)
            {
                _proc = proc;
                _hideCts = hideCts;
            }

            loc = await WaitForNonRuEgressAsync(httpPort, proc, progress, modeNote, ct);
            if (string.IsNullOrEmpty(loc))
            {
                CancelHideLoop();
                lock (Sync)
                {
                    var old = _proc;
                    _proc = null;
                    FileIo.KillAndDispose(ref old, 1500);
                }
                SetStatus($"{modeNote} не успел подключиться");
                return false;
            }
        }

        if (string.IsNullOrEmpty(loc))
        {
            PsiphonCoreService.Stop();
            SetStatus($"{modeNote} не успел подключиться");
            return false;
        }

        lock (Sync)
        {
            _httpPort = httpPort;
            _socksPort = socksPort;
            _egressLocation = loc;
        }

        SetStatus($"Активен ({loc}, {modeNote} • {domainList.Length} доменов • игры/видео напрямую)");
        progress?.Report($"Geo-Bypass активен ({loc}, {modeNote})");
        return true;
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
        TcpListener? pacListener;
        TcpListener? routerListener;
        CancellationTokenSource? pacCts;
        CancellationTokenSource? routerCts;
        CancellationTokenSource? hideCts;
        Task? pacTask;
        Task? routerTask;
        bool needRestore;
        bool ownsUsque;

        lock (Sync)
        {
            procToKill = _proc;
            _proc = null;
            pacListener = _pacListener;
            _pacListener = null;
            routerListener = _routerListener;
            _routerListener = null;
            pacCts = _pacCts;
            _pacCts = null;
            routerCts = _routerCts;
            _routerCts = null;
            hideCts = _hideCts;
            _hideCts = null;
            pacTask = _pacTask;
            _pacTask = null;
            routerTask = _routerTask;
            _routerTask = null;
            needRestore = _hasRegBackup || _autoConfigWasOwned;
            ownsUsque = _ownsUsque;
            _ownsUsque = false;
            _egressLocation = "";
            _pacUrl = "";
            _httpPort = 0;
            _socksPort = 0;
            _warpPort = 0;
            _routerPort = 0;
            _pacPort = 0;
            _usedWarpChain = false;
            _warpChainKind = "";
            _promoteTask = null;
        }

        try { hideCts?.Cancel(); } catch { }
        try { pacCts?.Cancel(); } catch { }
        try { routerCts?.Cancel(); } catch { }
        try { pacListener?.Stop(); } catch { }
        try { routerListener?.Stop(); } catch { }

        try { if (pacTask != null) pacTask.Wait(1500); } catch { }
        try { if (routerTask != null) routerTask.Wait(1500); } catch { }
        try { pacCts?.Dispose(); } catch { }
        try { routerCts?.Dispose(); } catch { }

        PsiphonCoreService.Stop();
        FileIo.KillAndDispose(ref procToKill, 2000);
        if (needRestore) RestoreRegistry();
        if (ownsUsque) UsqueService.Stop();

        SetStatus("Остановлен");
    }

    private static void CancelHideLoop()
    {
        CancellationTokenSource? cts;
        lock (Sync)
        {
            cts = _hideCts;
            _hideCts = null;
        }
        try { cts?.Cancel(); } catch { }
    }

    private static async Task HideProcessWindowsLoopAsync(uint targetPid, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        EnumWindowsProc callback = (hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == targetPid && IsWindowVisible(hWnd))
            {
                var exStyle = GetExStyle(hWnd);
                if ((exStyle & WS_EX_TOOLWINDOW) == 0 || (exStyle & WS_EX_APPWINDOW) != 0)
                    SetExStyle(hWnd, (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);
                ShowWindow(hWnd, SW_HIDE);
            }
            return true;
        };

        try
        {
            // Aggressive scan for first ~3s (25ms), then gentle watch up to ~60s so no delayed popup ever shows.
            for (int i = 0; i < 300 && !ct.IsCancellationRequested; i++)
            {
                try { EnumWindows(callback, IntPtr.Zero); } catch { }
                var delayMs = i < 100 ? 25 : (i < 180 ? 100 : 500);
                try { await Task.Delay(delayMs, ct); } catch { break; }
            }
        }
        finally
        {
            cts.Dispose();
        }
    }

    private static void StartPacServer(IEnumerable<string> domains, int httpPort, int socksPort)
    {
        _pacScriptBytes = Encoding.UTF8.GetBytes(BuildPacScript(domains, httpPort, socksPort));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var pacPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var pacUrl = $"http://127.0.0.1:{pacPort}{PacPathMarker}?t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

        var cts = new CancellationTokenSource();
        var task = Task.Run(() => ServePacLoopAsync(listener, cts.Token));
        lock (Sync)
        {
            _pacPort = pacPort;
            _pacUrl = pacUrl;
            _pacListener = listener;
            _pacCts = cts;
            _pacTask = task;
        }
    }

    private static async Task ServePacLoopAsync(TcpListener listener, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(16);
        var inFlight = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(ct); }
                catch { break; }

                bool acquired = false;
                try { acquired = await gate.WaitAsync(500, ct); }
                catch { client.Dispose(); break; }

                if (!acquired)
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
                            await using var stream = client.GetStream();
                            var req = await ReadHttpHeaderAsync(stream, 4096, ct);
                            if (req == null || !req.StartsWith("GET ", StringComparison.OrdinalIgnoreCase) ||
                                !req.Contains(PacPathMarker, StringComparison.OrdinalIgnoreCase))
                            {
                                var nf = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                await stream.WriteAsync(nf, ct);
                                return;
                            }

                            var bodyBytes = _pacScriptBytes;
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
                try { await Task.WhenAll(inFlight).WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            }
        }
    }

    private static void StartRouterServer(int routerPort)
    {
        var listener = new TcpListener(IPAddress.Loopback, routerPort);
        listener.Start();
        var cts = new CancellationTokenSource();
        var task = Task.Run(() => ServeRouterLoopAsync(listener, cts.Token));
        lock (Sync)
        {
            _routerPort = routerPort;
            _routerListener = listener;
            _routerCts = cts;
            _routerTask = task;
        }
    }

    private static async Task ServeRouterLoopAsync(TcpListener listener, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(64);
        var inFlight = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(ct); }
                catch { break; }

                bool acquired = false;
                try { acquired = await gate.WaitAsync(500, ct); }
                catch { client.Dispose(); break; }

                if (!acquired)
                {
                    client.Dispose();
                    continue;
                }

                var task = Task.Run(async () =>
                {
                    try
                    {
                        using (client)
                            await HandleRouterClientAsync(client, ct);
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
                try { await Task.WhenAll(inFlight).WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            }
        }
    }

    private static async Task HandleRouterClientAsync(TcpClient client, CancellationToken ct)
    {
        await using var clientStream = client.GetStream();
        var rawHeader = await ReadHttpHeaderAsync(clientStream, 16384, ct);
        if (string.IsNullOrEmpty(rawHeader)) return;

        var firstLineEnd = rawHeader.IndexOf("\r\n", StringComparison.Ordinal);
        var firstLine = firstLineEnd > 0 ? rawHeader[..firstLineEnd] : rawHeader;
        var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return;

        var targetHost = ExtractTargetHost(parts[0], parts[1]);
        bool shouldPromote;
        lock (Sync)
        {
            shouldPromote = _autoPromoteOnKick && !HasNonRuEgress && IsAutoPromoteHost(targetHost);
        }

        if (shouldPromote)
        {
            // Trigger hidden usque->psiphon3.exe automatically when user opens Kick (slots/casino) or geo-locked AI/web!
            try
            {
                using var promCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                promCts.CancelAfter(TimeSpan.FromSeconds(18));
                await PromoteToPsiphonAsync(null, promCts.Token);
            }
            catch { }
        }

        int upstreamPort;
        lock (Sync)
        {
            upstreamPort = _httpPort > 0 ? _httpPort : _warpPort;
        }
        if (upstreamPort <= 0)
        {
            var err = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await clientStream.WriteAsync(err, ct);
            return;
        }

        using var upstream = new TcpClient();
        using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connCts.CancelAfter(TimeSpan.FromSeconds(5));
            await upstream.ConnectAsync(IPAddress.Loopback, upstreamPort, connCts.Token);
        }
        await using var upstreamStream = upstream.GetStream();
        var headerBytes = Encoding.ASCII.GetBytes(rawHeader);
        await upstreamStream.WriteAsync(headerBytes, ct);
        await upstreamStream.FlushAsync(ct);

        var t1 = clientStream.CopyToAsync(upstreamStream, ct);
        var t2 = upstreamStream.CopyToAsync(clientStream, ct);
        await Task.WhenAny(t1, t2);
    }

    private static bool IsAutoPromoteHost(string host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (AutoPromoteNonRuHosts.Contains(host)) return true;
        foreach (var d in AutoPromoteNonRuHosts)
        {
            if (!ExactOnlyKickHosts.Contains(d) && host.EndsWith("." + d, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string ExtractTargetHost(string method, string target)
    {
        if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            var colon = target.LastIndexOf(':');
            return colon > 0 ? target[..colon].Trim('[', ']') : target;
        }
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
            return uri.DnsSafeHost;
        return "";
    }

    private static async Task<string?> ReadHttpHeaderAsync(NetworkStream stream, int maxBytes, CancellationToken ct)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(TimeSpan.FromSeconds(3));
        var buf = new byte[maxBytes];
        int total = 0;
        while (total < maxBytes)
        {
            int n;
            try { n = await stream.ReadAsync(buf.AsMemory(total, maxBytes - total), readCts.Token); }
            catch { return null; }
            if (n <= 0) break;
            total += n;
            if (total >= 4)
            {
                for (int i = Math.Max(3, total - n); i < total; i++)
                {
                    if (buf[i - 3] == '\r' && buf[i - 2] == '\n' && buf[i - 1] == '\r' && buf[i] == '\n')
                        return Encoding.ASCII.GetString(buf, 0, i + 1);
                }
            }
        }
        return total > 0 ? Encoding.ASCII.GetString(buf, 0, total) : null;
    }

    private static async Task<bool> VerifyWarpTraceAsync(int port, int timeoutMs, CancellationToken ct)
    {
        if (!await NetworkHelpers.CanConnectLoopbackAsync(port, 300, ct)) return false;
        try
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = true,
                Proxy = new WebProxy($"http://127.0.0.1:{port}"),
                ConnectTimeout = TimeSpan.FromMilliseconds(timeoutMs)
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs + 1000) };
            var trace = await client.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", ct);
            return trace.Contains("warp=on", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static async Task<string> WaitForNonRuEgressAsync(int httpPort, Process? proc, IProgress<string>? progress, string modeNote, CancellationToken ct)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy($"http://127.0.0.1:{httpPort}"),
            ConnectTimeout = TimeSpan.FromSeconds(4)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        var sw = Stopwatch.StartNew();
        var deadline = TimeSpan.FromSeconds(50);
        int lastReportedSec = -4;

        while (sw.Elapsed < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (proc != null && proc.HasExited) return "";
            if (proc == null && !PsiphonCoreService.IsRunning) return "";

            var sec = (int)sw.Elapsed.TotalSeconds;
            if (sec - lastReportedSec >= 4)
            {
                lastReportedSec = sec;
                progress?.Report($"Подключаю Smart Geo-Bypass ({modeNote}, {sec}с)...");
            }

            if (await NetworkHelpers.CanConnectLoopbackAsync(httpPort, 300, ct))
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

            await Task.Delay(700, ct);
        }
        return "";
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
                _origEgressRegion = pk?.GetValue("EgressRegion");
            }
            using (var ik = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, false))
            {
                var cur = ik?.GetValue("AutoConfigURL") as string;
                var isOurs = !string.IsNullOrEmpty(cur) &&
                             cur.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
                             cur.Contains(PacPathMarker, StringComparison.OrdinalIgnoreCase);
                _origAutoConfigUrl = isOurs ? null : cur;
            }
            _hasRegBackup = true;
        }
    }

    private static void ApplyAutoConfigUrl(string pacUrl)
    {
        using var ik = Registry.CurrentUser.OpenSubKey(InternetSettingsRegPath, true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки прокси.");
        lock (Sync)
        {
            if (!_hasRegBackup) throw new InvalidOperationException("Сеанс прокси завершён.");
            var current = ik.GetValue("AutoConfigURL") as string;
            using var journal = Registry.CurrentUser.CreateSubKey(RecoveryKey);
            if (!IsOurPac(current))
            {
                if (_autoConfigWasOwned) throw new InvalidOperationException("Прокси изменён другой программой.");
                _origAutoConfigUrl = current;
                journal.SetValue(PreviousPac, current ?? "", RegistryValueKind.String);
                journal.Flush();
            }
            else
            {
                _origAutoConfigUrl = journal.GetValue(PreviousPac) is string saved && saved.Length > 0 ? saved : null;
            }
            ik.SetValue("AutoConfigURL", pacUrl, RegistryValueKind.String);
            _autoConfigWasOwned = true;
        }
        WinInetHelper.NotifySettingsChanged();
    }

    private static void RestoreRegistry()
    {
        object? skipProxy, skipAuto, skipBrowser, uiPlacement, httpPort, socksPort, parentProxy, egressRegion, autoCfg;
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
            egressRegion = _origEgressRegion;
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
                    RestoreValue(pk, "EgressRegion", egressRegion, RegistryValueKind.String);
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
                    var cur = ik.GetValue("AutoConfigURL") as string ?? "";
                    if (cur.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
                        cur.Contains(PacPathMarker, StringComparison.OrdinalIgnoreCase))
                    {
                        RestoreValue(ik, "AutoConfigURL", autoCfg, RegistryValueKind.String);
                        ik.Flush();
                        using var journal = Registry.CurrentUser.OpenSubKey(RecoveryKey, true);
                        journal?.DeleteValue(PreviousPac, false);
                        WinInetHelper.NotifySettingsChanged();
                    }
                }
            }
            catch { }
        }
    }

    private static void RestoreValue(RegistryKey key, string name, object? original, RegistryValueKind kind)
    {
        if (original == null) key.DeleteValue(name, false);
        else key.SetValue(name, original, kind);
    }

    private static void SetStatus(string status)
    {
        lock (Sync) _lastStatus = status;
        StatusChanged?.Invoke(status);
    }
}
