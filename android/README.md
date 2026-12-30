# ZapretHub Android v1.0.0

Нативное Android-приложение (**Android 10+**, Kotlin + Material 3, **без root**) для обхода DPI/ТСПУ и региональных блокировок **всех 7 игр Supercell** в один клик.

## Возможности
- **Все 7 игр Supercell (автообнаружение + SmartDNS):**
  - `Brawl Stars` (`com.supercell.brawlstars`)
  - `Clash Royale` (`com.supercell.clashroyale`)
  - `Clash of Clans` (`com.supercell.clashofclans`)
  - `Hay Day` (`com.supercell.hayday`)
  - `Boom Beach` (`com.supercell.boombeach`)
  - `Squad Busters` (`com.supercell.squadbusters`)
  - `mo.co` (`com.supercell.moco`)
  - Домены Supercell (`supercell.com`, `supercellid.com`, `brawlstarsgame.com`, `clashroyaleapp.com`, `clashofclans.com`, `haydaygame.com`, `boombeachgame.com`, `squadbustersgame.com`, `moco.game` и др.) автоматически резолвятся через шифрованный **Xbox-DNS DoH** (`https://xbox-dns.ru/dns-query`, прямые bootstrap-IP `111.88.96.54 / 111.88.96.55` с полной проверкой TLS/SNI).
- **Обход DPI без смены IP (`ciadpi` + `hev-socks5-tunnel`):**
  - Локальный `VpnService` направляет TCP-трафик через `ciadpi` (`hufrea/byedpi v0.17.3`, 3 пресета: *Авто*, *Disorder + TLSrec*, *OOB + TLSrec*).
  - Игровой UDP (не-53) проходит напрямую через `protect()` с минимальной задержкой.
  - `.ru`, `.su`, `.рф` резолвятся через **Яндекс DoH**, а российские банки, Госуслуги, Ozon, Wildberries, Яндекс, VK и Avito **по умолчанию исключены из VPN**.
- **3 режима работы:**
  - *Всё сразу: DPI + Supercell SmartDNS* (по умолчанию);
  - *Только Supercell / SmartDNS* (минимальный расход батареи, нулевая нагрузка DPI);
  - *Только DPI-обход* (YouTube / Discord / Twitch).
- **Per-App маршрутизация и поиск приложений:**
  - Режим «Все кроме исключений» или «Только выбранные» с кнопками быстрого выбора **«Все Supercell»** и **«Банки РФ»**.
- **Плитка быстрых настроек (Quick Settings Tile):** включение и выключение прямо из шторки Android.
- **Проверка Supercell DNS и помощник Private DNS:** проверка ответа Xbox-DNS DoH прямо из приложения и копирование `xbox-dns.ru` в один тап.

## Как работает внутри
```text
Android Apps (Supercell, YouTube, Discord, ...)
      │
      ▼
  VpnService TUN (198.18.0.1, DNS 198.18.0.2)
      │
      ▼
  hev-socks5-tunnel (C, MIT)
      │
      ▼
  LocalSocksDnsMux (127.0.0.1:10808)
   ├── UDP/53 (DNS)  ──► SmartDohResolver (HTTPS DoH, protect())
   │                       ├─ Supercell / игры  ──► Xbox-DNS DoH
   │                       ├─ .ru / .su / .рф   ──► Яндекс DoH
   │                       └─ Остальное         ──► Xbox-DNS / Cloudflare DoH
   ├── TCP           ──► ciadpi (127.0.0.1:10809, MIT) либо прямой protect()
   └── UDP (игры)    ──► прямой protect() DatagramSocket (низкий пинг)
```

## Сборка APK
Сборка полностью автоматизирована через GitHub Actions ([`.github/workflows/android.yml`](../.github/workflows/android.yml)): компилируются нативные `libciadpi.so` (`arm64-v8a`, `armeabi-v7a`, `x86_64`) и `libhev-socks5-tunnel.so` с выравниванием страниц `16 KB` (совместимость с Android 15/16), затем собирается `ZapretHub-Android.apk` + `.sha256`.

## Примечание про Android Private DNS
Если в настройках Android вручную задан другой *«Персональный DNS-сервер»* (DoT), он может перекрывать DNS внутри VPN. В этом случае нажмите кнопку **«Private DNS»** на главном экране — она скопирует `xbox-dns.ru` и откроет настройки сети.

## Сторонние лицензии
- [`hufrea/byedpi`](https://github.com/hufrea/byedpi) (`ciadpi` v0.17.3) — лицензия **MIT**
- [`heiher/hev-socks5-tunnel`](https://github.com/heiher/hev-socks5-tunnel) (v2.21.0) — лицензия **MIT**
