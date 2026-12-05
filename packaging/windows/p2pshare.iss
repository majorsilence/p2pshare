; Inno Setup 6 script for the P2PShare Windows installer. Build it with
; packaging/windows/build-installer.ps1, which passes the defines below.
;
; Installs the window into {app} and the headless service into {app}\service, adds a Start-menu
; shortcut, and optionally registers the service (install-service.ps1, the commands from README
; "Running headless"). Uninstalling stops and removes the service; the data folders stay.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef NumericVersion
  #define NumericVersion "0.0.0"
#endif
; x64 or arm64
#ifndef Arch
  #define Arch "x64"
#endif
; The publish folder for this runtime, holding desktop\ and service\.
#ifndef SourceDir
  #error Define SourceDir (the publish folder with desktop\ and service\)
#endif
#ifndef OutputDir
  #define OutputDir "."
#endif

#define ServiceName "P2PShare"

[Setup]
AppId={{CD4A4EC1-1D62-44AE-9BD9-DF9C44EED082}
AppName=P2PShare
AppVersion={#AppVersion}
AppVerName=P2PShare {#AppVersion}
AppPublisher=P2PShare
AppPublisherURL=https://github.com/majorsilence/p2pshare
AppSupportURL=https://github.com/majorsilence/p2pshare/issues
AppUpdatesURL=https://github.com/majorsilence/p2pshare/releases
VersionInfoVersion={#NumericVersion}
DefaultDirName={autopf}\P2PShare
DisableProgramGroupPage=yes
; Program Files, and the service, need an administrator.
PrivilegesRequired=admin
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
OutputDir={#OutputDir}
OutputBaseFilename=p2pshare-{#AppVersion}-win-{#Arch}-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\P2PShare.Desktop.exe
SetupIconFile=..\..\assets\p2pshare.ico
UninstallDisplayName=P2PShare
CloseApplications=yes
SetupLogging=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "service"; Description: "Run the engine as a Windows service: it starts with Windows and keeps indexing with no window open (listens on 127.0.0.1:6980; data in ProgramData\P2PShare, administrators only)"; GroupDescription: "Headless engine:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\desktop\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\service\*"; DestDir: "{app}\service"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "install-service.ps1"; DestDir: "{app}\service"; Flags: ignoreversion
Source: "uninstall-service.ps1"; DestDir: "{app}\service"; Flags: ignoreversion
Source: "..\README.txt"; DestDir: "{app}"; DestName: "README.txt"; Flags: ignoreversion
Source: "..\..\LICENSE*"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\P2PShare"; Filename: "{app}\P2PShare.Desktop.exe"
Name: "{autodesktop}\P2PShare"; Filename: "{app}\P2PShare.Desktop.exe"; Tasks: desktopicon

[Run]
; With the service chosen, a window started now would run a second engine beside it; connect to
; the service instead (README "Running headless").
Filename: "{app}\P2PShare.Desktop.exe"; Description: "{cm:LaunchProgram,P2PShare}"; Flags: nowait postinstall skipifsilent runasoriginaluser; Tasks: not service

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\service\uninstall-service.ps1"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveService"

[Code]
var
  ServiceWasRegistered: Boolean;

function ServiceRegistered(): Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\{#ServiceName}');
end;

// Runs Windows PowerShell hidden; what it prints goes to the setup log (/LOG, or SetupLogging).
function RunPowerShell(const Arguments: String): Integer;
var
  ResultCode: Integer;
begin
  Log('Running PowerShell ' + Arguments);
  if not ExecAndLogOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
                          '-NoProfile -NonInteractive -ExecutionPolicy Bypass ' + Arguments,
                          '', SW_HIDE, ewWaitUntilTerminated, ResultCode, nil) then
  begin
    Log('PowerShell could not be started: ' + SysErrorMessage(ResultCode));
    ResultCode := -1;
  end;
  Result := ResultCode;
end;

// An installed service holds its files open: stop it before they are replaced.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  ServiceWasRegistered := ServiceRegistered();
  if ServiceWasRegistered then
  begin
    Log('Stopping the {#ServiceName} service before upgrading it.');
    RunPowerShell('-Command "Stop-Service -Name {#ServiceName} -Force -ErrorAction SilentlyContinue"');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep <> ssPostInstall then
    exit;

  Log('Service task selected: ' + IntToStr(Ord(WizardIsTaskSelected('service'))) +
      '; service registered before this install: ' + IntToStr(Ord(ServiceWasRegistered)));
  if WizardIsTaskSelected('service') then
  begin
    WizardForm.StatusLabel.Caption := 'Registering the P2PShare service...';
    ResultCode := RunPowerShell('-File "' + ExpandConstant('{app}\service\install-service.ps1') + '"' +
                                ' -ServiceExe "' + ExpandConstant('{app}\service\P2PShare.Service.exe') + '"');
    Log('install-service.ps1 exited with ' + IntToStr(ResultCode));
    if ResultCode <> 0 then
      SuppressibleMsgBox('The P2PShare service could not be registered (exit code ' + IntToStr(ResultCode) + '). ' +
        'You can try again later from an administrator PowerShell: ' +
        ExpandConstant('{app}\service\install-service.ps1'), mbError, MB_OK, IDOK);
  end
  else if ServiceWasRegistered then
  begin
    // An upgrade of a machine that already runs the service: start it again on the new files.
    Log('Starting the {#ServiceName} service again after the upgrade.');
    RunPowerShell('-Command "Start-Service -Name {#ServiceName}"');
  end;
end;
