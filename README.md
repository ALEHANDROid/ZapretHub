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
| Windows 10 и 11, x64 | 1.7.4 | [EXE](https://github.com/ALEHANDROid/ZapretHub/releases/latest/download/ZapretHub.exe) · [ZIP](https://github.com/ALEHANDROid/ZapretHub/releases/latest/download/ZapretHub-Portable.zip) |
| Android 10 и новее | 1.7.4 | [Универсальный APK](https://github.com/ALEHANDROid/ZapretHub/releases/latest/download/ZapretHub-Android.apk) · [APK для ARM64](https://github.com/ALEHANDROid/ZapretHub/releases/latest/download/ZapretHub-Android-arm64-v8a.apk) |

[Все выпуски](https://github.com/ALEHANDROid/ZapretHub/releases) · [Состав и контрольные суммы](https://github.com/ALEHANDROid/ZapretHub/releases/latest)

> [!IMPORTANT]
> **Windows.** ZIP содержит тот же EXE со встроенной средой .NET. При первом включении ZapretHub автоматически скачает [zapret2](https://github.com/Flowseal/zapret-discord-youtube/releases/tag/2.0.0) и сверит SHA-256, если компоненты ещё не установлены. При обновлении сохраните папки сетевых компонентов и настройки.
>
> **Android.** С версии 1.7.2 APK подписаны постоянным ключом. Для большинства устройств подойдёт универсальная сборка. Если Android отклоняет обновление старого APK из-за другой подписи, сохраните настройки и удалите старую версию. Отдельно установленный Debug можно оставить выключенным.

## Первый запуск

<table>
<tr>
<td width="35%" align="center"><img src="docs/images/00-first-run.png" width="270" alt="Простой режим ZapretHub с одной кнопкой"></td>
<td valign="top">

### Windows

1. Откройте **ZapretHub.exe** и подтвердите запрос Windows.
2. Нажмите **Включить**. Для первой настройки нужен интернет (около 2 МБ). Чтобы отключиться, нажмите ту же кнопку.
3. Для ярлыков на рабочем столе и в меню «Пуск» выберите **Установить на компьютер**. Настройки доступны через **… → Расширенный режим**.

### Android

1. Установите APK и отключите другие VPN.
2. Нажмите **Включить** и подтвердите системный запрос VPN. Root не требуется.
3. Если пропадают превью или видео, нажмите **Проверить сеть**. Приложение проверит DNS и загрузку 64 КБ через VPN. Для обратной связи нажмите **Поделиться отчётом**.

</td>
</tr>
</table>

## Возможности

| Задача | Windows | Android |
|---|---|---|
| Подключение | Профили zapret2, управление службами и запуск из трея | Локальный VPN, выбор режима и плитка быстрых настроек |
| Маршрутизация | Списки доменов и IP, игровые профили, системный прокси | Выбор приложений, исключения и SmartDNS |
| Диагностика | Проверка DNS, конфликтов служб и пересечений списков | DNS, HTTPS, контрольная загрузка, скорость и отчёт о подключении |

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

[Тесты Windows](tests/WindowsChecks/Program.cs) проверяют память, системные ресурсы, настройки и переключение режимов WPF. На чистом профиле CI [запускает готовый EXE](tests/WindowsChecks/CheckPublished.ps1) без ядра, нажимает ссылку установки и проверяет ярлыки и запуск установленной копии. [Android CI](.github/workflows/android.yml) проверяет передачу данных, собирает нативные модули, запускает тесты на JVM и эмуляторе и выполняет Lint.

Обе платформы используют общий тег версии. [Стабильная публикация](.github/workflows/release.yml) требует подписанных APK. [Предварительная публикация](.github/workflows/joint-preview.yml) проверяет, что сборки Windows и Android получены из одного коммита.

## Компоненты и обратная связь

- **Windows** · [zapret](https://github.com/bol-van/zapret), [Flowseal](https://github.com/Flowseal/zapret-discord-youtube), WinDivert, [Tor](https://www.torproject.org/download/tor/), [Psiphon](https://psiphon.ca/), [usque](https://github.com/Diniboy1123/usque), [Wintun](https://www.wintun.net/).
- **Android** · [Список зависимостей и лицензии](android/README.md#сторонние-лицензии), [уведомление sing-box](android/NOTICE.singbox), [GPLv3](android/LICENSE.singbox).
- **Ошибки** · [Создайте задачу](https://github.com/ALEHANDROid/ZapretHub/issues/new/choose). Укажите версию, платформу, режим и шаги для повторения. Перед отправкой проверьте отчёт и удалите личные данные.
