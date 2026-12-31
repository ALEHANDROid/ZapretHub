package io.github.alehandroid.zaprethub.core

import java.io.File
import java.net.Socket
import java.util.concurrent.TimeUnit
import javax.net.ssl.SNIHostName
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

/**
 * Real live ciadpi strategy auto-tuner for Russian mobile carriers (MTS, MegaFon, Beeline, T2):
 * launches each candidate strategy on an ephemeral loopback SOCKS5 port and performs an actual
 * TLS + HTTP fetch requesting >20 KB (detecting the classic TSPU 16–20 KB freeze!).
 */
object CiadpiAutoTuner {

    data class TuneResult(
        val bestPreset: DpiPreset,
        val bytesReceived: Int,
        val latencyMs: Long,
        val passedAll: Boolean,
        val log: String
    )

    private data class ProbeTarget(val ip: String, val host: String, val path: String)

    // Targets commonly throttled/frozen by TSPU that serve >16 KB payloads cleanly
    private val PROBE_TARGETS = listOf(
        ProbeTarget("www.youtube.com", "www.youtube.com", "/"),
        ProbeTarget("discord.com", "discord.com", "/login"),
        ProbeTarget("i.ytimg.com", "i.ytimg.com", "/vi/dQw4w9WgXcQ/hqdefault.jpg")
    )

    fun findBestPreset(
        ciadpiBin: File,
        workDir: File,
        onProgress: (String) -> Unit = {}
    ): TuneResult {
        if (!ciadpiBin.exists()) {
            return TuneResult(DpiPreset.AUTO_BALANCED, 0, -1, false, "libciadpi.so не найден")
        }

        val sslFactory = SSLSocketFactory.getDefault() as SSLSocketFactory
        val details = StringBuilder()
        var best: DpiPreset? = null
        var bestBytes = 0
        var bestLatency = Long.MAX_VALUE

        for (preset in DpiPreset.tunablePresets) {
            onProgress("Тестирую ${preset.displayName}...")
            val cmd = mutableListOf(
                ciadpiBin.absolutePath,
                "-i", "127.0.0.1",
                "-p", BypassConfig.LOCAL_TUNER_CIADPI_PORT.toString()
            )
            cmd.addAll(preset.args)

            var proc: Process? = null
            try {
                proc = ProcessBuilder(cmd)
                    .redirectErrorStream(true)
                    .directory(workDir)
                    .start()
                val pRef = proc
                val drainer = Thread {
                    try {
                        pRef.inputStream.bufferedReader().useLines { it.forEach { _ -> } }
                    } catch (_: Exception) {}
                }
                drainer.isDaemon = true
                drainer.start()

                Thread.sleep(200)
                if (!proc.isAlive) {
                    details.append("${preset.id}: crash\n")
                    continue
                }

                val t0 = System.currentTimeMillis()
                val got = probeOverSocks5(
                    sslFactory,
                    BypassConfig.LOCAL_TUNER_CIADPI_PORT,
                    PROBE_TARGETS[2] // ytimg jpg (~20 KB+)
                ).let { ytBytes ->
                    if (ytBytes >= 18_000) ytBytes
                    else maxOf(ytBytes, probeOverSocks5(sslFactory, BypassConfig.LOCAL_TUNER_CIADPI_PORT, PROBE_TARGETS[0]))
                }
                val dt = System.currentTimeMillis() - t0
                details.append("${preset.id}: ${got} B за ${dt} мс\n")

                if (got >= 18_000) {
                    if (best == null || dt < bestLatency) {
                        best = preset
                        bestBytes = got
                        bestLatency = dt
                    }
                    // Fast exit once a clean >18 KB response completes quickly
                    if (dt < 1800) break
                } else if (best == null && got > bestBytes) {
                    bestBytes = got
                    bestLatency = dt
                }
            } catch (_: Exception) {
                details.append("${preset.id}: err\n")
            } finally {
                try { proc?.destroy() } catch (_: Exception) {}
                try {
                    if (proc != null && !proc.waitFor(600, TimeUnit.MILLISECONDS)) {
                        proc.destroyForcibly()
                    }
                } catch (_: Exception) {}
                Thread.sleep(100)
            }
        }

        val winner = best ?: DpiPreset.AUTO_BALANCED
        return TuneResult(
            bestPreset = winner,
            bytesReceived = bestBytes,
            latencyMs = if (bestLatency == Long.MAX_VALUE) -1 else bestLatency,
            passedAll = best != null,
            log = details.toString().trim()
        )
    }

    private fun probeOverSocks5(
        sslFactory: SSLSocketFactory,
        socksPort: Int,
        target: ProbeTarget
    ): Int {
        val raw = Socket()
        var ssl: SSLSocket? = null
        return try {
            raw.soTimeout = 3500
            if (!raw.connectViaLocalSocks(socksPort, target.host, 443)) return 0

            ssl = sslFactory.createSocket(raw, target.host, 443, true) as SSLSocket
            val params = ssl.sslParameters
            params.serverNames = listOf(SNIHostName(target.host))
            params.endpointIdentificationAlgorithm = "HTTPS"
            ssl.sslParameters = params
            ssl.soTimeout = 4000
            ssl.startHandshake()

            val httpReq = "GET ${target.path} HTTP/1.1\r\nHost: ${target.host}\r\nUser-Agent: Mozilla/5.0\r\nConnection: close\r\n\r\n"
            ssl.outputStream.write(httpReq.toByteArray(Charsets.US_ASCII))
            ssl.outputStream.flush()

            HttpPayload.read(ssl.inputStream, 32_768, prefix = true)?.size ?: 0
        } catch (_: Exception) {
            0
        } finally {
            try { ssl?.close() } catch (_: Exception) {}
            try { raw.close() } catch (_: Exception) {}
        }
    }
}
