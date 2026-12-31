package io.github.alehandroid.zaprethub.vpn

import io.github.alehandroid.zaprethub.core.BypassConfig

internal fun buildHevYaml(includeIpv6: Boolean): String = buildString {
    append("tunnel:\n")
    append("  name: tun0\n")
    append("  mtu: ").append(BypassConfig.TUN_MTU).append("\n")
    append("  multi-queue: false\n")
    append("  ipv4: ").append(BypassConfig.TUN_IPV4).append("\n")
    if (includeIpv6) {
        append("  ipv6: '").append(BypassConfig.TUN_IPV6).append("'\n")
    }
    append("  icmp: 'off'\n\n")
    append("socks5:\n")
    append("  port: ").append(BypassConfig.LOCAL_SOCKS_MUX_PORT).append("\n")
    append("  address: 127.0.0.1\n")
    append("  udp: 'udp'\n\n")
    append("misc:\n")
    append("  task-stack-size: 86016\n")
    append("  tcp-buffer-size: 65536\n")
    append("  udp-recv-buffer-size: 524288\n")
    append("  connect-timeout: 10000\n")
    append("  tcp-read-write-timeout: 300000\n")
    append("  udp-read-write-timeout: 60000\n")
    append("  log-level: warn\n")
}
