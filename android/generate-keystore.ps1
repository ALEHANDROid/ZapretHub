#requires -Version 5.1
<#
.SYNOPSIS
    Генерирует release keystore для подписи Android APK ZapretHub.

.DESCRIPTION
    Создаёт файл zaprethub-release.jks с парой ключей RSA 2048 бит.
    Выводит base64-значение файла для вставки в GitHub Secret ANDROID_KEYSTORE_BASE64.

.NOTES
    Никогда не коммитьте файл .jks в репозиторий.
    Сохраните пароли и сам файл в безопасном месте.
#>

param(
    [Parameter(Mandatory = $false)]
    [string]$KeystorePath = "$PSScriptRoot/zaprethub-release.jks",

    [Parameter(Mandatory = $false)]
    [string]$KeyAlias = "zaprethub",

    [Parameter(Mandatory = $false)]
    [int]$KeySize = 2048,

    [Parameter(Mandatory = $false)]
    [int]$ValidityDays = 10000,

    [Parameter(Mandatory = $false)]
    [string]$StorePassword = (Read-Host "Введите пароль keystore (StorePassword)" -AsSecureString),

    [Parameter(Mandatory = $false)]
    [string]$KeyPassword = (Read-Host "Введите пароль ключа (KeyPassword)" -AsSecureString)
)

# Преобразуем SecureString в обычную строку для keytool
function Convert-SecureStringToPlain {
    param([securestring]$SecureString)
    $ptr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($SecureString)
    try {
        return [System.Runtime.InteropServices.Marshal]::PtrToStringAuto($ptr)
    } finally {
        [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)
    }
}

$storePass = if ($StorePassword) { Convert-SecureStringToPlain $StorePassword } else { Read-Host "Пароль keystore" }
$keyPass   = if ($KeyPassword)   { Convert-SecureStringToPlain $KeyPassword }   else { Read-Host "Пароль ключа" }

# Удаляем старый keystore если существует
if (Test-Path $KeystorePath) {
    Write-Warning "Файл $KeystorePath уже существует и будет перезаписан."
    Remove-Item $KeystorePath -Force
}

# Генерируем keystore
Write-Host "Генерация keystore: $KeystorePath" -ForegroundColor Cyan

$dname = "CN=ZapretHub, O=ZapretHub, C=RU"

& keytool -genkeypair -v `
    -keystore $KeystorePath `
    -alias $KeyAlias `
    -keyalg RSA `
    -keysize $KeySize `
    -validity $ValidityDays `
    -storepass $storePass `
    -keypass $keyPass `
    -dname $dname

if ($LASTEXITCODE -ne 0) {
    Write-Error "keytool завершился с ошибкой. Убедитесь, что Java JDK установлен и keytool доступен в PATH."
    exit 1
}

# Подготовка base64 для GitHub Secrets
$bytes = Get-Content -Path $KeystorePath -Encoding Byte
$base64 = [Convert]::ToBase64String($bytes)

Write-Host ""
Write-Host "=== ГОТОВО ===" -ForegroundColor Green
Write-Host "Файл keystore: $KeystorePath"
Write-Host "Алиас ключа:   $KeyAlias"
Write-Host ""
Write-Host "СКОПИРУЙТЕ СЛЕДУЮЩЕЕ ЗНАЧЕНИЕ В СЕКРЕТ ANDROID_KEYSTORE_BASE64:" -ForegroundColor Yellow
Write-Host $base64
Write-Host ""
Write-Host "Остальные секреты:" -ForegroundColor Yellow
Write-Host "ANDROID_KEYSTORE_PASSWORD = $storePass"
Write-Host "ANDROID_KEY_ALIAS         = $KeyAlias"
Write-Host "ANDROID_KEY_PASSWORD      = $keyPass"
Write-Host ""
Write-Warning "Сохраните пароли и файл .jks в безопасном месте. Без них нельзя будет обновлять APK пользователей."
