# ZapretHub Android v1.7.1

[Скачать Android 1.7.1 Preview](https://github.com/ALEHANDROid/ZapretHub/releases/download/v1.7.1/ZapretHub-Android-debug.apk) · [Общий выпуск для Windows и Android](https://github.com/ALEHANDROid/ZapretHub/releases/tag/v1.7.1)

## Проверка подключения

После запуска главный экран показывает длительность сеанса, суммарную скорость передачи и результат проверки DNS и HTTPS. Задержка включает установку TLS и получение ответа Cloudflare через локальный SOCKS5. Проверка DNS запрашивает example.com через активный резолвер. Недоступность одного контрольного сервиса не доказывает сбой всей сети.

Если VPN сразу выключился, откройте приложение снова и нажмите **Поделиться отчётом**. В системном меню выберите получателя. В отчёте остаются последние 14 событий, версия приложения, API Android и архитектура процессора. Адреса серверов, ключи и список установленных приложений в него не включаются.

При смене основной сети приложение ждёт 1,5 секунды и пересоздаёт туннель. Возможен краткий перерыв связи. Если после изменения профиля DPI или провайдера DNS запуск завершится ошибкой, приложение один раз повторит запуск с ранее проверенной парой настроек того же режима.

Для тестирования сборки из ветки main откройте [Android CI](https://github.com/ALEHANDROid/ZapretHub/actions/workflows/android.yml) и скачайте артефакт **ZapretHub-Android-debug**. Распакуйте ZIP и установите APK. Тестовая версия устанавливается отдельно и имеет собственные настройки. Одновременно включайте только одну версию VPN.


## Режимы

Android 10 и новее, без root. Приложение использует системную службу VPN. В настройках можно выбрать приложения, задать исключения и настроить DNS.

| Режим | Назначение |
|---|---|
| Автоматический | Проверяет доступность DNS и выбирает доступный способ подключения |
| DPI + SmartDNS | Совмещает локальную обработку трафика с DNS по HTTPS |
| Только SmartDNS | Обрабатывает DNS без дополнительного прокси |
| WARP | Использует usque на устройствах arm64-v8a |
| Свой прокси | Использует профиль sing-box из настроек |
| Только DPI | Отключает SmartDNS |

Доступность сервисов зависит от сети и выбранного режима. При ошибке подключения сначала проверьте, выдано ли разрешение VPN и есть ли выбранные приложения на устройстве.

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

Стабильный выпуск требует постоянного ключа подписи. Предварительные APK подписаны отладочным ключом. [Подпись и публикация](RELEASE_SETUP.md).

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

