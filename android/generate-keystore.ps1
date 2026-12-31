#requires -Version 5.1
# Only for a new signing identity. Never replace an existing keystore.
param(
    [string]$KeystorePath = "$PSScriptRoot/zaprethub-release.jks",
    [string]$KeyAlias = "zaprethub",
    [int]$KeySize = 2048,
    [int]$ValidityDays = 10000,
    [securestring]$StorePassword,
    [securestring]$KeyPassword
)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $KeystorePath) {
    throw "Хранилище уже существует. Файл оставлен без изменений."
}

$target = [IO.Path]::GetFullPath($KeystorePath)
$temp = "$target.$([guid]::NewGuid().ToString('N')).jks"
$arguments = @('-genkeypair', '-storetype', 'JKS', '-keystore', $temp, '-alias', $KeyAlias,
    '-keyalg', 'RSA', '-keysize', $KeySize, '-validity', $ValidityDays, '-dname', 'CN=ZapretHub, O=ZapretHub, C=RU')
$oldStore = $env:ZH_STORE_PASS
$oldKey = $env:ZH_KEY_PASS
try {
    if ($StorePassword) {
        $env:ZH_STORE_PASS = [Net.NetworkCredential]::new('', $StorePassword).Password
        $arguments += @('-storepass:env', 'ZH_STORE_PASS')
    }
    if ($KeyPassword) {
        $env:ZH_KEY_PASS = [Net.NetworkCredential]::new('', $KeyPassword).Password
        $arguments += @('-keypass:env', 'ZH_KEY_PASS')
    }
    & keytool @arguments
    if ($LASTEXITCODE -ne 0) { throw "Не удалось создать хранилище." }
    [IO.File]::Move($temp, $target)
    Write-Host "Хранилище создано. Сохраните резервную копию и следуйте RELEASE_SETUP.md."
} finally {
    $env:ZH_STORE_PASS = $oldStore
    $env:ZH_KEY_PASS = $oldKey
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
}
