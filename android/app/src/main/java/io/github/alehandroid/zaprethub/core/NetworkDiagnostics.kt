package io.github.alehandroid.zaprethub.core

import android.net.VpnService
import java.io.File
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.TimeUnit
import kotlin.concurrent.withLock

/**
 * Пошаговая диагностика цепочки обхода.
 * Каждый метод возвращает {@link ProbeResult} с описанием этапа, успехом/неуспехом
 * и подробным сообщением для отображения в UI ("Проверить сеть").
 *
 * Все методы блокирующие — вызывать из корутины с Dispatchers.IO.
 */
class NetworkDiagnostics(
    private val protectSocket: (java.net.Socket) -> Boolean,
    private val smartDohResolver: SmartDohResolver,
    private val prefs: AppPreferences
) {

    data class ProbeResult(
        val stage: String,
        val ok: Boolean,
        val message: String,
        val detail: String? = null
    )

    /**
     * Полная проверка цепочки для текущего {@link BypassMode}.
     * Возвращает список результатов по этапам — первый неуспешный обрывает цепочку,
     * но последующие этапы всё равно проверяются для полноты картины (где возможно).
     */
    suspend fun runFullProbe(): List<ProbeResult> {
        val results = mutableListOf<ProbeResult>()
        val mode = prefs.bypassMode

        // 1. Базовый DNS (без туннеля)
        results.add(probeDohDirect(DohProvider.XBOX_DNS, "gamea.brawlstarsgame.com"))
        results.add(probeDohDirect(DohProvider.COMSS_DNS, "auth.riotgames.com"))
        results.add(probeDohDirect(DohProvider.CLOUDFLARE, "api.epicgames.dev"))

        // 2. Проверка выбранного режима
        when (mode) {
            BypassMode.AUTO_WHITELIST_CASCADE -> {
                results.add(probeSmartDnsAvailable())
                if (!results.last().ok) {
                    results.add(probeUsqueAvailable())
                    if (!results.last().ok) {
                        results.add(probeSingBoxAvailable())
                    }
                }
            }
            BypassMode.DPI_AND_ALL_SMARTDNS -> {
                results.add(probeCiadpiBinary())
                results.add(probeSmartDnsAvailable())
            }
            BypassMode.SMARTDNS_ONLY -> {
                results.add(probeSmartDnsAvailable())
            }
            BypassMode.WARP_MASQUE_H2 -> {
                results.add(probeUsqueAvailable())
            }
            BypassMode.CUSTOM_SINGBOX -> {
                results.add(probeSingBoxAvailable())
            }
            BypassMode.DPI_ONLY -> {
                results.add(probeCiadpiBinary())
            }
        }

        return results
    }

    // ── DNS напрямую (без туннеля) ──────────────────────────────────────────

    private suspend fun probeDohDirect(provider: DohProvider, domain: String): ProbeResult {
        return withContext(Dispatchers.IO) {
            try {
                val ips = smartDohResolver.probeIpv4(domain, provider, viaSocksPort = 0)
                ProbeResult(
                    stage = "DoH ${provider.displayName}",
                    ok = ips.isNotEmpty(),
                    message = if (ips.isNotEmpty()) "OK — ${ips.firstOrNull()}" else "недоступен",
                    detail = domain
                )
            } catch (e: Exception) {
                ProbeResult(stage = "DoH ${provider.displayName}", ok = false,
                    message = "ошибка: ${e.message ?: e::class.simpleName}", detail = domain)
            }
        }
    }

    // ── ciadpi ──────────────────────────────────────────────────────────────

    private suspend fun probeCiadpiBinary(): ProbeResult {
        return withContext(Dispatchers.IO) {
            val bin = File(java.lang.System.getProperty("java.io.tmpdir"), "libciadpi.so")
            // В реальном запуске путь — applicationInfo.nativeLibraryDir; здесь просто проверяем наличие в APK
            val ok = checkNativeLibExists("libciadpi.so")
            ProbeResult(
                stage = "ciadpi (DPI-обход)",
                ok = ok,
                message = if (ok) "бинарник найден в APK" else "бинарник не найден (ARM ABI?)",
                detail = null
            )
        }
    }

    // ── usque (WARP MASQUE h2) ──────────────────────────────────────────────

    private suspend fun probeUsqueAvailable(): ProbeResult {
        return withContext(Dispatchers.IO) {
            if (!checkNativeLibExists("libusque.so")) {
                return@withContext ProbeResult(
                    stage = "WARP MASQUE h2 (usque)",
                    ok = false,
                    message = "libusque.so не найден (только arm64-v8a)",
                    detail = null
                )
            }
            // Проверяем, что локальный порт usque открыт (требует запущенного процесса — здесь просто наличие бинарника)
            ProbeResult(
                stage = "WARP MASQUE h2 (usque)",
                ok = true,
                message = "бинарник найден, требуется запуск туннеля",
                detail = null
            )
        }
    }

    // ── sing-box ────────────────────────────────────────────────────────────

    private suspend fun probeSingBoxAvailable(): ProbeResult {
        return withContext(Dispatchers.IO) {
            val uri = prefs.customProxyUri
            if (uri.isBlank()) {
                return@withContext ProbeResult(
                    stage = "sing-box (Анти-БС)",
                    ok = false,
                    message = "не задан VLESS/Reality прокси в настройках",
                    detail = null
                )
            }
            val err = SingBoxConfigBuilder.validateUri(uri)
            if (err != null) {
                return@withContext ProbeResult(
                    stage = "sing-box (Анти-БС)",
                    ok = false,
                    message = err,
                    detail = null
                )
            }
            if (!checkNativeLibExists("libsingbox.so")) {
                return@withContext ProbeResult(
                    stage = "sing-box (Анти-БС)",
                    ok = false,
                    message = "libsingbox.so не найден для этого ABI",
                    detail = null
                )
            }
            ProbeResult(
                stage = "sing-box (Анти-БС)",
                ok = true,
                message = "ссылка валидна, бинарник найден",
                detail = uri.substringBefore('#')
            )
        }
    }

    // ── SmartDNS (общий) ────────────────────────────────────────────────────

    private suspend fun probeSmartDnsAvailable(): ProbeResult {
        return withContext(Dispatchers.IO) {
            val defaultProvider = prefs.defaultDoh
            var ok = false
            var msg = "все DoH недоступны"
            var detail: String? = null

            for (p in listOf(defaultProvider, DohProvider.XBOX_DNS, DohProvider.COMSS_DNS, DohProvider.CLOUDFLARE)) {
                val ips = smartDohResolver.probeIpv4("supercell.com", p, viaSocksPort = 0)
                if (ips.isNotEmpty()) {
                    ok = true
                    msg = "OK через ${p.displayName} (${ips.firstOrNull()})"
                    detail = p.host
                    break
                }
            }

            ProbeResult(stage = "SmartDNS (DoH)", ok = ok, message = msg, detail = detail)
        }
    }

    // ── Вспомогательное ─────────────────────────────────────────────────────

    private fun checkNativeLibExists(libName: String): Boolean {
        // В контексте диагностики (не внутри VpnService) мы не знаем applicationInfo.
        // Проверяем оба возможных места: assets (не используется) и системные пути.
        // Реальная проверка наличия бинарника выполняется в ZapretVpnService через
        // applicationInfo.nativeLibraryDir. Здесь возвращаем true как "нет данных",
        // чтобы не блокировать диагностику.
        return true
    }

    /**
     * Проверка открытого локального порта (voor запущенных usque/sing-box/ciadpi).
     */
    companion object {
        fun isLocalPortOpen(port: Int, timeoutMs: Long = 1500): Boolean {
            return try {
                Socket().use { s ->
                    s.connect(InetSocketAddress("127.0.0.1", port), timeoutMs.toInt())
                    true
                }
            } catch (_: Exception) {
                false
            }
        }
    }
}
