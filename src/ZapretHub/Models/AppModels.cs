namespace ZapretHub.Models;

public enum ActiveMode
{
    Off,
    ZapretOnly,
    Hybrid,
    FullVpn
}

public sealed class HubSettings
{
    public string ZapretDir { get; set; } = "";
    public bool SimpleMode { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool AutoCheckZapretUpdates { get; set; } = true;
    public bool AutoUpdateZapretCore { get; set; } = false;
    public bool AutoCheckAppUpdates { get; set; } = true;
    public string ZapretUpdateMirrorUrl { get; set; } = "";
    public string TorTransport { get; set; } = "snowflake";
    public int TorSocksPort { get; set; } = 9050;
    public int TorHttpPort { get; set; } = 9080;
    public bool TorSetSystemProxy { get; set; } = false;
    public bool AutoKickGeoBypass { get; set; } = true;
    public bool ChainPsiphonViaWarpProxy { get; set; } = true;
    public bool AutoGameUdpTunnel { get; set; } = true;
    public List<string> GameTunnelExtraCidrs { get; set; } = new();
    public string PsiphonPath { get; set; } = "";
    public List<string> GeoBypassDomains { get; set; } = new()
    {
        "kick.com",
        "www.kick.com",
        "web.kick.com",
        "api.kick.com",
        "player.kick.com",
        "miro.com",
        "mirostatic.com",
        "realtimeboard.com",
        "openai.com",
        "chatgpt.com",
        "oaistatic.com",
        "oaiusercontent.com",
        "sora.com",
        "claude.ai",
        "anthropic.com",
        "claude.com",
        "gemini.google.com",
        "aistudio.google.com",
        "notebooklm.google.com",
        "perplexity.ai",
        "x.ai",
        "grok.com",
        "cursor.com",
        "cursor.sh",
        "elevenlabs.io",
        "deepl.com",
        "notion.so",
        "notion.site",
        "canva.com",
        "linear.app",
        "spotify.com",
        "scdn.co",
        "patreon.com",
        "netflix.com",
        "instagram.com",
        "cdninstagram.com",
        "threads.net",
        "facebook.com",
        "fbcdn.net"
    };
    public int WarpProxyPort { get; set; } = 40000;
    public string WarpMode { get; set; } = "proxy";
    public string WarpProtocol { get; set; } = "MASQUE";
    public string WarpMasqueOption { get; set; } = "h3-with-h2-fallback";
    public bool AutoPromoteGeoOnKick { get; set; } = true;
    public string PsiphonEgressRegion { get; set; } = "";
    public string CustomVpnPath { get; set; } = "";
    public string ProxyCorePath { get; set; } = "";
    public int LocalProxyPort { get; set; } = 2080;
    public bool EnableSystemProxyInHybrid { get; set; } = false;
    public string ProxyProfileName { get; set; } = "";
    public List<string> ProxyDomains { get; set; } = new()
    {
        "instagram.com",
        "cdninstagram.com",
        "facebook.com",
        "fbcdn.net",
        "threads.net",
        "notion.so",
        "notion.site",
        "openai.com",
        "chatgpt.com",
        "anthropic.com",
        "claude.ai",
        "gemini.google.com",
        "spotify.com"
    };
}

public sealed class ZapretStatus
{
    public bool ServiceInstalled { get; set; }
    public string ServiceState { get; set; } = "Не установлена";
    public string WinDivertState { get; set; } = "Остановлен";
    public string StrategyName { get; set; } = "—";
    public int? Winws2Pid { get; set; }
    public string IpsetMode { get; set; } = "unknown";
    public int IpsetCount { get; set; }
    public string GameFilterMode { get; set; } = "disabled";
    public string GameFilterTcp { get; set; } = "1024-65535";
    public string GameFilterUdp { get; set; } = "1024-65535";
    public string YoutubeWsMode { get; set; } = "ws-disorder";
    public bool CheckUpdatesEnabled { get; set; }
    public string ActiveDiscordFake { get; set; } = "—";
    public string ActiveGameFake { get; set; } = "—";
    public bool IsAdmin { get; set; }
}

public sealed class StrategyInfo
{
    public string FileName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string FullPath { get; set; } = "";
    public bool HandlesUnknownTcp { get; set; }
    public bool UsesQuicUpgrade { get; set; }
    public bool UsesDiscordUdpLen { get; set; }
    public string YoutubeSummary { get; set; } = "—";
    public string GameUdpSummary { get; set; } = "—";
    public string Notes { get; set; } = "";
}

public sealed class ProbeResult
{
    public string Key { get; set; } = "";
    public string Target { get; set; } = "";
    public string Status { get; set; } = "";
    public string HttpCode { get; set; } = "—";
    public string BytesText { get; set; } = "—";
    public string LatencyText { get; set; } = "—";
    public string Detail { get; set; } = "";
    public bool IsOk { get; set; }
}

public sealed class ConflictItem
{
    public string Severity { get; set; } = "INFO";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public string Recommendation { get; set; } = "";
}

public sealed class TestReportRow
{
    public string FileName { get; set; } = "";
    public string TestType { get; set; } = "";
    public string IpsetMode { get; set; } = "";
    public string StartedAt { get; set; } = "";
    public string BestStrategy { get; set; } = "";
    public string FullPath { get; set; } = "";
}

public sealed class StrategyScoreRow
{
    public string Strategy { get; set; } = "";
    public int Ok { get; set; }
    public int Fail { get; set; }
    public int Blocked { get; set; }
    public string Extra { get; set; } = "";
}

public sealed class ParsedProxyProfile
{
    public string Protocol { get; set; } = "socks5";
    public string Tag { get; set; } = "custom";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 1080;
    public string UsernameOrUuid { get; set; } = "";
    public string Password { get; set; } = "";
    public string Network { get; set; } = "tcp";
    public string Security { get; set; } = "none";
    public string Sni { get; set; } = "";
    public string Fingerprint { get; set; } = "chrome";
    public string PublicKey { get; set; } = "";
    public string ShortId { get; set; } = "";
    public string Flow { get; set; } = "";
    public string Path { get; set; } = "";
    public string HostHeader { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string RawSummary => $"{Protocol.ToUpperInvariant()} {Host}:{Port} ({Security}/{Network})";
}

public sealed class VpnClientStatus
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Installed { get; set; }
    public string ExePath { get; set; } = "";
    public string Status { get; set; } = "Не найден";
    public bool ServiceRunning { get; set; }
}

public sealed class FakeFileOption
{
    public string BaseName { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string Hash { get; set; } = "";
}
