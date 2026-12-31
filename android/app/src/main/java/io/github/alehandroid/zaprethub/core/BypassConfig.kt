package io.github.alehandroid.zaprethub.core

data class GeoGameProfile(
    val id: String,
    val publisher: String,
    val title: String,
    val packageName: String,
    val probeHost: String
)

enum class BypassMode(val id: String) {
    /** Smart cascade: DPI+SmartDNS -> WARP MASQUE (h2/h3) -> sing-box multi-node urltest. */
    AUTO_WHITELIST_CASCADE("auto_cascade"),
    /** ciadpi DPI desync + Universal SmartDNS (all non-RU domains via Xbox-DNS / Comss / Custom DoH). */
    DPI_AND_ALL_SMARTDNS("full_auto"),
    /** Pure Universal SmartDNS (lowest battery usage, native ping for DNS-bypassable games). */
    SMARTDNS_ONLY("supercell_dns_only"),
    /** Built-in Cloudflare WARP MASQUE (usque, full TCP+UDP non-RU IP for IP-blocked games). */
    WARP_MASQUE_H2("warp_masque_h2"),
    /** User-imported sing-box nodes/subscriptions (VLESS/Reality/WS/gRPC/Hysteria2/TUIC/Trojan/SS). */
    CUSTOM_SINGBOX("custom_singbox"),
    /** DPI desync only (YouTube / Discord / Twitch without SmartDNS). */
    DPI_ONLY("dpi_only");

    val canToggleSmartDns get() = this != SMARTDNS_ONLY && this != DPI_ONLY

    fun usesSmartDns(enabled: Boolean) = when (this) {
        SMARTDNS_ONLY -> true
        DPI_ONLY -> false
        else -> enabled
    }

    companion object {
        fun fromId(id: String?): BypassMode =
            entries.firstOrNull { it.id == id } ?: AUTO_WHITELIST_CASCADE
    }
}

enum class SmartDnsScope(val id: String) {
    /** Every non-.ru/.su/.рф domain uses SmartDNS failover (unlocks ALL geo-blocked games automatically). */
    ALL_NON_RU("all_non_ru"),
    /** Only curated gaming/service domains use SmartDNS. */
    GAMES_ONLY("games_only");

    companion object {
        fun fromId(id: String?): SmartDnsScope =
            entries.firstOrNull { it.id == id } ?: ALL_NON_RU
    }
}

enum class UsqueTransport(val id: String, val displayName: String) {
    AUTO_H2_THEN_H3("auto_h2_h3", "Авто (HTTP/2 → HTTP/3)"),
    HTTP2_ONLY("h2", "Только HTTP/2 (TCP, против блока QUIC)"),
    HTTP3_ONLY("h3", "Только HTTP/3 (QUIC/UDP, мин. задержка)");

    companion object {
        fun fromId(id: String?): UsqueTransport =
            entries.firstOrNull { it.id == id } ?: AUTO_H2_THEN_H3
    }
}

enum class RoutingMode(val id: String) {
    ALL_EXCEPT_EXCLUDED("all_except_excluded"),
    SELECTED_ONLY("selected_only");

    companion object {
        fun fromId(id: String?): RoutingMode =
            entries.firstOrNull { it.id == id } ?: ALL_EXCEPT_EXCLUDED
    }
}

enum class DpiPreset(val id: String, val displayName: String, val args: List<String>) {
    AUTO_TUNE(
        "auto_tune",
        "Автоподбор (тест 16+ КБ под оператора)",
        listOf("--disorder", "1", "--tlsrec", "1+s", "--auto=torst,redirect,ssl_err", "--udp-fake", "1")
    ),
    AUTO_BALANCED(
        "auto_balanced",
        "Disorder + TLSrec + udp-fake",
        listOf("--disorder", "1", "--tlsrec", "1+s", "--auto=torst,redirect,ssl_err", "--udp-fake", "1")
    ),
    DISORDER_TLSREC(
        "disorder_tlsrec",
        "Split 1 + Disorder 3+s + TLSrec",
        listOf("--split", "1", "--disorder", "3+s", "--tlsrec", "1+s", "--auto=torst,ssl_err")
    ),
    OOB_SPLIT(
        "oob_split",
        "OOB 1+s + TLSrec",
        listOf("--oob", "1+s", "--tlsrec", "1+s", "--auto=torst,redirect,ssl_err")
    ),
    FAKE_TTL3_DISORDER(
        "fake_ttl3",
        "Fake -1 (TTL 3) + Disorder + TLSrec",
        listOf("--fake", "-1", "--ttl", "3", "--disorder", "1", "--tlsrec", "1+s", "--auto=torst,redirect,ssl_err")
    ),
    FAKE_TTL5_SPLIT(
        "fake_ttl5",
        "Fake -1 (TTL 5) + Split 1 + TLSrec",
        listOf("--fake", "-1", "--ttl", "5", "--split", "1", "--tlsrec", "1+s", "--auto=torst,redirect,ssl_err")
    );

    companion object {
        val tunablePresets: List<DpiPreset> = listOf(
            AUTO_BALANCED,
            DISORDER_TLSREC,
            OOB_SPLIT,
            FAKE_TTL3_DISORDER,
            FAKE_TTL5_SPLIT
        )

        fun fromId(id: String?): DpiPreset =
            entries.firstOrNull { it.id == id } ?: AUTO_TUNE
    }
}

enum class DohProvider(
    val id: String,
    val displayName: String,
    val host: String,
    val path: String,
    val bootstrapIps: List<String>
) {
    XBOX_DNS(
        "xbox_dns",
        "Xbox-DNS (SmartDNS)",
        "xbox-dns.ru",
        "/dns-query",
        listOf("111.88.96.54", "111.88.96.55")
    ),
    COMSS_DNS(
        "comss_dns",
        "Comss.one DNS (SmartDNS)",
        "dns.comss.one",
        "/dns-query",
        listOf("195.133.25.16", "212.109.221.20")
    ),
    CLOUDFLARE(
        "cloudflare",
        "Cloudflare (1.1.1.1)",
        "cloudflare-dns.com",
        "/dns-query",
        listOf("1.1.1.1", "1.0.0.1")
    ),
    YANDEX(
        "yandex",
        "Яндекс DoH",
        "common.dot.dns.yandex.net",
        "/dns-query",
        listOf("77.88.8.8", "77.88.8.1")
    );

    companion object {
        fun fromId(id: String?): DohProvider =
            entries.firstOrNull { it.id == id } ?: XBOX_DNS
    }
}

data class CustomDohEndpoint(
    val host: String,
    val path: String,
    val bootstrapIps: List<String>
)

object BypassConfig {
    const val LOCAL_SOCKS_MUX_PORT = 10808
    const val LOCAL_CIADPI_PORT = 10809
    const val LOCAL_USQUE_SOCKS_PORT = 10810
    const val LOCAL_SINGBOX_SOCKS_PORT = 10811
    const val LOCAL_TUNER_CIADPI_PORT = 10819
    const val TUN_IPV4 = "198.18.0.1"
    const val TUN_DNS_IPV4 = "198.18.0.2"
    const val TUN_IPV6 = "fdfe:dcba:9876::1"
    const val TUN_MTU = 8500

    /**
     * Catalog of popular Android games & platforms that enforce RU regional blocks.
     * In ALL_NON_RU SmartDNS mode (default), EVERY game is covered even if not listed here!
     * For IP-geo-blocked or UDP-throttled games, use Full Tunnel (WARP / sing-box).
     */
    val KNOWN_GEO_GAMES = listOf(
        // Supercell (all 7 games)
        GeoGameProfile("brawlstars", "Supercell", "Brawl Stars", "com.supercell.brawlstars", "gamea.brawlstarsgame.com"),
        GeoGameProfile("clashroyale", "Supercell", "Clash Royale", "com.supercell.clashroyale", "game.clashroyaleapp.com"),
        GeoGameProfile("clashofclans", "Supercell", "Clash of Clans", "com.supercell.clashofclans", "gamea.clashofclans.com"),
        GeoGameProfile("hayday", "Supercell", "Hay Day", "com.supercell.hayday", "game.haydaygame.com"),
        GeoGameProfile("boombeach", "Supercell", "Boom Beach", "com.supercell.boombeach", "game.boombeachgame.com"),
        GeoGameProfile("squadbusters", "Supercell", "Squad Busters", "com.supercell.squadbusters", "game.squadbustersgame.com"),
        GeoGameProfile("moco", "Supercell", "mo.co", "com.supercell.moco", "supercell.com"),
        // Riot Games
        GeoGameProfile("wildrift", "Riot", "Wild Rift", "com.riotgames.league.wildrift", "auth.riotgames.com"),
        GeoGameProfile("tft", "Riot", "TFT", "com.riotgames.league.teamfighttactics", "auth.riotgames.com"),
        GeoGameProfile("lor", "Riot", "Legends of Runeterra", "com.riotgames.legendsofruneterra", "auth.riotgames.com"),
        // Epic / Fortnite
        GeoGameProfile("fortnite", "Epic", "Fortnite", "com.epicgames.fortnite", "api.epicgames.dev"),
        GeoGameProfile("epicstore", "Epic", "Epic Games Store", "com.epicgames.portal", "store.epicgames.com"),
        // Activision / Blizzard
        GeoGameProfile("codm", "Activision", "Call of Duty: Mobile", "com.activision.callofduty.shooter", "www.callofduty.com"),
        GeoGameProfile("wzm", "Activision", "Warzone Mobile", "com.activision.callofduty.warzone", "www.callofduty.com"),
        GeoGameProfile("hearthstone", "Blizzard", "Hearthstone", "com.blizzard.wtcg.hearthstone", "eu.battle.net"),
        GeoGameProfile("diablo", "Blizzard", "Diablo Immortal", "com.blizzard.diablo.immortal", "eu.battle.net"),
        GeoGameProfile("rumble", "Blizzard", "Warcraft Rumble", "com.blizzard.arc", "eu.battle.net"),
        // EA / WB / Roblox / Minecraft / Console apps / Niantic
        GeoGameProfile("fcmobile", "EA", "EA SPORTS FC Mobile", "com.ea.gp.fifamobile", "www.ea.com"),
        GeoGameProfile("roblox", "Roblox", "Roblox", "com.roblox.client", "www.roblox.com"),
        GeoGameProfile("minecraft", "Xbox", "Minecraft", "com.mojang.minecraftpe", "login.live.com"),
        GeoGameProfile("xboxapp", "Xbox", "Xbox App", "com.microsoft.xboxone.smartglass", "login.live.com"),
        GeoGameProfile("psapp", "Sony", "PlayStation App", "com.scee.psxandroid", "www.playstation.com"),
        GeoGameProfile("psremote", "Sony", "PS Remote Play", "com.playstation.remoteplay", "www.playstation.com"),
        GeoGameProfile("mk", "WB Games", "Mortal Kombat", "com.wb.goog.mkx", "prod-network-api.wbagora.com"),
        GeoGameProfile("injustice", "WB Games", "Injustice 2", "com.wb.goog.injustice.brawler2017", "prod-network-api.wbagora.com"),
        GeoGameProfile("pokemongo", "Niantic", "Pokémon GO", "com.nianticlabs.pokemongo", "nianticlabs.com"),
        GeoGameProfile("steam", "Valve", "Steam", "com.valvesoftware.android.steam.community", "store.steampowered.com")
    )

    val KNOWN_GAME_PACKAGES: Set<String> = KNOWN_GEO_GAMES.map { it.packageName }.toSet()

    val SMART_DNS_DOMAINS = listOf(
        "supercell.com", "supercellid.com", "supercellgames.com", "supercell.net", "scstore.com", "sc-id.com",
        "brawlstarsgame.com", "brawlstars.com", "clashroyaleapp.com", "clashroyale.com",
        "clashofclans.com", "clash.com", "haydaygame.com", "hayday.com",
        "boombeachgame.com", "boombeach.com", "squadbustersgame.com", "squadbusters.com",
        "moco.game", "mocogame.com",
        "riotgames.com", "riotcdn.net", "playvalorant.com", "leagueoflegends.com",
        "epicgames.com", "epicgames.dev", "fortnite.com", "eac-cdn.com", "easyanticheat.net",
        "ea.com", "electronicarts.com", "battlefield.com", "respawn.com",
        "ubisoft.com", "ubi.com",
        "battle.net", "blizzard.com", "blzstatic.com",
        "activision.com", "callofduty.com", "demonware.net",
        "bungie.net", "bungie.org", "marathonthegame.com", "deadorbit.net", "gravityshavings.net",
        "wbgames.com", "wbplay.com", "wbagora.com", "back4blood.com", "turtlerockstudios.com", "vivox.com",
        "roblox.com", "rbxcdn.com", "rblx.co", "rbxinfra.net",
        "playstation.com", "playstation.net", "sonyentertainmentnetwork.com",
        "xboxlive.com", "xbox.com", "live.com", "minecraft.net", "minecraftservices.com",
        "nintendo.com", "nintendo.net", "nianticlabs.com", "pokemongolive.com",
        "bandainamcoent.eu", "fromsoftware.jp", "rockstargames.com", "take2games.com",
        "steampowered.com", "steamcommunity.com", "steamstatic.com",
        "kick.com", "twitch.tv", "discord.com", "discord.gg", "discordapp.com",
        "openai.com", "chatgpt.com", "claude.ai", "anthropic.com", "gemini.google.com",
        "miro.com", "deepl.com", "notion.so", "spotify.com", "netflix.com", "instagram.com"
    )

    val DEFAULT_EXCLUDED_RU_PACKAGES = setOf(
        "ru.sberbankmobile",
        "com.idamob.tinkoff.android",
        "ru.vtb24.mobilebanking.android",
        "ru.alfabank.mobile.android",
        "ru.gazprombank.android.mobilebank.app",
        "ru.raiffeisennews",
        "ru.sovcomcard.halva.v1",
        "ru.rostel",
        "ru.ozon.app.android",
        "com.wildberries.ru",
        "ru.yandex.searchplugin",
        "ru.yandex.yandexmaps",
        "ru.yandex.taxi",
        "ru.yandex.music",
        "com.vkontakte.android",
        "com.avito.android",
        "ru.dublgis.dgismobile",
        "ru.kinopoisk",
        "ru.mts.mymts",
        "ru.megafon.mlk",
        "ru.beeline.services",
        "ru.t2.tele2"
    )

    fun isRussianDomain(domain: String): Boolean {
        val d = domain.lowercase().trimEnd('.')
        return d.endsWith(".ru") || d.endsWith(".su") || d.endsWith(".рф") || d.endsWith(".xn--p1ai")
    }

    fun isInternalOrResolverHost(domain: String): Boolean {
        val d = domain.lowercase().trimEnd('.')
        return d.isEmpty() ||
            d == "xbox-dns.ru" ||
            d == "dns.comss.one" ||
            d == "cloudflare-dns.com" ||
            d == "common.dot.dns.yandex.net" ||
            d == "localhost"
    }

    fun isSmartDnsDomain(domain: String, scope: SmartDnsScope): Boolean {
        val d = domain.lowercase().trimEnd('.')
        if (isInternalOrResolverHost(d) || isRussianDomain(d)) return false
        if (scope == SmartDnsScope.ALL_NON_RU) return true
        return SMART_DNS_DOMAINS.any { sfx -> d == sfx || d.endsWith(".$sfx") }
    }

    fun parseCustomDoh(rawUrl: String, rawBootstrapIp: String): CustomDohEndpoint? {
        val trimmed = rawUrl.trim()
        if (!trimmed.startsWith("https://", ignoreCase = true)) return null
        val uri = try {
            java.net.URI(trimmed)
        } catch (_: Exception) {
            return null
        }
        val host = uri.host?.trim()?.takeIf { it.isNotEmpty() } ?: return null
        val path = uri.rawPath?.takeIf { it.startsWith("/") } ?: "/dns-query"
        val ip = rawBootstrapIp.trim().takeIf { it.matches(Regex("^\\d{1,3}(?:\\.\\d{1,3}){3}$")) }
        val ips = if (ip != null) listOf(ip) else emptyList()
        return CustomDohEndpoint(host, path, ips)
    }
}
