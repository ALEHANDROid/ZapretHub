<div align="center">

# ZapretHub

**Управление сетевыми профилями для Windows и Android**

[![Windows CI](https://github.com/ALEHANDROid/ZapretHub/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/ALEHANDROid/ZapretHub/actions/workflows/build.yml)
[![Android CI](https://github.com/ALEHANDROid/ZapretHub/actions/workflows/android.yml/badge.svg?branch=main)](https://github.com/ALEHANDROid/ZapretHub/actions/workflows/android.yml)
[![Стабильный выпуск](https://img.shields.io/github/v/release/ALEHANDROid/ZapretHub?label=stable&color=6366f1)](https://github.com/ALEHANDROid/ZapretHub/releases/latest)

[Скачать](#скачать) · [Руководство для Windows](docs/GUIDE.md) · [Android](android/README.md) · [Сообщить об ошибке](https://github.com/ALEHANDROid/ZapretHub/issues/new/choose)

</div>

## Скачать

| Платформа | Сборка | Файлы |
|---|---|---|
| Windows 10 и 11, x64 | Стабильная · 1.7.0 | [EXE](https://github.com/ALEHANDROid/ZapretHub/releases/download/v1.7.0/ZapretHub.exe) |
| Windows 10 и 11, x64 | Общий выпуск · 1.7.1 Preview | [EXE](https://github.com/ALEHANDROid/ZapretHub/releases/download/v1.7.1/ZapretHub.exe) · [ZIP](https://github.com/ALEHANDROid/ZapretHub/releases/download/v1.7.1/ZapretHub-Portable.zip) |
| Android 10 и новее | Общий выпуск · 1.7.1 Preview | [Универсальный APK](https://github.com/ALEHANDROid/ZapretHub/releases/download/v1.7.1/ZapretHub-Android-debug.apk) |

[Все выпуски](https://github.com/ALEHANDROid/ZapretHub/releases) · [Состав и контрольные суммы 1.7.1](https://github.com/ALEHANDROid/ZapretHub/releases/tag/v1.7.1)

> [!IMPORTANT]
> **Windows.** ZIP версии 1.7.1 содержит тот же EXE со встроенной средой .NET. Для работы с zapret2 нужна отдельная папка с ядром. Если у вас уже есть полная portable-сборка, сохраните её папки и настройки при обновлении.
>
> **Android.** APK версии 1.7.1 подписан тестовым ключом. Он устанавливается отдельно от основного приложения. При несовпадении подписей двух тестовых сборок сохраните настройки перед удалением старой версии.

## Первый запуск

<table>
<tr>
<td width="35%" align="center"><img src="docs/images/01-simple.png" width="270" alt="Главное окно ZapretHub в простом режиме"></td>
<td valign="top">

### Windows

1. Сохраните EXE в отдельную папку, запустите и подтвердите запрос прав администратора.
2. Если приложение не нашло ядро, укажите папку [zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) с файлом <code>bin\winws2.exe</code>.
3. В простом режиме нажмите **Включить**. Для проверки DNS, стратегий и исключений откройте **Расширенный**.

### Android

1. Установите APK и отключите другие VPN.
2. Нажмите **Включить** и подтвердите системный запрос VPN. Root не требуется.
3. Проверьте DNS и HTTPS на главном экране. Если подключение прервалось, откройте приложение снова и нажмите **Поделиться отчётом**.

</td>
</tr>
</table>

## Возможности

| Задача | Windows | Android |
|---|---|---|
| Подключение | Профили zapret2, управление службами и запуск из трея | Локальный VPN, выбор режима и плитка быстрых настроек |
| Маршрутизация | Списки доменов и IP, игровые профили, системный прокси | Выбор приложений, исключения и SmartDNS |
| Диагностика | Проверка DNS, конфликтов служб и пересечений списков | Проверка DNS и HTTPS, скорость, длительность сеанса и отчёт о запуске |

Результат зависит от сети, настроек DNS и доступности выбранного сервиса. Внешние компоненты Windows подключаются отдельно. Список поддерживаемых режимов и ограничения Android приведены в [мобильном руководстве](android/README.md).

<details>
<summary><b>Интерфейс Windows · обзор и диагностика</b></summary>

| Обзор | Диагностика |
|---|---|
| ![Обзор](docs/images/02-overview.png) | ![Диагностика](docs/images/07-diagnostics.png) |

[Все вкладки и примеры настроек](docs/GUIDE.md)

</details>

## Сборка и тестирование

На Windows установите .NET 10 SDK и выполните в корне репозитория

```powershell
dotnet build ZapretHub.sln -c Release --warnaserror
dotnet run --project tests/WindowsChecks -c Release
dotnet publish src/ZapretHub/ZapretHub.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

[Проверки Windows](tests/WindowsChecks/Program.cs) охватывают память, системные ресурсы, обработку настроек и переключение режимов WPF. [Android CI](.github/workflows/android.yml) собирает нативные модули, запускает тесты на JVM и эмуляторе и проверяет проект через Lint.

Обе платформы используют общий тег версии. [Стабильная публикация](.github/workflows/release.yml) требует подписанных APK. [Предварительная публикация](.github/workflows/joint-preview.yml) проверяет, что сборки Windows и Android получены из одного коммита.

## Компоненты и обратная связь

- **Windows** · [zapret](https://github.com/bol-van/zapret), [Flowseal](https://github.com/Flowseal/zapret-discord-youtube), WinDivert, [Tor](https://www.torproject.org/download/tor/), [Psiphon](https://psiphon.ca/), [usque](https://github.com/Diniboy1123/usque), [Wintun](https://www.wintun.net/).
- **Android** · [Список зависимостей и лицензии](android/README.md#сторонние-лицензии), [уведомление sing-box](android/NOTICE.singbox), [GPLv3](android/LICENSE.singbox).
- **Ошибки** · [Создайте задачу](https://github.com/ALEHANDROid/ZapretHub/issues/new/choose). Укажите версию, платформу, режим и шаги для повторения. Перед отправкой проверьте отчёт и удалите личные данные.
