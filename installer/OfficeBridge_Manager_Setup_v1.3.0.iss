#define MyAppName "OfficeBridge Manager"
#define MyAppVersion "1.3.0"
#define MyAppPublisher "OfficeBridge"
#define MyAppExeName "OfficeBridge_Manager_1.3.0.exe"
[Setup]
AppId={{A7B3A58A-DB4D-4C8D-9F62-9D8F14C11A20}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\OfficeBridge Manager
DefaultGroupName={#MyAppName}
OutputDir=installer
OutputBaseFilename=OfficeBridge_Manager_Setup_v1.3.0
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
UninstallDisplayIcon={app}\{#MyAppExeName}
[Files]
Source: "dist\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon
[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional icons:"
[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent
