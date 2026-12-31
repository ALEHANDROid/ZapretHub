package io.github.alehandroid.zaprethub.core

import java.io.File
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.withContext

/**
 * Пошаговая диагностика цепочки обхода.
 * Каждый метод возвращает {@link ProbeResult} с описанием этапа, успехом/неуспехом
 * и подробным сообщением для отображения в UI ("Проверить сеть").
 *
 * Все методы блокирующие — вызывать из корутины с Dispatchers.IO.
 */
class NetworkDiagnostics(
    private val nativeLibraryDir: File,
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
     * Возвращает список результатов по этапам.
     */
    suspend fun runFullProbe(): List<ProbeResult> {
        val results = mutableListOf<ProbeResult>()
        val mode = prefs.bypassMode

        results.add(probeDohDirect(DohProvider.XBOX_DNS, "gamea.brawlstarsgame.com"))
        results.add(probeDohDirect(DohProvider.COMSS_DNS, "auth.riotgames.com"))
        results.add(probeDohDirect(DohProvider.CLOUDFLARE, "api.epicgames.dev"))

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

    private suspend fun probeDohDirect(provider: DohProvider, domain: String): ProbeResult {
        return withContext(kotlinx.coroutines.Dispatchers.IO) {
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

    private suspend fun probeCiadpiBinary(): ProbeResult {
        return withContext(kotlinx.coroutines.Dispatchers.IO) {
            ProbeResult(
                stage = "ciadpi (DPI-обход)",
                ok = File(nativeLibraryDir, "libciadpi.so").canExecute(),
                message = "Проверка исполняемого файла ciadpi",
                detail = null
            )
        }
    }

    private suspend fun probeUsqueAvailable(): ProbeResult {
        return withContext(kotlinx.coroutines.Dispatchers.IO) {
            ProbeResult(
                stage = "WARP MASQUE h2 (usque)",
                ok = File(nativeLibraryDir, "libusque.so").canExecute(),
                message = "Проверка исполняемого файла usque",
                detail = null
            )
        }
    }

    private suspend fun probeSingBoxAvailable(): ProbeResult {
        return withContext(kotlinx.coroutines.Dispatchers.IO) {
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
            ProbeResult(
                stage = "sing-box (Анти-БС)",
                ok = true,
                message = "ссылка валидна",
                detail = uri.substringBefore('#')
            )
        }
    }

    private suspend fun probeSmartDnsAvailable(): ProbeResult {
        return withContext(kotlinx.coroutines.Dispatchers.IO) {
            val defaultProvider = prefs.defaultDoh
            var ok = false
            var msg = "все DoH недоступны"

            for (p in listOf(defaultProvider, DohProvider.XBOX_DNS, DohProvider.COMSS_DNS, DohProvider.CLOUDFLARE)) {
                val ips = smartDohResolver.probeIpv4("supercell.com", p, viaSocksPort = 0)
                if (ips.isNotEmpty()) {
                    ok = true
                    msg = "OK через ${p.displayName} (${ips.firstOrNull()})"
                    break
                }
            }

            ProbeResult(stage = "SmartDNS (DoH)", ok = ok, message = msg, detail = null)
        }
    }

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
