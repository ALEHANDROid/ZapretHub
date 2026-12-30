# ZapretHub v1.6.2

Лёгкое автономное нативное приложение (**Windows 10/11 x64**, `.NET 10 WPF`, без Electron и сторонних NuGet-зависимостей) для обхода DPI/ТСПУ, DNS-перехвата и региональных ограничений в один клик.

> **📖 [Подробное руководство по настройке со скриншотами всех вкладок («Расширенный» режим)](docs/GUIDE.md)**

<p align="center">
  <img src="docs/images/01-simple.png" alt="ZapretHub v1.6.2 — Простой режим" width="320" />
</p>

## Возможности
- **Простой режим (по умолчанию):** одна большая кнопка **«ВКЛЮЧИТЬ»** автоматически:
  - применяет Golden Profile для `zapret2` (`general (EXP)`, `IPSet=none`, `GameFilter=udp`, списки игр и стриминга, исключения Bungie/Marathon, профиль Back 4 Blood);
  - проверяет и включает зашифрованный **Xbox-DNS DoH** (`111.88.96.54 / 111.88.96.55`, `https://xbox-dns.ru/dns-query`) против подмены UDP/53;
  - запускает **Smart Geo-Bypass Split-PAC + On-Demand Router**: на старте тихо работает встроенный `usque HTTP/2` (без окна Psiphon и без автооткрытия браузера), а при открытии **`kick.com` (`slots/casino`), `miro.com`, `openai.com`/`chatgpt.com`, `deepl.com`, `notion.so`, `netflix.com`, `instagram.com`** локальный HTTP/CONNECT-маршрутизатор автоматически переключает эти домены на **скрытый `usque → psiphon3.exe`** (окно Psiphon **никогда** не появляется!). Видеопоток `1080p60` (`stream.kick.com`, `*.live-video.net`), YouTube 4K, Twitch, Discord, `.ru`/`.su`/`.рф` и все игры всегда идут **напрямую** на полной скорости;
  - автоматически проверяет новые версии **ZapretHub** на GitHub (HTTPS + обязательный SHA-256 + Zip-Slip).
  - оптимизирован под минимальную нагрузку (`v1.5.5`): `0` опросных потоков IPC (`RegisterWaitForSingleObject`), вынос проверок в `Task.Run`, замороженные кисти WPF, `[GeneratedRegex]`, потоковый `File.ReadLines`, переиспользуемый `HttpClient`, защита от deadlock в логах Tor и неблокирующий GC при сворачивании в трей.
  - проверяет статус в 3 понятных категориях (*Видео и стримы*, *Онлайн-игры*, *Веб-сайты и сервисы*) и показывает авто-баннер при проблемах с обнаруженными играми.
- **Автоматический игровой туннель AWS EU / EA (`v1.6.1`):**
  - При запуске от имени администратора автоматически обнаруживает установленные **Fortnite / Battlefield / Apex Legends** и поднимает встроенный `usque.exe nativetun --http2` через официальный `wintun.dll` (WireGuard LLC) с маршрутами `ActiveStore` **только** на компактный список подсетей AWS EU EC2 и EA (`zapret/lists/ipset-game-eu.txt`, без `0.0.0.0/0` и без Akamai `2.16.0.0/13`).
  - Решает **Ошибку #5** в **Fortnite** (и обрывы игрового UDP до **Battlefield 6 Portal**), когда ТСПУ режет UDP на AWS `18.156.0.0/14` после `EncryptionAck` + `Challenge`. Весь остальной трафик (`.ru`, банки, YouTube, Discord, Steam, Twitch, Akamai, Marathon, Back 4 Blood) идёт напрямую. Управление и статус — во вкладке *Расширенный → Мои игры*.
- **Автоматические права администратора и тихий автозапуск (`v1.6.2`):**
  - `ZapretHub.exe` автоматически запрашивает повышение прав UAC (`requireAdministrator` в `app.manifest`), поэтому все службы (`zapret`/`WinDivert`), DoH и игровой туннель работают сразу без повторных перезапусков.
  - Чекбокс **«Автозапуск с Windows»** создаёт задачу в **Планировщике заданий Windows** (`ZapretHub`, `HighestAvailable`, `--minimized`) — тихий старт в трей при входе в систему без окна UAC (устаревший ключ `HKCU\...\Run` очищается автоматически).
- **Тихий запуск и скрытая смена региона без окна Psiphon (`v1.6.2`):**
  - Окно **Psiphon 3** скрывается полностью и при ручной кнопке **«🌍 Смена региона (Psiphon)»**, и при автоматическом переключении на не-RU выход при открытии **`kick.com` (`slots/casino`)**. Выбор страны доступен прямо во вкладке *Расширенный → Спасение (Tor)*.
  - При старте ZapretHub браузер не открывается (официальный `psiphon3.exe` запускается только по требованию — при открытии гео-сайта или нажатии «Смена региона»). Для полностью headless-режима без единого обращения к `psiphon3.exe` можно положить собственный `psiphon-tunnel-core.exe` + `data\psiphon.config`.
- **Установка на ПК (`v1.6.0`–`v1.6.2`):**
  - Прямо из **portable** в простом режиме нажмите **«⬇ Установить на ПК»** — ZapretHub установится в `C:\Program Files\ZapretHub`, перенесёт настройки и ключи в `%LocalAppData%\ZapretHub\`, создаст ярлыки в меню «Пуск» и на Рабочем столе, добавит запись в «Приложения и возможности» и перепривяжет службы `zapret` / `WinDivert`.
  - Также поддерживаются CLI-флаги `--install [--desktop] [--autostart]`, `--uninstall [--quiet]`, `--autostart-on`, `--autostart-off`, `--minimized` и готовый скрипт [`installer/ZapretHub.iss`](installer/ZapretHub.iss) для Inno Setup 6.
- **Автоперепривязка служб при переносе папки:** если перенести `ZapretHub-Portable` в другую директорию, при старте с правами администратора службы `zapret` и драйвер ядра `WinDivert` автоматически пересоздаются на новый путь.
- **Расширенный режим (8 вкладок):**
  - *Обзор*, *Стратегии и тесты* (`general*.bat`, история отчётов, запуск `test zapret.ps1`);
  - *Настройки zapret* (`IPSet loaded/any/none`, проверка CIDR, `GameFilter`, `YouTube WS`, фейк-пакеты, автообновление ядра `zapret2` с SHA-256 и оффлайн `.zip`);
  - *Списки и игры* (редактор hostlist/ipset, автопоиск и исправление пересечений, бэкапы);
  - *Мои игры* (автосканирование Steam/Epic/EA/Roblox/Marathon/Back 4 Blood/BF6/Fortnite, детектор геоблока `HTTP 451` и конфликтов `NRPT/VPN`, проверка портов и DNS, исправление в 1 клик);
  - *Диагностика* (живой тест с детектором **FREEZE 16–20 КБ**, сканер системных конфликтов и NRPT, проверка DNS/DoH и откат, **кнопка «Скопировать отчёт (без личных данных)»** и переход к шаблонам Issue);
  - *Гибрид / VPN* (Cloudflare WARP Proxy/DoH/MASQUE `h2-only`, обнаружение AmneziaVPN/OpenVPN, Split-Proxy `sing-box` с DPAPI-шифрованием URI);
  - *Спасение (Tor)* (автокаскад восстановления, встроенный Tor с Snowflake/obfs4/meek/webtunnel, Kick Smart Split-PAC, Psiphon, opt-in подписки, оффлайн-справочник).
- **Резервное расширение:** в [`extensions/kick-bypass/`](extensions/kick-bypass/) лежит лёгкое открытое MV3-расширение (без сторонних серверов и обфускации) для прямых эфиров Kick без Psiphon. При включённом ZapretHub v1.5.1 его установка не требуется.

## Android-версия (все игры + Анти-БС + DPI)
В папке [`android/`](android/) добавлена мобильная версия **ZapretHub Android v1.1.0** (Kotlin + Material 3, Android 10+, **без root**):
- **Обход региональной блокировки абсолютно всех игр с блоком по региону `RU`** (по умолчанию режим `ALL_NON_RU`: все домены, кроме `.ru`/`.su`/`.рф`, идут через failover **свой DoH → Xbox-DNS → Comss.one → Cloudflare**; автоопределение 27 популярных игр, включая Supercell ×7, Riot, Epic/Fortnite, Activision, Blizzard, EA, Roblox, Xbox, PS, WB, Pokémon GO, Steam).
- **Автокаскад Анти-БС:** `ciadpi` + SmartDNS → встроенный **`usque v5.0.0` (Cloudflare WARP MASQUE HTTP/2, MIT, `arm64-v8a`, TCP+UDP)** → пользовательский **`sing-box v1.14.12` (GPLv3: `VLESS/Reality/WS/gRPC/HTTPUpgrade`, `Trojan`, `SS`, `SOCKS5`, `HTTP`, переопределение SNI и TLS-фрагментация)** для прохождения жёстких белых списков мобильных операторов через доступный релей.
- **Per-App маршрутизация** (российские банки, Госуслуги, Ozon/WB, `.ru` автоматически идут напрямую), плитка быстрых настроек в шторке и многоуровневая проверка сети прямо из приложения.
- Автоматическая сборка APK в GitHub Actions: [`.github/workflows/android.yml`](.github/workflows/android.yml) (артефакт `ZapretHub-Android.apk` и релизы по тегам `android-v*.*.*`). Подробнее — в [`android/README.md`](android/README.md).

## Готовая сборка
Скачайте `ZapretHub-Portable.zip` из раздела **Releases** (включает self-contained `.NET 10`, `zapret2`, `Tor Expert Bundle + lyrebird`, официальный `psiphon3.exe`, портативный `usque.exe` и `extensions/kick-bypass/`).

## Сборка из исходников
```powershell
dotnet publish src\ZapretHub\ZapretHub.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```
Для работы без встраивания runtime можно собрать framework-dependent `.exe`:
```powershell
dotnet build src\ZapretHub\ZapretHub.csproj -c Release
```

## Сторонние компоненты
В портативной сборке используются официальные сторонние проекты (не включены в историю Git):
- [zapret](https://github.com/bol-van/zapret) / [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) и `WinDivert`
- [Tor Expert Bundle](https://www.torproject.org/download/tor/)
- [Psiphon 3](https://psiphon.ca/)
- [Diniboy1123/usque](https://github.com/Diniboy1123/usque) v5.0.0 — лицензия **MIT** (`core/usque-LICENSE.txt`)
- [Wintun](https://www.wintun.net/) v0.14.1 (`core/wintun.dll`, unaltered official binary signed by WireGuard LLC) — Prebuilt Binaries License (`core/wintun-LICENSE.txt`, © 2018–2021 WireGuard LLC)

## Прозрачность и обратная связь
- **Воспроизводимая сборка (CI):** каждый тег `v*.*.*` автоматически собирает `ZapretHub.exe` и `ZapretHub.exe.sha256` через GitHub Actions (`.github/workflows/release.yml`).
- **Сообщить о проблеме / предложить домен или профиль игры:** [GitHub Issues](https://github.com/ALEHANDROid/ZapretHub/issues/new/choose) (шаблоны с обезличенным отчётом из вкладки *Диагностика*).
- **Вопросы и обсуждения:** [GitHub Discussions](https://github.com/ALEHANDROid/ZapretHub/discussions).
