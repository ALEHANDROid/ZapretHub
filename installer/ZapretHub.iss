; Optional standalone installer script for Inno Setup 6 (https://jrsoftware.org/isinfo.php)
; Compile with: ISCC.exe installer\ZapretHub.iss
; Source folder expects the prepared ZapretHub-Portable layout (without data\ or user secrets).

#define MyAppName "ZapretHub"
#define MyAppVersion "1.7.1"
#define MyAppPublisher "ZapretHub"
#define MyAppURL "https://github.com/ALEHANDROid/ZapretHub"
#define MyAppExeName "ZapretHub.exe"

[Setup]
AppId={{7B6F5F9A-8E5D-4C53-B2CE-8A0B8B8C7D21}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
OutputDir=..\dist
OutputBaseFilename=ZapretHub-Setup-{#MyAppVersion}
SetupIconFile=..\src\ZapretHub\Assets\ZapretHub.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Запускать ZapretHub в трее при входе в Windows (без UAC)"; GroupDescription: "Автозапуск:"

[Files]
Source: "..\ZapretHub-Portable\ZapretHub.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\ZapretHub-Portable\README.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\ZapretHub-Portable\core\*"; DestDir: "{app}\core"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\ZapretHub-Portable\extensions\*"; DestDir: "{app}\extensions"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\ZapretHub-Portable\tor\*"; DestDir: "{app}\tor"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\ZapretHub-Portable\zapret\*"; DestDir: "{app}\zapret"; Excludes: "utils\backup-zaphub\*,utils\test results\*,*user*.txt"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\ZapretHub-Portable\zapret\lists\*user*.txt"; DestDir: "{app}\zapret\lists"; Flags: onlyifdoesntexist

[InstallDelete]
Type: filesandordirs; Name: "{app}\data"

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    SaveStringToFile(ExpandConstant('{app}\.installed'), 'installed={#MyAppVersion}' + #13#10, False);
end;

[Icons]
Name: "{commonprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{commondesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "ZapretHub"; Flags: deletevalue uninsdeletevalue

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--autostart-on"; Flags: runhidden waituntilterminated; Tasks: autostart
Filename: "{app}\{#MyAppExeName}"; Description: "Запустить {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--uninstall --quiet"; Flags: runhidden waituntilterminated; RunOnceId: "ZapretHubCleanup"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""ZapretHub"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "ZapretHubTaskCleanup"
