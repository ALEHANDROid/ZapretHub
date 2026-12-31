# Подпись Android и совместный выпуск

## Восстановление существующей подписи

Для обновления установленного приложения нужна подходящая подпись. До изменения секретов сравните сертификат резервной копии с сертификатом APK, который пользователи уже установили. Команды для Android SDK Build Tools и JDK

```powershell
apksigner verify --print-certs .\previous.apk
keytool -list -v -keystore .\zaprethub-release.jks -alias zaprethub
```

Сравните SHA-256 сертификатов без учёта регистра и двоеточий. Для хранилища проверьте тип записи `PrivateKeyEntry`. Укажите свой alias, если он отличается от примера. При несовпадении остановитесь и проверьте другую резервную копию.

| Опубликованный APK | SHA-256 сертификата |
|---|---|
| Android 1.7.2, постоянная подпись | `b2168fcdaa430358ea72d5fc978fe334c91bd9647d11f434c9ad8d08a5027670` |
| Android 1.1.0, также приложенный к v1.6.2 | `ebd14892f83a0ea2ae13f44ce087b591458cdac934e1931b876563b1069e2cc7` |
| Android 1.2.1 Debug | `0f70db0c4a1da7443c748e4758e81a61daf1682149e55d2b34e2dd90fce70877` |

Версии 1.1.0 и 1.2.1 подписаны разными отладочными сертификатами. Для стабильных выпусков начиная с 1.7.2 используйте исходное хранилище постоянного ключа и переменную GitHub Actions `ANDROID_CERT_SHA256` с его отпечатком без разделителей. Отпечаток сертификата позволяет проверить копию ключа. Для подписи требуется само хранилище с закрытым ключом.

## Настройка GitHub Actions

После проверки резервной копии передайте её в [секреты проекта](https://github.com/ALEHANDROid/ZapretHub/settings/secrets/actions) через авторизованный GitHub CLI. В PowerShell команда передаёт Base64 через стандартный ввод без вывода ключа на экран.

```powershell
[Convert]::ToBase64String([IO.File]::ReadAllBytes((Resolve-Path .\zaprethub-release.jks).Path)) |
    gh secret set ANDROID_KEYSTORE_BASE64 --repo ALEHANDROid/ZapretHub
```

Задайте также `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS` и `ANDROID_KEY_PASSWORD`. Храните резервную копию отдельно от паролей. Не добавляйте хранилище, Base64 и пароли в коммиты, логи и сообщения.

## Создание нового ключа

Только для новой подписи выполните `./generate-keystore.ps1` из папки Android с JDK в PATH. Программа keytool запросит пароли. Скрипт откажется перезаписывать существующее хранилище. Новый ключ не обеспечит совместимость с прежними APK.

## Публикация

1. Синхронизируйте версии Windows и Android, увеличьте Android versionCode и дождитесь проверок CI.
2. Создайте общий тег вида `vX.Y.Z`. [Joint Release](../.github/workflows/release.yml) сверяет версии, проверяет запуск EXE без ядра и подпись обоих APK, а затем загружает файлы в общий черновик. Публикация происходит после проверки состава и SHA-256 всех девяти файлов на GitHub.
3. Для повторной сборки выберите существующий тег в ручном запуске Joint Release. Для совместного тестирования доступен [Joint preview](../.github/workflows/joint-preview.yml). Он публикует Windows Release и Android Debug одного коммита с отметкой Preview.
