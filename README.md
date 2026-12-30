# ZapretHub v1.6.0

Лёгкое автономное нативное приложение (**Windows 10/11 x64**, `.NET 10 WPF`, без Electron и сторонних NuGet-зависимостей) для обхода DPI/ТСПУ, DNS-перехвата и региональных ограничений в один клик.

> **📖 [Подробное руководство по настройке со скриншотами всех вкладок («Расширенный» режим)](docs/GUIDE.md)**

<p align="center">
  <img src="docs/images/01-simple.png" alt="ZapretHub v1.6.0 — Простой режим" width="320" />
</p>

## Возможности
- **Простой режим (по умолчанию):** одна большая кнопка **«ВКЛЮЧИТЬ»** автоматически:
  - применяет Golden Profile для `zapret2` (`general (EXP)`, `IPSet=none`, `GameFilter=udp`, списки игр и стриминга, исключения Bungie/Marathon, профиль Back 4 Blood);
  - проверяет и включает зашифрованный **Xbox-DNS DoH** (`111.88.96.54 / 111.88.96.55`, `https://xbox-dns.ru/dns-query`) против подмены UDP/53;
  - запускает **Smart Geo-Bypass Split-PAC** (цепочка **`встроенный usque HTTP/2 → скрытый psiphon3.exe`**, либо полностью headless **`psiphon-tunnel-core` + `data\psiphon.config`** в BYOC-режиме; без всплывающего окна Psiphon и без отдельной установки WARP) — открывает **Kick (`slots/casino`, VOD), Miro, OpenAI/ChatGPT, Claude/Anthropic, Gemini, Notion, Canva, Perplexity, Grok, Cursor, ElevenLabs, DeepL, Spotify, Patreon, Netflix, Instagram**, при этом видеопоток `1080p60` (`stream.kick.com`, `*.live-video.net`), YouTube 4K, Twitch, Discord, `.ru` и все игры идут **напрямую** на полной скорости;
  - автоматически проверяет новые версии **ZapretHub** на GitHub (HTTPS + обязательный SHA-256 + Zip-Slip).
  - оптимизирован под минимальную нагрузку (`v1.5.5`): `0` опросных потоков IPC (`RegisterWaitForSingleObject`), вынос проверок в `Task.Run`, замороженные кисти WPF, `[GeneratedRegex]`, потоковый `File.ReadLines`, переиспользуемый `HttpClient`, защита от deadlock в логах Tor и неблокирующий GC при сворачивании в трей.
  - проверяет статус в 3 понятных категориях (*Видео и стримы*, *Онлайн-игры*, *Веб-сайты и сервисы*) и показывает авто-баннер при проблемах с обнаруженными играми.
- **Установка на ПК и автозапуск (`v1.6.0`):**
  - Прямо из **portable** в простом режиме нажмите **«⬇ Установить на ПК»** — ZapretHub установится в `C:\Program Files\ZapretHub`, перенесёт настройки и ключи в `%LocalAppData%\ZapretHub\`, создаст ярлыки в меню «Пуск» и на Рабочем столе, добавит запись в «Приложения и возможности» и перепривяжет службы `zapret` / `WinDivert`.
  - Чекбокс **«Автозапуск с Windows»** запускает `ZapretHub --minimized` тихо в трей без окна UAC (`HKCU\...\Run`).
  - Также поддерживаются CLI-флаги `--install [--desktop] [--autostart]`, `--uninstall [--quiet]`, `--minimized` и готовый скрипт [`installer/ZapretHub.iss`](installer/ZapretHub.iss) для Inno Setup 6.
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

## Прозрачность и обратная связь
- **Воспроизводимая сборка (CI):** каждый тег `v*.*.*` автоматически собирает `ZapretHub.exe` и `ZapretHub.exe.sha256` через GitHub Actions (`.github/workflows/release.yml`).
- **Сообщить о проблеме / предложить домен или профиль игры:** [GitHub Issues](https://github.com/ALEHANDROid/ZapretHub/issues/new/choose) (шаблоны с обезличенным отчётом из вкладки *Диагностика*).
- **Вопросы и обсуждения:** [GitHub Discussions](https://github.com/ALEHANDROid/ZapretHub/discussions).
