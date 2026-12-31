# ZapretHub Android v1.7.1

[Официальные сборки Windows и Android](https://github.com/ALEHANDROid/ZapretHub/releases/latest) публикуются вместе. Для телефона скачайте `ZapretHub-Android.apk`.

## Проверка подключения

После запуска главный экран показывает длительность сеанса, суммарную скорость передачи и результат проверки DNS и HTTPS. Задержка включает установку TLS и получение ответа Cloudflare через локальный SOCKS5. Проверка DNS запрашивает example.com через активный резолвер. Недоступность одного контрольного сервиса не доказывает сбой всей сети.

Если VPN сразу выключился, откройте приложение снова и нажмите **Поделиться отчётом**. В системном меню выберите получателя. В отчёте остаются последние 14 событий, версия приложения, API Android и архитектура процессора. Адреса серверов, ключи и список установленных приложений в него не включаются.

При смене основной сети приложение ждёт 1,5 секунды и пересоздаёт туннель. Возможен краткий перерыв связи. Если после изменения профиля DPI или провайдера DNS запуск завершится ошибкой, приложение один раз повторит запуск с ранее проверенной парой настроек того же режима.

Для тестирования сборки из ветки main откройте [Android CI](https://github.com/ALEHANDROid/ZapretHub/actions/workflows/android.yml) и скачайте артефакт **ZapretHub-Android-debug**. Распакуйте ZIP и установите APK. Тестовая версия устанавливается отдельно и имеет собственные настройки. Одновременно включайте только одну версию VPN.


Нативное Android-приложение (**Android 10+**, Kotlin + Material 3, **без root**) для универсального обхода DPI/ТСПУ, региональных ограничений **абсолютно всех игр с блоком по региону `RU`** и работы с мобильными сетями вплоть до жёстких белых списков.

## Возможности `v1.1.0`
- **Универсальный SmartDNS (`ALL_NON_RU` по умолчанию):**
  - В отличие от `v1.0.0`, через каскад SmartDNS DoH идут **все домены, кроме `.ru`, `.su`, `.рф`**. Это автоматически покрывает не только 7 игр Supercell, а **любую игру и игровой лаунчер**, использующий DNS-геоблокировку по региону `RU`.
  - Автоматический failover DNS-over-HTTPS: **свой DoH → выбранный → Xbox-DNS (`111.88.96.54`) → Comss.one (`195.133.25.16`) → Cloudflare (`1.1.1.1`)**. При активном туннеле (`usque` / `sing-box`) DoH-запросы туннелируются прямо через SOCKS5.
  - `.ru`, `.su`, `.рф` остаются на **Яндекс DoH**, а банки РФ, Госуслуги, Ozon, Wildberries, Яндекс, VK и Avito **по умолчанию исключены из VPN**.
  - Автоматическое определение **27 популярных игр и платформ** (Supercell ×7, Riot Wild Rift / TFT / LoR, Epic Fortnite / Store, Activision CoD Mobile / Warzone, Blizzard Hearthstone / Diablo Immortal / Warcraft Rumble, EA FC Mobile, Roblox, Minecraft, Xbox App, PS App / Remote Play, WB Games, Pokémon GO, Steam).
- **Автокаскад Анти-БС (`AUTO_WHITELIST_CASCADE`, по умолчанию):**
  1. **DPI (`ciadpi`) + универсальный SmartDNS** — минимальная задержка (игровой UDP идёт напрямую через `protect()`), лучшее решение на обычных сетях.
  2. **Встроенный Cloudflare WARP MASQUE HTTP/2 (`usque v5.0.0`, `arm64-v8a`, MIT)** — если SmartDNS заблокирован оператором, автоматически поднимает полный TCP+UDP не-RU туннель (`SOCKS5 UDP ASSOCIATE` + туннелированный DoH).
  3. **Встроенный `sing-box v1.14.12` (GPLv3)** — поддержка пользовательских профилей **`vless://` (Reality, TLS, WS, gRPC, HTTPUpgrade, HTTP/2)**, `trojan://`, `ss://`, `socks5://`, `http://`/`https://`, переопределение TLS **SNI** (например, разрешённый RU-SNI для CDN/Reality) и **TLS fragmentation** (`fragment` + `record_fragment` для обычного TLS).
- **Честно про жёсткие белые списки мобильных операторов:**
  - Если оператор сбрасывает **все** не-RU IP-адреса и пропускает только разрешённый список SNI/IP, **ни `ciadpi`, ни обычный SmartDNS физически не смогут пробить такой фильтр**.
  - В этом случае приложение честно уведомляет об обнаружении белого списка и предлагает подключить **свой доступный релей** (`VLESS + Reality` с разрешённым RU-SNI или CDN WS/gRPC) в разделе *Настройки → «Анти-БС / Прокси»*.
- **6 режимов работы:**
  - *Автокаскад Анти-БС: DPI+SmartDNS → WARP h2 → sing-box* (по умолчанию);
  - *DPI (`ciadpi`) + универсальный SmartDNS*;
  - *Только SmartDNS* (минимальный расход батареи);
  - *WARP MASQUE h2 (`usque`, полный TCP+UDP, `arm64`)*;
  - *Свой прокси `sing-box` (жёсткий белый список)*;
  - *Только DPI-обход* (YouTube / Discord / Twitch).
- **Per-App маршрутизация, поиск, Quick Settings Tile, проверка сети и Private DNS.**

## Как работает внутри
```text
Android Apps (любые игры с RU-блоком, YouTube, Discord, ...)
      │
      ▼
  VpnService TUN (198.18.0.1, DNS 198.18.0.2)
      │
      ▼
  hev-socks5-tunnel (C, MIT)
      │
      ▼
  LocalSocksDnsMux (127.0.0.1:10808)
   ├── UDP/53 (DNS)  ──► SmartDohResolver (HTTPS DoH, direct либо через SOCKS5)
   │                       ├─ Все не-.ru / игры ──► Custom → Xbox-DNS → Comss → CF
   │                       └─ .ru / .su / .рф   ──► Яндекс DoH
   ├── TCP           ──► ciadpi (:10809) | usque (:10810) | sing-box (:10811) | direct
   └── UDP (игры)    ──► direct protect()  | SOCKS5 UDP ASSOCIATE (:10810 / :10811)
```

## Сборка APK
Сборка полностью автоматизирована через GitHub Actions ([`.github/workflows/android.yml`](../.github/workflows/android.yml)): компилируются `libciadpi.so` и `libhev-socks5-tunnel.so` (с поддержкой страниц `16 KB`), а также загружаются с проверкой `SHA-256` официальные `libusque.so` (`arm64-v8a`, MIT) и `libsingbox.so` (`arm64-v8a`, `armeabi-v7a`, `x86_64`, GPLv3).

## Секреты GitHub Actions для релиза

Для подписи релизного APK требуются следующие секреты в настройках репозитория
(Settings → Secrets and variables → Actions):

| Секрет | Описание |
|--------|----------|
| `ANDROID_KEYSTORE_BASE64` | Base64-кодированный keystore (`.jks`) для подписи APK |
| `ANDROID_KEYSTORE_PASSWORD` | Пароль от keystore |
| `ANDROID_KEY_ALIAS` | Алиас ключа в keystore |
| `ANDROID_KEY_PASSWORD` | Пароль от ключа (key password) |

Также необходим **repository variable**:

| Переменная | Описание |
|------------|----------|
| `ANDROID_CERT_SHA256` | SHA-256 отпечаток сертификата keystore (для верификации в CI) |

Если секреты не заданы, APK подписывается отладочным debug-ключом CI — такое
приложение **нельзя** обновить поверх предыдущей версии без переустановки.
Для генерации keystore выполните:

```powershell
.\android\generate-keystore.ps1
```

Подробная инструкция: `android/RELEASE_SETUP.md`.

## Примечание про Android Private DNS
Если в настройках Android вручную задан *«Персональный DNS-сервер»* (DoT), он может перекрывать DNS внутри VPN. Кнопка **«Private DNS»** копирует `xbox-dns.ru` и открывает настройки сети.

## Сторонние лицензии
- [`hufrea/byedpi`](https://github.com/hufrea/byedpi) (`ciadpi` v0.17.3) — лицензия **MIT**
- [`heiher/hev-socks5-tunnel`](https://github.com/heiher/hev-socks5-tunnel) (v2.21.0) — лицензия **MIT**
- [`Diniboy1123/usque`](https://github.com/Diniboy1123/usque) (v5.0.0, `arm64-v8a`) — лицензия **MIT**
- [`SagerNet/sing-box`](https://github.com/SagerNet/sing-box) (v1.14.12) — лицензия **GPLv3**

### sing-box (GPLv3) — уведомление и предоставление исходников

sing-box распространяется под GNU General Public License v3.0. Полный текст
лицензии см. в файле `android/LICENSE.singbox`.

В соответствии с разделом 6 GPLv3, если вы получили бинарный файл
`libsingbox.so` в составе ZapretHub Android, вы можете запросить полный
соответствующий исходный код sing-box v1.14.12 на физическом носителе по
разумной себестоимости доставки. Подробности — в файле
`android/NOTICE.singbox`.

Исходный код sing-box: https://github.com/SagerNet/sing-box (тег v1.14.12).
Запрос исходников направляйте через Issue в репозитории ZapretHub:
https://github.com/ALEHANDROid/ZapretHub/issues

Предложение действительно в течение 3 лет с момента первой публикации
соответствующего релиза ZapretHub Android.

