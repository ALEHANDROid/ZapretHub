# Настройка подписи Android APK для релиза ZapretHub

## Зачем это нужно

Без постоянного release-ключа APK подписывается временным debug-ключом CI.
Пользователи не смогут обновлять приложение поверх過去й версии — придётся удалять и ставить заново.

## Шаг 1 — Сгенерировать keystore (один раз, локально)

Выполните в PowerShell из папки `android/`:

```powershell
.\generate-keystore.ps1
```

Скрипт запросит два пароля (хранилища и ключа), сгенерирует `zaprethub-release.jks` и выведет:

- `ANDROID_KEYSTORE_BASE64` — длинная строка base64 (весь файл `.jks`)
- `ANDROID_KEYSTORE_PASSWORD` — пароль хранилища
- `ANDROID_KEY_ALIAS` — `zaprethub`
- `ANDROID_KEY_PASSWORD` — пароль ключа

> ⚠️ Файл `zaprethub-release.jks` **НЕ коммитьте в git** (уже в `.gitignore`).  
> Сохраните копию `.jks` и пароли в надёжном месте (менеджер паролей, зашифрованный архив).  
> Без них нельзя будет выпускать обновления APK.

## Шаг 2 — Добавить секреты в GitHub Actions

Перейдите на:
**https://github.com/ALEHANDROid/ZapretHub/settings/secrets/actions**

Создайте 4 секрета:

| Имя секрета | Значение |
|-------------|----------|
| `ANDROID_KEYSTORE_BASE64` | base64-строка из вывода скрипта |
| `ANDROID_KEYSTORE_PASSWORD` | пароль хранилища |
| `ANDROID_KEY_ALIAS` | `zaprethub` |
| `ANDROID_KEY_PASSWORD` | пароль ключа |

Также добавьте **repository variable** (не secret!):
- `ANDROID_CERT_SHA256` — SHA-256 отпечаток сертификата из `.jks` (узнать можно через `keytool -list -v -keystore zaprethub-release.jks`)

## Шаг 3 — Запустить сборку релиза

Отметьте версию тегом:

```powershell
git tag v1.7.0
git push origin v1.7.0
```

Сборка запустится автоматически через workflow **Joint Release (Windows + Android)**.

## Шаг 4 — Проверить статус сборки

Откройте:
**https://github.com/ALEHANDROid/ZapretHub/actions**

Ищите workflow **"Joint Release (Windows + Android)"**.  
В успешном релизе должны быть 6 файлов:

- `ZapretHub.exe` + `ZapretHub.exe.sha256`
- `ZapretHub-Android.apk` + `ZapretHub-Android.apk.sha256`
- `ZapretHub-Android-arm64-v8a.apk` + `ZapretHub-Android-arm64-v8a.apk.sha256`

## Шаг 5 — Проверить подпись APK

После завершения сборки загрузите `ZapretHub-Android.apk` и выполните:

```powershell
& "C:\Program Files\Android\Android SDK\build-tools\<версия>\apksigner.bat" verify --print-certs ZapretHub-Android.apk
```

Должен отображаться ваш сертификат (CN=ZapretHub), а не `CN=Android Debug`.

## Если секреты не добавлены

APK подпишется debug-ключом. Первыйリリース пройдёт, но пользователи не смогут обновляться без переустановки.  
Добавьте секреты перед следующим релизом.

## Безопасность

- Никогда не публикуйте `.jks` в репозитории
- Никогда не передавайте пароли в Issues/Comments
- При утере keystore или паролей придётся выпускать новый пакет с другим `applicationId` (пользователи не смогут обновиться)
