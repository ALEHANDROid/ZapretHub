using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ZapretHub.Services;

public sealed class GameSignature
{
    public string Id { get; set; } = "";
    public string DisplayMatch { get; set; } = "";
    public string[] SteamAppIds { get; set; } = Array.Empty<string>();
    public string AntiCheat { get; set; } = "Нет / Неизвестно";
    public string PortsInfo { get; set; } = "GameFilter 1024–65535";
    public string[] Domains { get; set; } = Array.Empty<string>();
    public string[] ExcludeDomains { get; set; } = Array.Empty<string>();
    public string[] ExcludeCidrs { get; set; } = Array.Empty<string>();
    public string[] Cidrs { get; set; } = Array.Empty<string>();
    public string[] ProbeUrls { get; set; } = Array.Empty<string>();
    public (string Host, int Port)[] TcpChecks { get; set; } = Array.Empty<(string, int)>();
    public bool PreferExclude { get; set; }
    public bool IsRussianLocal { get; set; }
    public bool RequiresSmartDns { get; set; }
}

public sealed class DetectedGameRow
{
    public string Launcher { get; set; } = "";
    public string Name { get; set; } = "";
    public string AppId { get; set; } = "";
    public string StatusCode { get; set; } = "PENDING"; // OK, NEEDS_FIX, NEEDS_DNS, NEEDS_VPN, EXCLUDE_OK, GENERIC
    public string StatusText { get; set; } = "Не проверена";
    public string AntiCheat { get; set; } = "—";
    public string CoverageText { get; set; } = "—";
    public string Diagnosis { get; set; } = "";
    public string FixPlan { get; set; } = "";
    public bool NeedsFix { get; set; }
    public bool NeedsDns { get; set; }
    public bool NeedsVpn { get; set; }
    public GameSignature? Signature { get; set; }
    public List<string> FailedTargets { get; set; } = new();
}

public static partial class GameScannerService
{
    private const string DefaultSafePorts = "1024-1539,1542-1559,1592-3388,3390-5431,5433-65535";

    [GeneratedRegex(@"[^a-zA-Zа-яА-Я0-9]")]
    private static partial Regex NonAlphaNumRegex();

    [GeneratedRegex(@"""path""\s+""([^""]+)""")]
    private static partial Regex SteamLibPathRegex();

    [GeneratedRegex(@"""appid""\s+""(\d+)""")]
    private static partial Regex SteamAppIdRegex();

    [GeneratedRegex(@"""name""\s+""([^""]+)""")]
    private static partial Regex SteamNameRegex();

    [GeneratedRegex(@"^(Battlefield|Fortnite|EA app|Epic Games Launcher|Steam|Discord|Battlestate Games Launcher|Escape from Tarkov|Ubisoft Connect|Battle\.net|Lesta Game Center|Valorant|League of Legends|Minecraft|Genshin Impact|Honkai|Wargaming)", RegexOptions.IgnoreCase)]
    private static partial Regex GameUninstallPatternRegex();

    private static readonly HttpClient ProbeClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    static GameScannerService()
    {
        ProbeClient.DefaultRequestHeaders.UserAgent.ParseAdd($"Mozilla/5.0 {NetworkHelpers.DefaultUserAgent}");
    }

    public static readonly GameSignature[] Signatures =
    {
        new()
        {
            Id = "bf6",
            DisplayMatch = "Battlefield",
            SteamAppIds = new[] { "2807960", "1517290", "1238840", "1238810", "1238860" },
            AntiCheat = "EA AntiCheat",
            PortsInfo = "UDP 3659, 14000-14016, 23000-24000; TCP 42127",
            Domains = new[] { "ea.com", "battlefield.com", "electronicarts.com" },
            Cidrs = new[] { "159.153.0.0/16" },
            ProbeUrls = new[] { "https://www.ea.com", "https://www.battlefield.com", "https://accounts.ea.com" },
            TcpChecks = new[] { ("gosredirector.ea.com", 42127) }
        },
        new()
        {
            Id = "fortnite",
            DisplayMatch = "Fortnite",
            AntiCheat = "EasyAntiCheat",
            PortsInfo = "UDP 12000-65000, 3478-3479, 5060, 5062, 5222, 6250",
            Domains = new[] { "fortnite.com", "epicgames.com", "epicgames.dev", "eac-cdn.com", "easyanticheat.net" },
            ProbeUrls = new[] { "https://www.fortnite.com", "https://api.epicgames.dev", "https://download.eac-cdn.com", "https://download-alt.easyanticheat.net" },
            PreferExclude = true
        },
        new()
        {
            Id = "epic",
            DisplayMatch = "Epic Games",
            AntiCheat = "EOS / EAC",
            PortsInfo = "TCP 80, 443; UDP 3478-3479, 12000-65000",
            Domains = new[] { "epicgames.com", "epicgames.dev", "eac-cdn.com", "easyanticheat.net" },
            ProbeUrls = new[] { "https://store.epicgames.com", "https://api.epicgames.dev", "https://download.eac-cdn.com" },
            PreferExclude = true
        },
        new()
        {
            Id = "dbd",
            DisplayMatch = "Dead by Daylight",
            SteamAppIds = new[] { "381210" },
            AntiCheat = "EasyAntiCheat",
            PortsInfo = "TCP 443; UDP 7777-7800, 1024-65535",
            Domains = new[] { "bhvrdbd.com", "behaviour.com" },
            ProbeUrls = new[] { "https://download.eac-cdn.com", "https://download-alt.easyanticheat.net" }
        },
        new()
        {
            Id = "arcraiders",
            DisplayMatch = "ARC Raiders",
            SteamAppIds = new[] { "1808500" },
            AntiCheat = "EasyAntiCheat",
            PortsInfo = "TCP 443; GameFilter UDP 1024-65535",
            Domains = new[] { "embark.games", "embark.net", "embark-studios.com" },
            ProbeUrls = new[] { "https://download.eac-cdn.com", "https://www.embark-studios.com" }
        },
        new()
        {
            Id = "marathon",
            DisplayMatch = "Marathon",
            SteamAppIds = new[] { "3065800" },
            AntiCheat = "BattlEye",
            PortsInfo = "TCP 443, 7506; UDP 3074, 1024-65535 (signon2 через Xbox-DNS DoH, CDN/Azure/Bungie в exclude)",
            Domains = new[] { "bungie.net", "bungie.org", "marathonthegame.com" },
            ExcludeDomains = new[] { "deadorbit.net", "gravityshavings.net", "digicert.com" },
            ExcludeCidrs = new[] { "2.17.251.0/24", "23.216.134.0/24", "96.16.49.0/24", "150.171.109.0/24", "205.234.118.0/24" },
            ProbeUrls = new[] { "https://www.bungie.net/7/en/", "https://www.marathonthegame.com", "http://cdn.deadorbit.net/" },
            RequiresSmartDns = true
        },
        new()
        {
            Id = "destiny2",
            DisplayMatch = "Destiny 2",
            SteamAppIds = new[] { "1085660" },
            AntiCheat = "BattlEye",
            PortsInfo = "TCP 443, 7506; UDP 3074, 1024-65535 (signon2 через Xbox-DNS DoH, CDN/Azure/Bungie в exclude)",
            Domains = new[] { "bungie.net", "bungie.org" },
            ExcludeDomains = new[] { "deadorbit.net", "gravityshavings.net", "digicert.com" },
            ExcludeCidrs = new[] { "2.17.251.0/24", "23.216.134.0/24", "96.16.49.0/24", "150.171.109.0/24", "205.234.118.0/24" },
            ProbeUrls = new[] { "https://www.bungie.net/7/en/", "http://cdn.deadorbit.net/" },
            RequiresSmartDns = true
        },
        new()
        {
            Id = "b4b",
            DisplayMatch = "Back 4 Blood",
            SteamAppIds = new[] { "924970" },
            AntiCheat = "EasyAntiCheat",
            PortsInfo = "TCP 443, 9101-9102, 27015, 27036; UDP 1493, 3478, 4379-4380, 27000-27036 (аккаунт WB Games через Xbox-DNS DoH)",
            Domains = new[] { "wbgames.com", "wbplay.com", "wbagora.com", "back4blood.com", "turtlerockstudios.com", "epicgames.dev", "epicgames.com", "eac-cdn.com", "easyanticheat.net", "vivox.com" },
            ProbeUrls = new[] { "https://account.wbgames.com", "https://prod-network-api.wbagora.com/status", "https://api.epicgames.dev", "https://download.eac-cdn.com", "https://download-alt.easyanticheat.net", "https://vivox.com" },
            RequiresSmartDns = true
        },
        new()
        {
            Id = "tarkov",
            DisplayMatch = "Tarkov|Battlestate",
            AntiCheat = "BattlEye",
            PortsInfo = "TCP 443; UDP 17000-17050, 1024-65535",
            Domains = new[] { "escapefromtarkov.com", "battlestategames.com" },
            ProbeUrls = new[] { "https://www.escapefromtarkov.com" }
        },
        new()
        {
            Id = "cs2",
            DisplayMatch = "Counter-Strike|CS2|Dota 2",
            SteamAppIds = new[] { "730", "570" },
            AntiCheat = "VAC",
            PortsInfo = "UDP 27015, 27031-27036; TCP 27015, 27036",
            Domains = new[] { "steampowered.com", "steamcommunity.com" },
            ProbeUrls = new[] { "https://store.steampowered.com", "https://steamcommunity.com" },
            PreferExclude = true
        },
        new()
        {
            Id = "roblox",
            DisplayMatch = "Roblox",
            AntiCheat = "Hyperion (Byfron)",
            PortsInfo = "UDP 49152-65535 (AS22697)",
            Domains = new[] { "roblox.com", "rbxcdn.com", "rblx.co", "rbxinfra.net" },
            Cidrs = new[] { "128.116.0.0/17", "103.140.28.0/23", "141.193.3.0/24", "209.206.40.0/21" },
            ProbeUrls = new[] { "https://www.roblox.com", "https://users.roblox.com", "https://apis.roblox.com" }
        },
        new()
        {
            Id = "riot",
            DisplayMatch = "Valorant|League of Legends|Riot",
            AntiCheat = "Vanguard",
            PortsInfo = "UDP 7000-8000, 5000-5500; TCP 2099, 5222-5223",
            Domains = new[] { "riotgames.com", "riotcdn.net", "playvalorant.com", "leagueoflegends.com" },
            ProbeUrls = new[] { "https://www.riotgames.com" }
        },
        new()
        {
            Id = "ea_app",
            DisplayMatch = "EA app|Electronic Arts",
            AntiCheat = "EA AntiCheat",
            PortsInfo = "TCP 443, 42127; UDP 3659",
            Domains = new[] { "ea.com", "electronicarts.com" },
            Cidrs = new[] { "159.153.0.0/16" },
            ProbeUrls = new[] { "https://www.ea.com", "https://accounts.ea.com" },
            TcpChecks = new[] { ("gosredirector.ea.com", 42127) }
        },
        new()
        {
            Id = "steam",
            DisplayMatch = "^Steam$",
            AntiCheat = "VAC",
            PortsInfo = "TCP/UDP 27015-27036",
            Domains = new[] { "steampowered.com", "steamcommunity.com" },
            ProbeUrls = new[] { "https://store.steampowered.com" },
            PreferExclude = true
        },
        new()
        {
            Id = "apex",
            DisplayMatch = "Apex Legends",
            SteamAppIds = new[] { "1172470" },
            AntiCheat = "EasyAntiCheat",
            PortsInfo = "UDP 37000-40000; TCP 443",
            Domains = new[] { "ea.com", "respawn.com" },
            ProbeUrls = new[] { "https://www.ea.com", "https://download.eac-cdn.com" }
        },
        new()
        {
            Id = "pubg",
            DisplayMatch = "PUBG",
            SteamAppIds = new[] { "578080" },
            AntiCheat = "BattlEye / Zakynthos",
            PortsInfo = "UDP 7000-7999, 10000-10099",
            Domains = new[] { "pubg.com", "krafton.com" },
            ProbeUrls = new[] { "https://www.pubg.com" }
        },
        new()
        {
            Id = "rust",
            DisplayMatch = "^Rust$",
            SteamAppIds = new[] { "252490" },
            AntiCheat = "EasyAntiCheat",
            PortsInfo = "UDP 28015-28017",
            Domains = new[] { "facepunch.com" },
            ProbeUrls = new[] { "https://download.eac-cdn.com" }
        },
        new()
        {
            Id = "helldivers2",
            DisplayMatch = "HELLDIVERS",
            SteamAppIds = new[] { "553850" },
            AntiCheat = "nProtect GameGuard",
            PortsInfo = "UDP 27015-27036, 1024-65535",
            Domains = new[] { "arrowheadgamestudios.com" },
            ProbeUrls = new[] { "https://store.steampowered.com" }
        },
        new()
        {
            Id = "r6",
            DisplayMatch = "Rainbow Six|Ubisoft",
            SteamAppIds = new[] { "359550" },
            AntiCheat = "BattlEye",
            PortsInfo = "UDP 6015, 3074, 10000-10099",
            Domains = new[] { "ubisoft.com", "ubi.com" },
            ProbeUrls = new[] { "https://www.ubisoft.com" }
        },
        new()
        {
            Id = "bnet",
            DisplayMatch = "Battle\\.net|Overwatch|Call of Duty|Warzone",
            AntiCheat = "Ricochet / Warden",
            PortsInfo = "UDP 3478-3479, 26503-26505, 3074",
            Domains = new[] { "battle.net", "blizzard.com" },
            ProbeUrls = new[] { "https://eu.battle.net" }
        },
        new()
        {
            Id = "lesta",
            DisplayMatch = "Lesta|Мир Танков|Tanki|Korabli",
            AntiCheat = "Нет",
            PortsInfo = "Локальные RU серверы",
            IsRussianLocal = true
        },
        new()
        {
            Id = "discord",
            DisplayMatch = "^Discord$",
            AntiCheat = "—",
            PortsInfo = "UDP 19294-19344, 50000-50100; TCP 443, 2053-8443",
            Domains = new[] { "discord.com", "discord.gg", "discordapp.com", "discord.media" },
            ProbeUrls = new[] { "https://discord.com", "https://gateway.discord.gg", "https://cdn.discordapp.com" }
        }
    };

    public static List<DetectedGameRow> DiscoverInstalledGames()
    {
        var results = new List<DetectedGameRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddGame(string launcher, string rawName, string appId = "")
        {
            var name = CleanDisplayName(rawName);
            if (string.IsNullOrWhiteSpace(name)) return;
            if (name.Contains("Redistributable", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Spacewar", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Crosshair", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Bongo Cat", StringComparison.OrdinalIgnoreCase))
                return;

            var key = NonAlphaNumRegex().Replace(name, "").ToLowerInvariant();
            if (string.IsNullOrEmpty(key) || !seen.Add(key)) return;

            var sig = MatchSignature(name, appId);
            results.Add(new DetectedGameRow
            {
                Launcher = launcher,
                Name = name,
                AppId = appId,
                Signature = sig,
                AntiCheat = sig?.AntiCheat ?? "Не указан"
            });
        }

        // 1. Steam (all library folders across all drives)
        try
        {
            string? steamPath;
            using (var cuKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                steamPath = cuKey?.GetValue("SteamPath") as string;
            if (string.IsNullOrWhiteSpace(steamPath))
            {
                using var lmKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
                steamPath = lmKey?.GetValue("InstallPath") as string;
            }
            if (!string.IsNullOrWhiteSpace(steamPath))
            {
                var libs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamPath.Replace('/', '\\') };
                var vdf = Path.Combine(steamPath.Replace('/', '\\'), "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    var text = File.ReadAllText(vdf, Encoding.UTF8);
                    foreach (Match m in SteamLibPathRegex().Matches(text))
                        libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                }

                foreach (var lib in libs)
                {
                    var appsDir = Path.Combine(lib, "steamapps");
                    if (!Directory.Exists(appsDir)) continue;
                    foreach (var acf in Directory.GetFiles(appsDir, "appmanifest_*.acf"))
                    {
                        var txt = File.ReadAllText(acf, Encoding.UTF8);
                        var id = SteamAppIdRegex().Match(txt).Groups[1].Value;
                        var nm = SteamNameRegex().Match(txt).Groups[1].Value;
                        AddGame("Steam", nm, id);
                    }
                }
            }
        }
        catch { }

        // 2. Epic Games Store manifests
        try
        {
            var epicDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
            if (Directory.Exists(epicDir))
            {
                foreach (var item in Directory.GetFiles(epicDir, "*.item"))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(item, Encoding.UTF8));
                    var nm = doc.RootElement.TryGetProperty("DisplayName", out var d) ? (d.GetString() ?? "") : "";
                    var id = doc.RootElement.TryGetProperty("AppName", out var a) ? (a.GetString() ?? "") : "";
                    AddGame("Epic", nm, id);
                }
            }
        }
        catch { }

        // 3. Riot Games
        try
        {
            var riotInstalls = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Riot Games\RiotClientInstalls.json");
            if (File.Exists(riotInstalls))
                AddGame("Riot", "Riot Games Client");
        }
        catch { }

        // 4. Roblox
        try
        {
            var rbxDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "Versions");
            if (Directory.Exists(rbxDir))
                AddGame("Roblox", "Roblox");
        }
        catch { }

        // 5. Windows Uninstall registry for launchers & standalone games
        var regPaths = new[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
        };
        foreach (var (root, sub) in regPaths)
        {
            try
            {
                using var baseKey = root.OpenSubKey(sub);
                if (baseKey == null) continue;
                foreach (var name in baseKey.GetSubKeyNames())
                {
                    using var sk = baseKey.OpenSubKey(name);
                    var dn = sk?.GetValue("DisplayName") as string;
                    if (!string.IsNullOrWhiteSpace(dn) && GameUninstallPatternRegex().IsMatch(CleanDisplayName(dn)))
                        AddGame("Система / Лаунчер", dn);
                }
            }
            catch { }
        }

        return results.OrderBy(g => g.Signature == null ? 1 : 0).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static async Task<List<DetectedGameRow>> ScanAndCheckGamesAsync(string zapretDir, CancellationToken ct = default)
    {
        var games = DiscoverInstalledGames();
        var st = ZapretServiceManager.GetStatus(zapretDir);
        var zapretOn = st.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase) || st.Winws2Pid.HasValue;
        var gfOk = st.GameFilterMode.Equals("udp", StringComparison.OrdinalIgnoreCase) ||
                   st.GameFilterMode.Equals("all", StringComparison.OrdinalIgnoreCase);
        var ipsetOk = st.IpsetMode is "none" or "loaded" or "any";
        var overlaps = ListsService.FindHostlistOverlaps(zapretDir).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excludedDomains = ListsService.GetExcludedDomains(zapretDir);
        var excludedCidrs = ListsService.GetExcludedCidrs(zapretDir);
        DnsHealthReport? dnsReport = null;
        if (games.Any(g => g.Signature?.RequiresSmartDns == true))
            dnsReport = await DnsGuardService.CheckDnsHealthAsync(ct);

        using var sem = new SemaphoreSlim(6);
        var tasks = games.Select(async g =>
        {
            await sem.WaitAsync(ct);
            try { await EvaluateGameAsync(g, zapretDir, zapretOn, st.GameFilterMode, gfOk, st.IpsetMode, ipsetOk, overlaps, excludedDomains, excludedCidrs, dnsReport, ct); }
            finally { sem.Release(); }
        });
        await Task.WhenAll(tasks);

        return games
            .OrderByDescending(g => g.NeedsFix || g.NeedsDns || g.NeedsVpn)
            .ThenBy(g => g.Signature == null ? 1 : 0)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task EvaluateGameAsync(
        DetectedGameRow g,
        string zapretDir,
        bool zapretOn,
        string gfMode,
        bool gfOk,
        string ipsetMode,
        bool ipsetOk,
        HashSet<string> overlaps,
        HashSet<string> excludedDomains,
        HashSet<string> excludedCidrs,
        DnsHealthReport? dnsReport,
        CancellationToken ct)
    {
        var sig = g.Signature;
        if (sig?.IsRussianLocal == true)
        {
            g.StatusCode = "RU_OK";
            g.StatusText = "RU (не трогать)";
            g.CoverageText = "Прямой доступ";
            g.Diagnosis = "Российский сервис — обход DPI не нужен (исключён из фильтров).";
            g.FixPlan = "Действия не требуются.";
            return;
        }

        g.CoverageText = $"GF:{gfMode} • IPSet:{ipsetMode}";
        var hasGlobalGap = !zapretOn || !gfOk || !ipsetOk;

        if (sig == null)
        {
            g.StatusCode = hasGlobalGap ? "NEEDS_FIX" : "GENERIC";
            g.StatusText = hasGlobalGap ? "Не защищена" : "Покрыта GameFilter";
            g.NeedsFix = hasGlobalGap;
            g.Diagnosis = hasGlobalGap
                ? "Глобальный обход zapret2 / GameFilter / IPSet выключен."
                : "Нет спец-сигнатуры; защищена общими игровыми портами 1024–65535.";
            g.FixPlan = hasGlobalGap ? "Включить zapret2 + GameFilter=udp + IPSet=none." : "Действия не требуются.";
            return;
        }

        // Probe URLs and TCP ports
        g.FailedTargets.Clear();
        int tlsTimeouts = 0;
        int tcpBlocked = 0;
        int freezes = 0;
        int geo451 = 0;
        int okCount = 0;
        int totalChecks = sig.ProbeUrls.Length + sig.TcpChecks.Length;

        foreach (var url in sig.ProbeUrls)
        {
            var r = await ProbeGameUrlAsync(url, ct);
            if (r == "OK") okCount++;
            else if (r == "GEO_451") { geo451++; g.FailedTargets.Add($"{new Uri(url).Host} (геоблок HTTP 451)"); }
            else if (r == "FREEZE") { freezes++; g.FailedTargets.Add($"{new Uri(url).Host} (TCP 16–20KB)"); }
            else if (r == "TLS_TIMEOUT") { tlsTimeouts++; g.FailedTargets.Add($"{new Uri(url).Host} (TLS таймаут)"); }
            else { tcpBlocked++; g.FailedTargets.Add($"{new Uri(url).Host} ({r})"); }
        }

        foreach (var (host, port) in sig.TcpChecks)
        {
            var open = await CheckTcpPortAsync(host, port, 2200, ct);
            if (open) okCount++;
            else { tcpBlocked++; g.FailedTargets.Add($"{host}:{port} (TCP закрыт)"); }
        }

        // Check if any signature domain has a hostlist overlap
        var domainOverlap = sig.Domains.Any(d => overlaps.Contains(d));

        // SmartDNS routing check (Marathon / Destiny 2 tapir, Back 4 Blood WB Games / Hydra HTTP 451)
        var isBungie = sig.Id is "marathon" or "destiny2";
        var dnsNeedsAttention = dnsReport != null && (
            (isBungie && dnsReport.NeedsXboxDohFix) ||
            (!isBungie && (dnsReport.NrptOverrideActive || (dnsReport.PlainDnsHijacked && !dnsReport.IsXboxDohConfigured && !dnsReport.MarathonSignonViaSmartDns))));
        if (sig.RequiresSmartDns && (dnsNeedsAttention || geo451 > 0))
        {
            g.StatusCode = "NEEDS_DNS";
            g.NeedsFix = true;
            g.NeedsDns = true;
            if (dnsReport?.NrptOverrideActive == true)
            {
                g.StatusText = "Конфликт NRPT/VPN";
                g.CoverageText = "DNS перебит NRPT";
                g.Diagnosis = $"Глобальное правило NRPT ({dnsReport.NrptOverrideDetail}) перебивает Xbox-DNS DoH" +
                              (geo451 > 0 ? $" — серверы игры возвращают геоблок ({string.Join(", ", g.FailedTargets)})." : " — вход идёт напрямую мимо SmartDNS.");
                g.FixPlan = "Отключить OpenVPN Connect / VPN с RU-выходом (или сменить сервер на не-RU) и перезапустить игру.";
            }
            else if (geo451 > 0)
            {
                g.StatusText = "Геоблок (HTTP 451)";
                g.CoverageText = "Нужен SmartDNS";
                g.Diagnosis = $"Серверы вернули HTTP 451 (Unavailable For Legal Reasons): {string.Join(", ", g.FailedTargets)}.";
                g.FixPlan = $"Включить Xbox-DNS DoH ({DnsGuardService.XboxDnsPrimary}/{DnsGuardService.XboxDnsSecondary}) или использовать не-RU VPN.";
            }
            else if (isBungie)
            {
                g.StatusText = "Нужен Xbox-DNS DoH";
                g.CoverageText = dnsReport!.PlainDnsHijacked ? "DNS перехвачен" : "DNS прямой";
                g.FailedTargets.Add($"{DnsGuardService.MarathonSignonProbeHost} → {dnsReport.SystemSignonIp}");
                g.Diagnosis = dnsReport.PlainDnsHijacked
                    ? $"Провайдер перехватывает обычный DNS ({dnsReport.HijackResolverIp}): вход идёт напрямую ({dnsReport.SystemSignonIp}) вместо SmartDNS ({dnsReport.XboxDohSignonIp})."
                    : $"Вход идёт напрямую ({dnsReport.SystemSignonIp}) вместо SmartDNS ({dnsReport.XboxDohSignonIp}).";
                g.FixPlan = $"Включить шифрованный Xbox-DNS DoH ({DnsGuardService.XboxDnsPrimary}/{DnsGuardService.XboxDnsSecondary}, {DnsGuardService.XboxDohTemplate})" +
                            (hasGlobalGap ? " + zapret2/GameFilter/IPSet" : "");
            }
            else
            {
                g.StatusText = "Перехват DNS";
                g.CoverageText = "DNS перехвачен";
                g.Diagnosis = $"Провайдер перехватывает обычный DNS ({dnsReport!.HijackResolverIp}) — сервисы {g.Name} могут получать геоблок.";
                g.FixPlan = $"Включить шифрованный Xbox-DNS DoH ({DnsGuardService.XboxDnsPrimary}/{DnsGuardService.XboxDnsSecondary}).";
            }
            return;
        }

        // Check if Marathon / Destiny 2 needs Golden Mode (IPSet=none + GameFilter=udp)
        if (isBungie && (gfMode.Equals("all", StringComparison.OrdinalIgnoreCase) || ipsetMode != "none") && !g.NeedsDns)
        {
            g.StatusCode = "NEEDS_FIX";
            g.StatusText = "Нужен игровой режим";
            g.NeedsFix = true;
            g.Diagnosis = "В режиме IPSet loaded/any или GameFilter=all winws2 задевает плавающие IP Akamai/Azure/Bungie — возможна ошибка nightingale.";
            g.FixPlan = "Переключить IPSet=none + GameFilter=udp + перезапустить zapret2";
            return;
        }

        // Also check if any required ExcludeDomains or ExcludeCidrs are missing
        var missingExcludes = sig.ExcludeDomains.Where(d => !excludedDomains.Contains(d.Trim())).ToList();
        var missingExcludeCidrs = sig.ExcludeCidrs.Where(c => !excludedCidrs.Contains(c.Trim())).ToList();
        if ((missingExcludes.Count > 0 || missingExcludeCidrs.Count > 0) && !g.NeedsDns)
        {
            g.StatusCode = "NEEDS_FIX";
            g.StatusText = "Конфликт с zapret2";
            g.NeedsFix = true;
            var allMissing = missingExcludes.Concat(missingExcludeCidrs).ToList();
            g.Diagnosis = $"winws2 перехватывает CDN/серверы игры ({string.Join(", ", allMissing.Take(4))}) — возможна ошибка nightingale.";
            g.FixPlan = $"Добавить в исключения: {string.Join(", ", allMissing)} + перезапустить zapret2";
            return;
        }

        if (totalChecks > 0 && okCount == totalChecks && !hasGlobalGap && !domainOverlap)
        {
            g.StatusCode = "OK";
            g.StatusText = "Работает";
            g.Diagnosis = sig.RequiresSmartDns && dnsReport != null
                ? $"Все проверки пройдены ({okCount}/{totalChecks}). {dnsReport.Summary}."
                : $"Все проверки пройдены ({okCount}/{totalChecks}). Порты: {sig.PortsInfo}.";
            g.FixPlan = "Действия не требуются.";
            return;
        }

        if (geo451 > 0)
        {
            g.StatusCode = "NEEDS_VPN";
            g.StatusText = "Геоблок (HTTP 451)";
            g.NeedsVpn = true;
            g.NeedsFix = hasGlobalGap;
            g.Diagnosis = $"Региональная блокировка HTTP 451: {string.Join(", ", g.FailedTargets)}.";
            g.FixPlan = "Использовать Xbox-DNS DoH или не-RU VPN / резервный канал.";
            return;
        }

        if (tcpBlocked > 0 && okCount == 0 && tlsTimeouts == 0 && freezes == 0)
        {
            g.StatusCode = "NEEDS_VPN";
            g.StatusText = "Нужен резерв (VPN/Tor)";
            g.NeedsVpn = true;
            g.NeedsFix = hasGlobalGap;
            g.Diagnosis = $"Недоступно по TCP/DNS: {string.Join(", ", g.FailedTargets)}. Чистый DPI-обход может не помочь.";
            g.FixPlan = "Проверить zapret2 и при сохранении блока — включить WARP / Tor / Psiphon / VLESS.";
            return;
        }

        g.StatusCode = "NEEDS_FIX";
        g.NeedsFix = true;
        if (hasGlobalGap)
        {
            g.StatusText = "Требуется обход";
            g.Diagnosis = $"Не активна полная защита ({g.CoverageText}, zapret2={(zapretOn ? "вкл" : "выкл")}). Проблемы: {(g.FailedTargets.Count > 0 ? string.Join(", ", g.FailedTargets) : "порты/IP игры не защищены")}.";
        }
        else if (domainOverlap)
        {
            g.StatusText = "Конфликт списков";
            g.Diagnosis = "Домены игры одновременно в list-general и list-exclude.";
        }
        else if (freezes > 0 || tlsTimeouts > 0)
        {
            g.StatusText = "Режется ТСПУ";
            g.Diagnosis = $"Задержка/сброс после TLS: {string.Join(", ", g.FailedTargets)}.";
        }
        else
        {
            g.StatusText = "Частичный доступ";
            g.Diagnosis = $"Не ответили: {string.Join(", ", g.FailedTargets)}.";
        }

        var planParts = new List<string>();
        if (!gfOk) planParts.Add("GameFilter=udp");
        if (!ipsetOk) planParts.Add("IPSet=none");
        if (domainOverlap) planParts.Add("убрать конфликт exclude");
        if (!sig.PreferExclude && sig.Domains.Length > 0) planParts.Add($"добавить домены ({string.Join(", ", sig.Domains.Take(3))})");
        if (sig.Cidrs.Length > 0) planParts.Add($"CIDR ({string.Join(", ", sig.Cidrs.Take(2))})");
        if (!zapretOn || planParts.Count == 0) planParts.Add("перезапустить zapret2");
        g.FixPlan = string.Join(" + ", planParts);
    }

    public static async Task<(bool Ok, string Message)> FixGamesAsync(
        string zapretDir,
        IEnumerable<DetectedGameRow> gamesToFix,
        IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        var list = gamesToFix.ToList();
        if (list.Count == 0) return (true, "Нет игр, требующих исправления.");

        var changes = new List<string>();

        // 1. Ensure GameFilter=all with safe port ranges
        var gf = ZapretServiceManager.LoadGameFilter(zapretDir);
        var needsUdpOnly = list.Any(g => g.Signature?.RequiresSmartDns == true);
        if (needsUdpOnly && gf.Mode.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            ZapretServiceManager.SaveGameFilter(zapretDir, "udp",
                gf.Tcp == "1024-65535" ? DefaultSafePorts : gf.Tcp,
                gf.Udp == "1024-65535" ? DefaultSafePorts : gf.Udp);
            changes.Add("GameFilter=udp (защита от nightingale)");
            log?.Report("GameFilter переключён в udp (отключает конфликт GameFilter TCP для Marathon/Destiny 2).");
        }
        else if (!gf.Mode.Equals("udp", StringComparison.OrdinalIgnoreCase) && !gf.Mode.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            const string targetGf = "udp";
            ZapretServiceManager.SaveGameFilter(zapretDir, targetGf,
                gf.Tcp == "1024-65535" ? DefaultSafePorts : gf.Tcp,
                gf.Udp == "1024-65535" ? DefaultSafePorts : gf.Udp);
            changes.Add($"GameFilter={targetGf}");
            log?.Report($"Включён GameFilter ({targetGf}).");
        }

        // 2. Ensure IPSet is none (domain-only golden profile — keeps YouTube 4K, Discord, Twitch, Kick, Roblox, BF6, Fortnite working with zero Akamai/Azure/Marathon conflicts)
        var (ipMode, _) = ListsService.GetIpsetStatus(zapretDir);
        if (ipMode != "none")
        {
            ListsService.SetIpsetMode(zapretDir, "none");
            changes.Add("IPSet=none (без конфликтов с играми)");
            log?.Report("IPSet Filter переключён в режим none (только домены — убирает nightingale и плавающие сбои игр).");
        }

        // 3. Apply per-game domains / CIDRs / overlap fixes
        int fixedOverlaps = ListsService.FixHostlistOverlaps(zapretDir);
        if (fixedOverlaps > 0) changes.Add($"удалено конфликтов: {fixedOverlaps}");

        var addedDomains = new List<string>();
        var addedExcludes = new List<string>();
        var addedCidrs = new List<string>();
        foreach (var g in list)
        {
            var sig = g.Signature;
            if (sig == null || sig.IsRussianLocal) continue;

            if (!sig.PreferExclude)
            {
                foreach (var d in sig.Domains)
                {
                    try
                    {
                        ListsService.AddDomainToGeneralUser(zapretDir, d);
                        addedDomains.Add(d);
                    }
                    catch { }
                }
            }

            foreach (var ed in sig.ExcludeDomains)
            {
                try
                {
                    ListsService.AddDomainToExcludeUser(zapretDir, ed);
                    addedExcludes.Add(ed);
                }
                catch { }
            }

            foreach (var ec in sig.ExcludeCidrs)
            {
                try
                {
                    ListsService.AddCidrToIpsetExcludeUser(zapretDir, ec);
                    addedExcludes.Add(ec);
                }
                catch { }
            }

            var curIpsetMode = ListsService.GetIpsetStatus(zapretDir).Mode;
            foreach (var c in sig.Cidrs)
            {
                try
                {
                    if (curIpsetMode == "loaded") ListsService.AddCidrToIpset(zapretDir, c);
                    else ListsService.AddCidrToIpsetBackup(zapretDir, c);
                    addedCidrs.Add(c);
                }
                catch { }
            }
        }

        if (addedDomains.Count > 0)
            changes.Add($"домены: {string.Join(", ", addedDomains.Distinct().Take(6))}");
        if (addedExcludes.Count > 0)
            changes.Add($"исключения: {string.Join(", ", addedExcludes.Distinct().Take(4))}");
        if (addedCidrs.Count > 0)
            changes.Add($"CIDR: {string.Join(", ", addedCidrs.Distinct().Take(4))}");

        // 4. Enable Xbox-DNS DoH if any selected game requires SmartDNS (Marathon / Destiny 2 tapir, Back 4 Blood HTTP 451)
        if (list.Any(g => g.NeedsDns || g.Signature?.RequiresSmartDns == true))
        {
            var dnsCheck = await DnsGuardService.CheckDnsHealthAsync(ct);
            if (dnsCheck.NrptOverrideActive && !dnsCheck.MarathonSignonViaSmartDns)
            {
                changes.Add($"конфликт NRPT ({dnsCheck.NrptOverrideDetail}) — отключите OpenVPN Connect / смените сервер на не-RU");
                log?.Report($"ВНИМАНИЕ: глобальное правило NRPT ({dnsCheck.NrptOverrideDetail}) перебивает Xbox-DNS DoH — настройка DNS не подействует, пока VPN активен.");
            }
            else if (dnsCheck.NeedsXboxDohFix)
            {
                if (!ZapretServiceManager.IsAdministrator())
                {
                    changes.Add("нужны права админа для Xbox-DNS DoH");
                }
                else
                {
                    log?.Report("Включаю шифрованный Xbox-DNS DoH для обхода геоблока / tapir...");
                    var (dnsOk, dnsMsg) = await DnsGuardService.EnableXboxDohAsync(ct: ct);
                    changes.Add(dnsOk ? "Xbox-DNS DoH включён" : $"ошибка DoH: {dnsMsg}");
                }
            }
        }

        // 5. Restart / install zapret2 service if Admin
        if (ZapretServiceManager.IsAdministrator())
        {
            var st = ZapretServiceManager.GetStatus(zapretDir);
            var stratName = (string.IsNullOrWhiteSpace(st.StrategyName) || st.StrategyName == "—") ? "general (EXP)" : st.StrategyName;
            var bat = Path.Combine(zapretDir, stratName + ".bat");
            if (!File.Exists(bat))
                bat = Path.Combine(zapretDir, "general (EXP).bat");
            if (File.Exists(bat))
            {
                log?.Report($"Применяю настройки и перезапускаю zapret2 ({Path.GetFileNameWithoutExtension(bat)})...");
                var (ok, errLog) = await ZapretServiceManager.InstallOrReinstallServiceAsync(zapretDir, bat);
                if (!ok) return (false, $"Настройки обновлены, но не удалось запустить службу zapret2: {NetworkHelpers.Truncate(errLog, 200)}");
                changes.Add($"служба запущена ({Path.GetFileNameWithoutExtension(bat)})");
            }
        }
        else
        {
            return (true, $"Списки и настройки обновлены ({string.Join("; ", changes)}). Нажмите «От имени админа» и включите защиту, чтобы применить их к службе.");
        }

        return (true, changes.Count > 0 ? $"Исправлено: {string.Join("; ", changes)}." : "Конфигурация уже оптимальна, служба перезапущена.");
    }

    private static GameSignature? MatchSignature(string displayName, string appId)
    {
        if (!string.IsNullOrEmpty(appId))
        {
            var byId = Signatures.FirstOrDefault(s => s.SteamAppIds.Contains(appId, StringComparer.OrdinalIgnoreCase));
            if (byId != null) return byId;
        }
        return Signatures.FirstOrDefault(s => Regex.IsMatch(displayName, s.DisplayMatch, RegexOptions.IgnoreCase));
    }

    private static string CleanDisplayName(string raw)
    {
        return raw.Replace("™", "").Replace("®", "").Trim();
    }

    private static async Task<string> ProbeGameUrlAsync(string url, CancellationToken outerCt)
    {
        var r = await ProbeGameUrlOnceAsync(url, outerCt);
        if (r == "OK" || outerCt.IsCancellationRequested) return r;
        // One quick retry avoids transient timeouts (e.g. Cloudflare/Bungie spikes)
        await Task.Delay(250, outerCt);
        return await ProbeGameUrlOnceAsync(url, outerCt);
    }

    private static async Task<string> ProbeGameUrlOnceAsync(string url, CancellationToken outerCt)
    {
        var gotHeaders = false;
        long totalRead = 0;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        cts.CancelAfter(3800);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await ProbeClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            gotHeaders = true;
            if ((int)resp.StatusCode == 451)
                return "GEO_451";
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            var buf = new byte[8192];
            while (totalRead < 65536)
            {
                var n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), cts.Token);
                if (n == 0) break;
                totalRead += n;
            }
            return "OK";
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            if (gotHeaders && totalRead is >= 8192 and <= 32768) return "FREEZE";
            if (gotHeaders) return "BODY_TIMEOUT";
            var uri = new Uri(url);
            var tcpOpen = await CheckTcpPortAsync(uri.Host, uri.Port > 0 ? uri.Port : 443, 1800, outerCt);
            return tcpOpen ? "TLS_TIMEOUT" : "TCP_BLOCKED";
        }
        catch (HttpRequestException ex)
        {
            if (ex.InnerException is SocketException se && se.SocketErrorCode == SocketError.HostNotFound) return "DNS_ERR";
            return "NET_ERR";
        }
        catch { return "ERR"; }
    }

    private static async Task<bool> CheckTcpPortAsync(string host, int port, int timeoutMs, CancellationToken outerCt)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            cts.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(host, port, cts.Token);
            return tcp.Connected;
        }
        catch { return false; }
    }
}
