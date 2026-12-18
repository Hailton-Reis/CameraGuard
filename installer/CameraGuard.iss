; CameraGuard R016.11 - política oficial de instalação por usuário (sem admin)
; A v1.0 manterá instalação em LocalAppData/HKCU para evitar UAC e preservar
; o mesmo modelo de permissões já usado por configurações, logs e auto-start.
#define MyAppName "CameraGuard"
#ifndef MyAppVersion
  #define MyAppVersion "0.16.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif

[Setup]
AppId={{A0B5724D-6DA8-4C9B-93B9-97EE4D3B2E12}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}.0
VersionInfoProductVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
DefaultDirName={localappdata}\Programs\CameraGuard
DefaultGroupName=CameraGuard
PrivilegesRequired=lowest
UsePreviousPrivileges=no
UsePreviousAppDir=yes
EnableDirDoesntExistWarning=no
SetupLogging=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\installer-output
OutputBaseFilename=CameraGuard-Setup-{#MyAppVersion}-win-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\CameraGuard.exe
UninstallDisplayName=CameraGuard
; Não encerre o gravador à força durante upgrade. O mesmo mutex usado pelo app
; faz o Setup pedir que o usuário finalize o CameraGuard antes de substituir binários.
AppMutex=Local\CameraGuard.SingleInstance
CloseApplications=no
RestartApplications=no
DisableProgramGroupPage=yes

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\CameraGuard"; Filename: "{app}\CameraGuard.exe"
Name: "{autoprograms}\Desinstalar CameraGuard"; Filename: "{uninstallexe}"
Name: "{autodesktop}\CameraGuard"; Filename: "{app}\CameraGuard.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Criar atalho na área de trabalho"; GroupDescription: "Atalhos:"; Flags: unchecked

[Run]
Filename: "{app}\CameraGuard.exe"; Description: "Abrir CameraGuard"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Intencionalmente NÃO apaga %LOCALAPPDATA%\CameraGuard nem a pasta de gravações.
; Configurações, logs, banco e vídeos devem sobreviver à desinstalação por segurança.


[UninstallRun]
; O CameraGuard registra o auto-start dinamicamente. Remova qualquer valor residual
; no uninstall para não deixar uma entrada apontando para um executável inexistente.
Filename: "{cmd}"; Parameters: "/C reg delete ""HKCU\Software\Microsoft\Windows\CurrentVersion\Run"" /v ""CameraGuard"" /f >nul 2>&1"; Flags: runhidden; RunOnceId: "RemoveCameraGuardAutoStart"
