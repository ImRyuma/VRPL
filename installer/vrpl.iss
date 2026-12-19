; Installer for VR Performance Logger (Inno Setup 6). Built by tools\package.ps1, which passes AppVersion and the
; folders: ISCC /DAppVersion=2.1.0 /DRepo=<repo> /DOut=<dist> installer\vrpl.iss
; Per-user install, no administrator rights, same folder as install.ps1 so it upgrades a script install.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef Repo
  #define Repo ".."
#endif
#ifndef Out
  #define Out "..\dist"
#endif

[Setup]
AppId={{3C4BA7BE-48BD-41D5-A09A-169B1D91B90C}
AppName=VR Performance Logger
AppVersion={#AppVersion}
AppVerName=VR Performance Logger {#AppVersion}
AppPublisher=ImRyuma
AppPublisherURL=https://github.com/ImRyuma
VersionInfoVersion={#AppVersion}
VersionInfoProductName=VR Performance Logger
VersionInfoProductTextVersion={#AppVersion}
VersionInfoTextVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\VRPerformanceLogger
DisableDirPage=auto
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
SetupIconFile={#Repo}\assets\vrpl.ico
UninstallDisplayIcon={app}\VRPerformanceLogger.exe
UninstallDisplayName=VR Performance Logger
OutputDir={#Out}
OutputBaseFilename=VRPerformanceLogger-{#AppVersion}-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
LicenseFile={#Repo}\LICENSE
CloseApplications=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "it"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "ko"; MessagesFile: "compiler:Languages\Korean.isl"

[CustomMessages]
en.Autostart=Start VR Performance Logger with Windows (it only records while SteamVR runs)
fr.Autostart=Lancer VR Performance Logger au démarrage de Windows (il n'enregistre que pendant que SteamVR tourne)
de.Autostart=VR Performance Logger mit Windows starten (zeichnet nur auf, während SteamVR läuft)
es.Autostart=Iniciar VR Performance Logger con Windows (solo graba mientras SteamVR está en marcha)
it.Autostart=Avvia VR Performance Logger con Windows (registra solo mentre SteamVR è in esecuzione)
ptbr.Autostart=Iniciar o VR Performance Logger com o Windows (só grava enquanto o SteamVR está aberto)
ru.Autostart=Запускать VR Performance Logger вместе с Windows (запись идёт только при запущенном SteamVR)
ko.Autostart=Windows 시작 시 VR Performance Logger 실행 (SteamVR 실행 중에만 기록합니다)
ja.Autostart=Windows の起動時に VR Performance Logger を開始する（SteamVR の実行中のみ記録します）
en.Desktop=Create a desktop shortcut
fr.Desktop=Créer un raccourci sur le Bureau
de.Desktop=Desktop-Verknüpfung erstellen
es.Desktop=Crear un acceso directo en el escritorio
it.Desktop=Crea un collegamento sul desktop
ptbr.Desktop=Criar um atalho na área de trabalho
ru.Desktop=Создать ярлык на рабочем столе
ko.Desktop=바탕 화면에 바로 가기 만들기
ja.Desktop=デスクトップにショートカットを作成する
en.Launch=Start VR Performance Logger
fr.Launch=Lancer VR Performance Logger
de.Launch=VR Performance Logger starten
es.Launch=Iniciar VR Performance Logger
it.Launch=Avvia VR Performance Logger
ptbr.Launch=Iniciar o VR Performance Logger
ru.Launch=Запустить VR Performance Logger
ko.Launch=VR Performance Logger 실행
ja.Launch=VR Performance Logger を起動する

[Tasks]
Name: "autostart"; Description: "{cm:Autostart}"
Name: "desktopicon"; Description: "{cm:Desktop}"; Flags: unchecked

[InstallDelete]
; Startup shortcut of install.ps1 installs: replaced by the Run value below (the window's checkbox uses the same value).
Type: files; Name: "{userstartup}\VR Performance Logger.lnk"

[Files]
Source: "{#Repo}\bin\VRPerformanceLogger.exe"; DestDir: "{app}"; Flags: ignoreversion
; config.ini holds the advanced settings: kept when updating (the window's settings live in the data folder's user.ini).
Source: "{#Repo}\config.ini"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#Repo}\viewer\*"; DestDir: "{app}\viewer"; Flags: ignoreversion recursesubdirs
Source: "{#Repo}\locales\*"; DestDir: "{app}\locales"; Flags: ignoreversion
Source: "{#Repo}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Repo}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\VR Performance Logger"; Filename: "{app}\VRPerformanceLogger.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\VR Performance Logger"; Filename: "{app}\VRPerformanceLogger.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "VRPerformanceLogger"; \
  ValueData: """{app}\VRPerformanceLogger.exe"" --background"; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\VRPerformanceLogger.exe"; Description: "{cm:Launch}"; Flags: nowait postinstall skipifsilent

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  SYNCHRONIZE = $00100000;
  EVENT_MODIFY_STATE = $0002;

function OpenEvent(Access: DWORD; Inherit: BOOL; Name: String): THandle; external 'OpenEventW@kernel32.dll stdcall';
function OpenMutex(Access: DWORD; Inherit: BOOL; Name: String): THandle; external 'OpenMutexW@kernel32.dll stdcall';
function SetEvent(H: THandle): BOOL; external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(H: THandle): BOOL; external 'CloseHandle@kernel32.dll stdcall';

{ Asks a running logger (any version) to close its session and quit, through its stop event, then waits up to
  30 s for its instance lock, and the lock of standalone viewers, to go. True when none runs any more. }
function StopLogger(): Boolean;
var
  H: THandle;
  I: Integer;
begin
  H := OpenEvent(EVENT_MODIFY_STATE, False, 'Local\VRPerformanceLogger.Stop');
  if H <> 0 then begin
    SetEvent(H);
    CloseHandle(H);
  end;
  for I := 1 to 60 do begin
    H := OpenMutex(SYNCHRONIZE, False, 'Local\VRPerformanceLogger');
    if H = 0 then H := OpenMutex(SYNCHRONIZE, False, 'Local\VRPerformanceLogger.Viewer');
    if H = 0 then begin
      Result := True;
      Exit;
    end;
    CloseHandle(H);
    Sleep(500);
  end;
  Result := False;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not StopLogger() then
    Result := 'VR Performance Logger is still running. Quit it from its icon in the notification area, then try again.';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  { Unticking the task on an update turns start-at-logon off, as the window's checkbox would. }
  if (CurStep = ssPostInstall) and not WizardIsTaskSelected('autostart') then
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, 'VRPerformanceLogger');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  { The window may have set the Run value itself. Recorded sessions (data folder) stay. }
  if CurUninstallStep = usUninstall then begin
    StopLogger();
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, 'VRPerformanceLogger');
  end;
end;
