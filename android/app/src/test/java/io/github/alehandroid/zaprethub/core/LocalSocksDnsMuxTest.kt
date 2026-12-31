package io.github.alehandroid.zaprethub.core

import org.junit.jupiter.api.Test

class LocalSocksDnsMuxTest {
    @Test
    fun `accepts SOCKS5 greeting on the IPv4 address used by hev`() {
        val mux = LocalSocksDnsMux(
            listenPort = 0,
            tcpUpstreamPort = 0,
            udpUpstreamPort = 0,
            dohResolver = SmartDohResolver(
                protectSocket = { false },
                smartDnsEnabled = { false },
                smartDnsScope = { SmartDnsScope.ALL_NON_RU },
                defaultProvider = { DohProvider.XBOX_DNS }
            ),
            protectTcp = { false },
            protectUdp = { false }
        )
        try {
            mux.start()
            mux.verifyLocalHandshake()
        } finally {
            mux.stop()
        }
    }
}
