param([Parameter(Mandatory)][string]$Executable, [switch]$TestInstall)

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

$destination = Join-Path $env:ProgramFiles 'ZapretHub'
if ($TestInstall -and ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:GITHUB_ACTIONS -ne 'true' -or (Test-Path -LiteralPath $destination))) {
    throw 'Only run the installation check on a clean, disposable GitHub runner.'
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
                $buttonType = [Windows.Automation.PropertyCondition]::new(
                    [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
                if ($window.FindAll([Windows.Automation.TreeScope]::Descendants, $buttonType).Count -ne 1) {
                    throw 'Simple mode must have exactly one button.'
                }
                $linkId = [Windows.Automation.PropertyCondition]::new(
                    [Windows.Automation.AutomationElement]::AutomationIdProperty, 'BtnSimpleInstall')
                $link = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $linkId)
                if (!$link -or $link.Current.IsOffscreen -or !$link.Current.IsEnabled) { throw 'Missing install link.' }
                if (!$TestInstall) { return }
                $link.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                if (!$app.WaitForExit(45000)) { throw 'One-click install did not finish.' }
                $installed = Join-Path $destination 'ZapretHub.exe'
                if ((Get-FileHash $installed).Hash -ne (Get-FileHash $exe).Hash) { throw 'Installed file mismatch.' }
                foreach ($special in 'DesktopDirectory', 'CommonPrograms') {
                    $shortcut = Join-Path ([Environment]::GetFolderPath($special)) 'ZapretHub.lnk'
                    if (!(Test-Path -LiteralPath $shortcut)) { throw "No shortcut in $special" }
                }
                $key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ZapretHub'
                if ((Get-ItemProperty $key).InstallLocation -ne $destination) { throw 'Uninstall registration failed.' }
                $deadline = [DateTime]::UtcNow.AddSeconds(35)
                do {
                    Start-Sleep -Milliseconds 400
                    $copy = Get-Process -Name ZapretHub -ErrorAction SilentlyContinue |
                        Where-Object { $_.Path -eq $installed -and $_.MainWindowHandle -ne [IntPtr]::Zero } |
                        Select-Object -First 1
                    if (!$copy) { continue }
                    $view = [Windows.Automation.AutomationElement]::FromHandle($copy.MainWindowHandle)
                    $power = $view.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
                    if ($power -and $power.Current.IsEnabled -and !$power.Current.IsOffscreen -and $copy.Responding) {
                        $again = $view.FindFirst([Windows.Automation.TreeScope]::Descendants, $linkId)
                        if ($again -and !$again.Current.IsOffscreen) { throw 'Install link still visible.' }
                        Write-Host 'One-click install, shortcuts, uninstall entry and restart passed.'
                        return
                    }
                } while ([DateTime]::UtcNow -lt $deadline)
                throw 'Installed application did not reopen.'
            }
        } while ([DateTime]::UtcNow -lt $deadline)
        throw 'The main window of the published EXE never became usable.'
    }
    finally {
        if (!$app.HasExited) { $app.Kill(); $null = $app.WaitForExit(5000) }
        $app.Dispose()
        if ($TestInstall) {
            Get-Process -Name ZapretHub -ErrorAction SilentlyContinue |
                Where-Object { $_.Path -eq $installed } | Stop-Process -Force
        }
    }
}
finally {
    $file.Dispose()
    Remove-Item -LiteralPath $settings -ErrorAction SilentlyContinue
}
