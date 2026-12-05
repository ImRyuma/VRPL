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
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"

[CustomMessages]
en.Autostart=Start VR Performance Logger with Windows (it only records while SteamVR runs)
fr.Autostart=Lancer VR Performance Logger au démarrage de Windows (il n'enregistre que pendant que SteamVR tourne)
ja.Autostart=Windows の起動時に VR Performance Logger を開始する（SteamVR の実行中のみ記録します）
en.Desktop=Create a desktop shortcut
fr.Desktop=Créer un raccourci sur le Bureau
ja.Desktop=デスクトップにショートカットを作成する
en.Launch=Start VR Performance Logger
fr.Launch=Lancer VR Performance Logger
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
  30 s for its instance lock to go. True when no logger runs any more. }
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
