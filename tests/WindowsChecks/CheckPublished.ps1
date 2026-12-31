param([Parameter(Mandatory)][string]$Executable)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$exe = (Resolve-Path -LiteralPath $Executable).Path
$dir = Split-Path -Parent $exe
$profileDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ZapretHub'
$settings = Join-Path $profileDir 'settings.json'
$log = Join-Path $profileDir 'crash.log'
$before = if (Test-Path -LiteralPath $log) { (Get-Item -LiteralPath $log).Length } else { 0 }

# The CI runner has an empty profile. Never reuse an existing installation or touch a user's settings.
if ((Test-Path -LiteralPath $settings) -or (Test-Path -LiteralPath "$dir\zapret") -or
    (Get-Process -Name ZapretHub,winws2 -ErrorAction SilentlyContinue) -or
    (Get-Service -Name zapret -ErrorAction SilentlyContinue) -or
    (Get-ChildItem -Path 'C:\zapret-discord-youtube-*\bin\winws2.exe' -ErrorAction SilentlyContinue)) {
    throw 'This check requires a fresh Windows profile without a running instance or zapret core.'
}

$null = [IO.Directory]::CreateDirectory($profileDir)
$file = [IO.File]::Open($settings, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
try {
    $bytes = [Text.Encoding]::UTF8.GetBytes('{"ZapretDir":"","AutoCheckAppUpdates":false,"AutoCheckZapretUpdates":false,"AutoGameUdpTunnel":false,"AutoKickGeoBypass":false}')
    $file.Write($bytes, 0, $bytes.Length)
    $file.Dispose()
    $app = Start-Process -FilePath $exe -WorkingDirectory $dir -WindowStyle Hidden -PassThru
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(35)
        $condition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::AutomationIdProperty, 'BtnSimplePower')
        do {
            Start-Sleep -Milliseconds 250
            $app.Refresh()
            if ($app.HasExited) { throw "Published app exited early with code $($app.ExitCode)." }
            if ((Test-Path -LiteralPath $log) -and (Get-Item -LiteralPath $log).Length -gt $before) {
                Get-Content -LiteralPath $log -Tail 35 -Encoding UTF8
                throw 'Published app wrote a new crash log.'
            }
            if ($app.MainWindowHandle -eq [IntPtr]::Zero) { continue }
            $window = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            if ($window.Current.ClassName -eq '#32770') { throw 'A dialog appeared instead of the main window.' }
            $button = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
            if ($button -and $button.Current.IsEnabled -and !$button.Current.IsOffscreen -and $app.Responding) {
                Write-Host "Published EXE opened a responsive WPF window without a core. PID $($app.Id)."
                return
            }
        } while ([DateTime]::UtcNow -lt $deadline)
        throw 'The main window of the published EXE never became usable.'
    }
    finally {
        if (!$app.HasExited) { $app.Kill(); $null = $app.WaitForExit(5000) }
        $app.Dispose()
    }
}
finally {
    $file.Dispose()
    Remove-Item -LiteralPath $settings -ErrorAction SilentlyContinue
}
