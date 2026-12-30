using System.IO;
using ZapretHub.Models;

namespace ZapretHub.Services;

public static class RescueCascadeService
{
    private static readonly string[] FallbackStrategies =
    {
        "general (EXP).bat",
        "general (ALT13).bat",
        "general (FAKE TLS AUTO ALT2).bat",
        "general (ALT9).bat"
    };

    public static async Task<(bool Changed, string Note)> EnsureGoldenProfileAsync(string zapretDir, IProgress<string>? log = null, CancellationToken ct = default)
    {
        var applied = new List<string>();

        // 1. Safe GameFilter=udp (keeps UDP gaming ports, avoids GameFilter TCP conflicts)
        var gf = ZapretServiceManager.LoadGameFilter(zapretDir);
        if (!gf.Mode.Equals("udp", StringComparison.OrdinalIgnoreCase))
        {
            ZapretServiceManager.SaveGameFilter(zapretDir, "udp",
                gf.Tcp == "1024-65535" ? "1024-1539,1542-1559,1592-3388,3390-5431,5433-65535" : gf.Tcp,
                gf.Udp == "1024-65535" ? "1024-1539,1542-1559,1592-3388,3390-5431,5433-65535" : gf.Udp);
            applied.Add("GameFilter=udp");
        }

        // 2. Domain-only IPSet=none (eliminates rotating Akamai/Azure/Bungie conflicts; backup stays intact)
        var (ipMode, _) = ListsService.GetIpsetStatus(zapretDir);
        if (ipMode != "none")
        {
            try
            {
                ListsService.SetIpsetMode(zapretDir, "none");
                applied.Add("IPSet=none");
            }
            catch { }
        }

        // 3. Essential streaming & gaming domains + clean Bungie/Marathon exclusions
        string[] coreGeneral = { "kick.com", "live-video.net", "marathonthegame.com", "bungie.net", "bungie.org", "wbgames.com", "wbplay.com", "wbagora.com", "back4blood.com", "turtlerockstudios.com", "epicgames.dev", "eac-cdn.com", "easyanticheat.net", "vivox.com", "roblox.com", "rbxcdn.com", "rblx.co", "rbxinfra.net", "ea.com", "battlefield.com", "electronicarts.com", "discord.com", "discord.gg", "discordapp.com", "discord.media" };
        foreach (var d in coreGeneral)
        {
            try { ListsService.AddDomainToGeneralUser(zapretDir, d); } catch { }
        }
        string[] coreExclude = { "deadorbit.net", "gravityshavings.net", "digicert.com" };
        foreach (var d in coreExclude)
        {
            try { ListsService.AddDomainToExcludeUser(zapretDir, d); } catch { }
        }
        string[] coreExcludeCidrs = { "2.17.251.0/24", "23.216.134.0/24", "96.16.49.0/24", "150.171.109.0/24", "205.234.118.0/24" };
        foreach (var c in coreExcludeCidrs)
        {
            try { ListsService.AddCidrToIpsetExcludeUser(zapretDir, c); } catch { }
        }
        ListsService.FixHostlistOverlaps(zapretDir);

        // 4. Encrypted Xbox-DNS DoH (bypasses ISP UDP/53 hijacking, Marathon tapir, Twitch usher & Kick API geo-blocks)
        if (ZapretServiceManager.IsAdministrator())
        {
            try
            {
                var dns = await DnsGuardService.CheckDnsHealthAsync(ct);
                if (dns.NeedsXboxDohFix)
                {
                    log?.Report("Включаю защищённый DNS (Xbox-DNS DoH)...");
                    var (ok, _) = await DnsGuardService.EnableXboxDohAsync(ct: ct);
                    if (ok) applied.Add("Xbox-DNS DoH");
                }
            }
            catch { }
        }

        return applied.Count > 0
            ? (true, string.Join(", ", applied))
            : (false, "оптимальный профиль уже активен");
    }

    public static async Task<(bool Recovered, string Summary)> RunCascadeAsync(
        HubSettings settings,
        TorService torService,
        bool allowIpsetAny,
        bool allowWarpFallback,
        bool allowTorFallback,
        string torTransport,
        string customBridges,
        IProgress<string> log,
        CancellationToken ct = default)
    {
        var dir = settings.ZapretDir;
        var isAdmin = ZapretServiceManager.IsAdministrator();

        // Step 1: baseline probe BEFORE modifying the user's current working strategy
        log.Report("[1/6] Проверяю текущую доступность видео, стримов, игр и сайтов...");
        var initialProbe = await DiagnosticsService.RunLiveProbesAsync(dir, ct);
        var bestOk = initialProbe.Count(r => r.IsOk);
        var total = initialProbe.Count;
        var minHealthy = Math.Max(1, (int)Math.Ceiling(total * 0.85));
        log.Report($"      Текущий результат: {bestOk}/{total} OK.");

        var st = ZapretServiceManager.GetStatus(dir);
        var bestStrategy = st.StrategyName;
        var alreadyRunning = st.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase);

        if (alreadyRunning && bestOk >= minHealthy)
            return (true, $"Соединение уже работает стабильно ({bestOk}/{total} OK, стратегия: {bestStrategy}).");

        // Step 2: apply proven Golden Profile (IPSet=none + GameFilter=udp + Xbox-DNS DoH + streaming/game lists)
        log.Report("[2/6] Применяю оптимальный профиль (IPSet=none + GameFilter=udp + Xbox-DNS DoH)...");
        var (profileChanged, profileNote) = await EnsureGoldenProfileAsync(dir, log, ct);
        log.Report($"      Профиль: {profileNote}.");
        var testedStrategies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (isAdmin)
        {
            var expBat = Path.Combine(dir, "general (EXP).bat");
            if (File.Exists(expBat))
            {
                await ZapretServiceManager.InstallOrReinstallServiceAsync(dir, expBat);
                await Task.Delay(700, ct);
                testedStrategies.Add("general (EXP).bat");
                var afterGolden = await DiagnosticsService.RunLiveProbesAsync(dir, ct);
                var gOk = afterGolden.Count(r => r.IsOk);
                log.Report($"      После оптимального профиля (general (EXP)): {gOk}/{total} OK.");
                if (gOk >= bestOk)
                {
                    bestOk = gOk;
                    bestStrategy = "general (EXP)";
                }
                if (bestOk >= minHealthy)
                    return (true, $"Восстановлено оптимальным профилем ({bestOk}/{total} OK): {profileNote}.");
            }
        }
        else if (profileChanged)
        {
            log.Report("      Без прав администратора служба zapret2 не перезапускалась.");
        }

        // Step 3: try fallback zapret2 strategies (skipping already-tested ones)
        if (isAdmin)
        {
            log.Report("[3/6] Пробую резервные стратегии zapret2...");
            await VpnHybridService.WarpDisconnectAsync();

            foreach (var batName in FallbackStrategies)
            {
                ct.ThrowIfCancellationRequested();
                if (!testedStrategies.Add(batName)) continue;
                var batPath = Path.Combine(dir, batName);
                if (!File.Exists(batPath)) continue;

                var label = Path.GetFileNameWithoutExtension(batName);
                log.Report($"      Пробую стратегию: {label}...");
                await ZapretServiceManager.InstallOrReinstallServiceAsync(dir, batPath);
                await Task.Delay(700, ct);

                var res = await DiagnosticsService.RunLiveProbesAsync(dir, ct);
                var ok = res.Count(r => r.IsOk);
                log.Report($"      {label}: {ok}/{total} OK");
                if (ok > bestOk)
                {
                    bestOk = ok;
                    bestStrategy = label;
                }
                if (bestOk >= minHealthy)
                    return (true, $"Восстановлено стратегией {bestStrategy} ({bestOk}/{total} OK).");
            }

            // Ensure best strategy stays installed
            var finalStrat = (string.IsNullOrWhiteSpace(bestStrategy) || bestStrategy == "—") ? "general (EXP)" : bestStrategy;
            var bestBat = Path.Combine(dir, finalStrat + ".bat");
            if (File.Exists(bestBat))
                await ZapretServiceManager.InstallOrReinstallServiceAsync(dir, bestBat);
        }
        else
        {
            log.Report("[3/6] Пропуск перебора стратегий — нет прав администратора.");
        }

        // Step 4: try IPSet any
        var prevMode = ListsService.GetIpsetStatus(dir).Mode;
        if (allowIpsetAny && isAdmin && prevMode != "any" && prevMode != "missing")
        {
            log.Report("[4/6] Переключаю IPSet Filter в режим any для максимального охвата IP...");
            try
            {
                ListsService.SetIpsetMode(dir, "any");
                var bestBat = Path.Combine(dir, (string.IsNullOrWhiteSpace(bestStrategy) || bestStrategy == "—" ? "general (EXP)" : bestStrategy) + ".bat");
                if (File.Exists(bestBat))
                    await ZapretServiceManager.InstallOrReinstallServiceAsync(dir, bestBat);
                await Task.Delay(600, ct);

                var res = await DiagnosticsService.RunLiveProbesAsync(dir, ct);
                var ok = res.Count(r => r.IsOk);
                log.Report($"      IPSet any: {ok}/{total} OK");
                if (ok > bestOk)
                {
                    bestOk = ok;
                    if (bestOk >= minHealthy)
                        return (true, $"Восстановлено: {bestStrategy} + IPSet any ({bestOk}/{total} OK).");
                }
                else
                {
                    log.Report($"      IPSet any не улучшил результат — возвращаю режим {prevMode}.");
                    ListsService.SetIpsetMode(dir, prevMode);
                    if (File.Exists(bestBat))
                        await ZapretServiceManager.InstallOrReinstallServiceAsync(dir, bestBat);
                }
            }
            catch (Exception ex)
            {
                log.Report($"      Ошибка IPSet any: {ex.Message}");
            }
        }
        else
        {
            log.Report("[4/6] Шаг IPSet any пропущен.");
        }

        // Step 5: Cloudflare WARP Proxy (coexists with zapret2, MASQUE h2-only) -> fallback to full WARP
        if (allowWarpFallback)
        {
            log.Report($"[5/6] Пробую Cloudflare WARP в режиме proxy (127.0.0.1:{settings.WarpProxyPort}, MASQUE h2-only) совместно с zapret2...");
            await VpnHybridService.StartWarpProxyCoexistAsync(settings.WarpProxyPort, "MASQUE", "h2-only");
            await Task.Delay(2500, ct);
            var warpProxyStatus = await VpnHybridService.GetWarpStatusAsync();
            log.Report($"      WARP Proxy: {warpProxyStatus}");
            if (warpProxyStatus.Equals("Connected", StringComparison.OrdinalIgnoreCase))
            {
                return (true, $"Активирован совместный режим zapret2 + WARP SOCKS5 (127.0.0.1:{settings.WarpProxyPort}, MASQUE/h2-only). Игры идут напрямую через zapret2.");
            }
            if (isAdmin)
            {
                log.Report("      WARP Proxy не подключился — пробую полный WARP (останавливаю zapret2)...");
                await ZapretServiceManager.StopServiceAsync();
                await VpnHybridService.SetWarpModeAsync("warp");
                var warpMsg = await VpnHybridService.WarpConnectAsync();
                await Task.Delay(2500, ct);
                var warpStatus = await VpnHybridService.GetWarpStatusAsync();
                log.Report($"      WARP Full: {warpStatus} ({warpMsg})");
                if (warpStatus.Equals("Connected", StringComparison.OrdinalIgnoreCase))
                {
                    var res = await DiagnosticsService.RunLiveProbesAsync(dir, ct);
                    var ok = res.Count(r => r.IsOk);
                    log.Report($"      Через WARP Full: {ok}/{total} OK");
                    if (ok > bestOk)
                        return (true, $"Переключено на Cloudflare WARP ({ok}/{total} OK).");
                    await VpnHybridService.WarpDisconnectAsync();
                }
                // Restore best zapret2 strategy when WARP Full didn't help
                var restoreBat = Path.Combine(dir, (string.IsNullOrWhiteSpace(bestStrategy) || bestStrategy == "—" ? "general (EXP)" : bestStrategy) + ".bat");
                if (File.Exists(restoreBat))
                    await ZapretServiceManager.InstallOrReinstallServiceAsync(dir, restoreBat);
            }
        }
        else
        {
            log.Report("[5/6] Шаг Cloudflare WARP пропущен.");
        }

        // Step 6: Tor (Snowflake / obfs4) fallback
        if (allowTorFallback && !string.IsNullOrEmpty(TorService.FindTorExe()))
        {
            log.Report($"[6/6] Запускаю встроенный Tor ({torTransport}) как аварийный канал...");
            try
            {
                var msg = torService.Start(torTransport, settings.TorSocksPort, settings.TorHttpPort, customBridges, settings.TorSetSystemProxy);
                log.Report($"      {msg}");
                log.Report("      Ожидайте Bootstrap 100% во вкладке «Спасение» (может занять 20–90 сек на Snowflake).");
                return (true, $"Активирован аварийный Tor ({torTransport}): SOCKS5 127.0.0.1:{settings.TorSocksPort}, HTTP 127.0.0.1:{settings.TorHttpPort}.");
            }
            catch (Exception ex)
            {
                log.Report($"      Ошибка запуска Tor: {ex.Message}");
            }
        }
        else
        {
            log.Report("[6/6] Шаг Tor пропущен (выключен или tor.exe не найден).");
        }

        return (false, $"Частичное восстановление: {bestOk}/{total} OK (стратегия: {bestStrategy}). Для жёстких IP-банов включите Tor (Snowflake/obfs4), Psiphon или собственный VLESS.");
    }
}
