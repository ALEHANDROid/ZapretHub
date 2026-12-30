package io.github.alehandroid.zaprethub.core

data class SupercellGame(
    val id: String,
    val title: String,
    val packageName: String,
    val probeHost: String
)

enum class BypassMode(val id: String) {
    FULL_AUTO("full_auto"),
    SUPERCELL_DNS_ONLY("supercell_dns_only"),
    DPI_ONLY("dpi_only");

    companion object {
        fun fromId(id: String?): BypassMode =
            entries.firstOrNull { it.id == id } ?: FULL_AUTO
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

enum class DpiPreset(val id: String, val args: List<String>) {
    AUTO_BALANCED(
        "auto_balanced",
        listOf("--disorder", "1", "--tlsrec", "1+s", "--auto=torst,redirect,ssl_err", "--udp-fake", "1")
    ),
    DISORDER_TLSREC(
        "disorder_tlsrec",
        listOf("--split", "1", "--disorder", "3+s", "--tlsrec", "1+s", "--auto=torst,ssl_err")
    ),
    OOB_SPLIT(
        "oob_split",
        listOf("--oob", "1+s", "--tlsrec", "1+s", "--auto=torst,redirect,ssl_err")
    );

    companion object {
        fun fromId(id: String?): DpiPreset =
            entries.firstOrNull { it.id == id } ?: AUTO_BALANCED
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

object BypassConfig {
    const val LOCAL_SOCKS_MUX_PORT = 10808
    const val LOCAL_CIADPI_PORT = 10809
    const val TUN_IPV4 = "198.18.0.1"
    const val TUN_DNS_IPV4 = "198.18.0.2"
    const val TUN_MTU = 8500

    val SUPERCELL_GAMES = listOf(
        SupercellGame("brawlstars", "Brawl Stars", "com.supercell.brawlstars", "gamea.brawlstarsgame.com"),
        SupercellGame("clashroyale", "Clash Royale", "com.supercell.clashroyale", "game.clashroyaleapp.com"),
        SupercellGame("clashofclans", "Clash of Clans", "com.supercell.clashofclans", "gamea.clashofclans.com"),
        SupercellGame("hayday", "Hay Day", "com.supercell.hayday", "game.haydaygame.com"),
        SupercellGame("boombeach", "Boom Beach", "com.supercell.boombeach", "game.boombeachgame.com"),
        SupercellGame("squadbusters", "Squad Busters", "com.supercell.squadbusters", "game.squadbustersgame.com"),
        SupercellGame("moco", "mo.co", "com.supercell.moco", "supercell.com")
    )

    val SUPERCELL_PACKAGES: Set<String> = SUPERCELL_GAMES.map { it.packageName }.toSet()

    /**
     * Domains routed via Xbox-DNS SmartDNS DoH when Supercell/SmartDNS bypass is enabled.
     */
    val SMART_DNS_DOMAINS = listOf(
        // Supercell core, ID, Store, and all 7 games
        "supercell.com",
        "supercellid.com",
        "supercellgames.com",
        "supercell.net",
        "scstore.com",
        "sc-id.com",
        "brawlstarsgame.com",
        "brawlstars.com",
        "clashroyaleapp.com",
        "clashroyale.com",
        "clashofclans.com",
        "clash.com",
        "haydaygame.com",
        "hayday.com",
        "boombeachgame.com",
        "boombeach.com",
        "squadbustersgame.com",
        "squadbusters.com",
        "moco.game",
        "mocogame.com",
        // Companion gaming SmartDNS domains shared with desktop ZapretHub
        "deadorbit.net",
        "gravityshavings.net",
        "bungie.net",
        "wbgames.com",
        "wbplay.com",
        "wbagora.com"
    )

    /**
     * Russian banks, government portals, marketplaces and local services kept DIRECT by default.
     */
    val DEFAULT_EXCLUDED_RU_PACKAGES = setOf(
        "ru.sberbankmobile",
        "com.idamob.tinkoff.android",
        "ru.vtb24.mobilebanking.android",
        "ru.alfabank.mobile.android",
        "ru.gazprombank.android.mobilebank.app",
        "ru.raiffeisennews",
        "ru.sovcomcard.halva.v1",
        "ru.rostel", // Госуслуги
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
        "ru.beeline.services"
    )

    fun isRussianDomain(domain: String): Boolean {
        val d = domain.lowercase().trimEnd('.')
        return d.endsWith(".ru") || d.endsWith(".su") || d.endsWith(".рф") || d.endsWith(".xn--p1ai")
    }

    fun isSmartDnsDomain(domain: String): Boolean {
        val d = domain.lowercase().trimEnd('.')
        if (d.isEmpty() || d == "xbox-dns.ru") return false
        return SMART_DNS_DOMAINS.any { sfx -> d == sfx || d.endsWith(".$sfx") }
    }
}
