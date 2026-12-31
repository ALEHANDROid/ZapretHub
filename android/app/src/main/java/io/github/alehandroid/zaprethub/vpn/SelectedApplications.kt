package io.github.alehandroid.zaprethub.vpn

internal fun selectedApplications(
    selection: Set<String>,
    ownPackage: String,
    installed: (String) -> Boolean
): List<String> {
    val present = selection.filter { it != ownPackage && installed(it) }
    check(present.isNotEmpty()) { "Выберите хотя бы одно установленное приложение в настройках VPN." }
    return present
}
