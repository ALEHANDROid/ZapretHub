# Настройка подписи Android APK для релиза ZapretHub

## Почему это нужно
Без постоянного release-ключа APK подписывается временным debug-ключом CI.
Пользователи не смогут обновлять приложение поверх过去й версии — придётся удалять и ставить заново.

## Шаг 1 — Сгенерировать keystore (один раз, локально)

Выполните в PowerShell из папки `android/`:

```powershell
.\generate-keystore.ps1
```

Скрипт запросит два пароля (кеystore и ключ), сгенерирует `zaprethub-release.jks` и выведет:
- `ANDROID_KEYSTORE_BASE64` — длинная строка base64
- `ANDROID_KEYSTORE_PASSWORD` — пароль хранилища
- `ANDROID_KEY_ALIAS` — `zaprethub`
- `ANDROID_KEY_PASSWORD` — пароль ключа

> ⚠️ Файл `zaprethub-release.jks` **НЕ коммитьте в git**. Он уже должен быть в `.gitignore`.
> Сохраните копию `.jks` и пароли в надёжном месте (менеджер паролей, зашифрованный архив).

## Шаг 2 — Добавить секреты в GitHub Actions

Перейдите на:
**https://github.com/ALEHANDROid/ZapretHub/settings/secrets/actions**

Нажмите «New repository secret» и создайте 4 секрета:

| Имя секрета | Значение |
|-------------|----------|
| `ANDROID_KEYSTORE_BASE64` | base64-строка из вывода скрипта (весь файл `.jks`) |
| `ANDROID_KEYSTORE_PASSWORD` | пароль keystore |
| `ANDROID_KEY_ALIAS` | `zaprethub` |
| `ANDROID_KEY_PASSWORD` | пароль ключа |

## Шаг 3 — Запустить сборку релиза

Убедитесь, что тег `v1.7.0` указывает на последний коммит:

```powershell
git tag -l v1.7.0
git rev-parse v1.7.0
git log --oneline -1 v1.7.0
```

Если тег указывает на старый коммит — переместите его:

```powershell
git tag -f v1.7.0 <последний-коммит>
git push origin tag v1.7.0 --force
```

Сборка запустится автоматически по тегу `v*.*.*` через workflow **Joint Release (Windows + Android)**.

## Шаг 4 — Проверить статус сборки

Откройте:
**https://github.com/ALEHANDROid/ZapretHub/actions**

Ищите workflow **"Joint Release (Windows + Android)"**. Ожидаемые артефакты в релизе:

- `ZapretHub.exe` + `ZapretHub.exe.sha256`
- `ZapretHub-Android.apk` + `ZapretHub-Android.apk.sha256`

## Шаг 5 — Проверить, что APK подписан release-ключом

После завершения сборки загрузите `ZapretHub-Android.apk` и выполните:

```powershell
& "C:\Program Files\Android\Android SDK\build-tools\<версия>\apksigner.bat" verify --print-certs ZapretHub-Android.apk
```

Должны отобразиться данные вашего сертификата (CN=ZapretHub), а не Android Debug.

## Если секреты не добавлены

APK подпишется debug-ключом. Это не блокирует первый релиз, но пользователи не смогут обновляться без переустановки. Добавьте секреты перед следующим релизом.

## Безопасность

- Никогда не публикуйте `.jks` файл в репозитории
- Никогда не передавайте пароли в открытом виде в Issues/Comments
- При утере keystore или паролей придётся выпускать новый пакет с другим applicationId (пользователи не смогут обновиться)
