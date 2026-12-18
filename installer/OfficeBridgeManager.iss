#define AppName "OfficeBridge Manager"
#define AppVersion "0.2.0"
#define AppPublisher "P3D4AM"
#define AppExeName "OfficeBridgeManager.exe"
#define DataDir "C:\ProgramData\OfficeBridge"

[Setup]
AppId={{7B5A4C1E-9A3D-4F8B-B6E2-0C9F2A5D8E11}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://github.com/P3D4AM/OfficeBridge-Manager
AppSupportURL=https://github.com/P3D4AM/OfficeBridge-Manager/issues
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
UninstallDisplayIcon={app}\{#AppExeName}
OutputBaseFilename=OfficeBridgeManager-Setup-{#AppVersion}
OutputDir=.
SetupIconFile=..\src\OfficeBridgeManager.App\app.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible

[Languages]
Name: "fa"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
fa.CreateDesktopIcon=ایجاد میان‌بر در دسکتاپ
fa.LaunchProgram=اجرای %1
fa.RemoveDataNote=تنظیمات و نسخه‌های پشتیبان در %1 باقی می‌مانند.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "Additional icons:"

[Files]
; Self-contained publish output (scripts\build-installer.ps1 prepares it)
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: PublishOutputExists

[Dirs]
; Machine-wide data folder used by the app AND the SYSTEM scheduled task.
Name: "{code:DataDirPath}"; Flags: uninsneveruninstall

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Stop ONLY the OfficeBridge xray processes (never v2rayN's own xray).
Filename: "powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ""Get-CimInstance Win32_Process -Filter """"Name='xray.exe'"""" | Where-Object {{ $_.CommandLine -like '*office-bridge.json*' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}"""; Flags: runhidden; RunOnceId: "StopBridge"

[UninstallDelete]
; Remove scheduled task on uninstall (bridge binary/config in ProgramData stay by default).
Type: filesandordirs; Name: "{app}"

[Code]
function DataDirPath(Param: string): string;
begin
  Result := ExpandConstant('{#DataDir}');
end;

function PublishOutputExists(): Boolean;
begin
  Result := FileExists(ExpandConstant('..\publish\win-x64\{#AppExeName}'));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  BridgeWasRunning: Boolean;
  PowerShellCmd: string;
begin
  Result := '';

  // Detect whether the OfficeBridge bridge is running so we can restart it after update.
  BridgeWasRunning := False;
  PowerShellCmd := '$p = Get-CimInstance Win32_Process -Filter ""Name=''xray.exe''"" | Where-Object { $_.CommandLine -like ''*office-bridge.json*'' }; if ($p) { exit 3 } else { exit 0 }';
  Exec('powershell.exe',
       '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + PowerShellCmd + '"',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  BridgeWasRunning := (ResultCode = 3);

  if BridgeWasRunning then begin
    // Stop ONLY processes whose command line references our dedicated config.
    PowerShellCmd := 'Get-CimInstance Win32_Process -Filter ""Name=''xray.exe''"" | Where-Object { $_.CommandLine -like ''*office-bridge.json*'' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }';
    Exec('powershell.exe',
         '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + PowerShellCmd + '"',
         '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(1500);
    // Save state so [Run]/app can decide to restart; the scheduled task keeps boot persistence.
    SaveStringToFile(ExpandConstant('{tmp}\obm_bridge_was_running.flag'), '1', False);
  end;

  // ProgramData (settings/secrets/backups) is NEVER touched by setup.
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then begin
    if FileExists(ExpandConstant('{tmp}\obm_bridge_was_running.flag')) then begin
      // Restart the bridge from its dedicated ProgramData location.
      Exec(ExpandConstant('{#DataDir}\xray.exe'),
           'run -c "' + ExpandConstant('{#DataDir}\office-bridge.json') + '"',
           ExpandConstant('{#DataDir}'), SW_HIDE, ewNoWait, ResultCode);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then begin
    // Remove only OUR scheduled task.
    Exec('schtasks.exe', '/Delete /F /TN "OfficeBridge"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;
