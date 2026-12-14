; The Windows installer (14-12-26): GWS Business Suite, GWS Sentinel and GWS Kanban.
; One program, three Start menu shortcuts. Sentinel and Kanban start it with --workspace <key>, each
; with its own icon and taskbar identity (MacWorkspaceNavigation.WindowsAppId), and each registers
; its gws-workspace-<key>:// link so a page of one opens in the other (as on the Mac).
; Installs for the signed-in person only (no administrator rights), and over the top to update.
; CI (clients.yml, Windows MAUI) builds it with:
;   ISCC.exe /DAppVersion=<version> /DSourceDir=<the built program's folder> /O<output folder> this file

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #error Pass /DSourceDir=<the folder holding GwsBusinessSuite.App.exe>
#endif
#define AppExe "GwsBusinessSuite.App.exe"

[Setup]
AppId={{6B0E4C1F-2D57-4E8A-9B3C-7F14A2D9E605}
AppName=GWS Business Suite
AppVersion={#AppVersion}
AppPublisher=GWS
DefaultDirName={localappdata}\Programs\GWS Business Suite
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=GWS-Business-Suite-Setup-x64
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName=GWS Business Suite
CloseApplications=yes
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "desktopicons"; Description: "Desktop shortcuts"; GroupDescription: "Shortcuts:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\GWS Business Suite"; Filename: "{app}\{#AppExe}"; AppUserModelID: "GWS.BusinessSuite"
Name: "{autoprograms}\GWS Sentinel"; Filename: "{app}\{#AppExe}"; Parameters: "--workspace sentinel"; IconFilename: "{app}\WorkspaceIcons\sentinel.ico"; AppUserModelID: "GWS.BusinessSuite.sentinel"
Name: "{autoprograms}\GWS Kanban"; Filename: "{app}\{#AppExe}"; Parameters: "--workspace kanban"; IconFilename: "{app}\WorkspaceIcons\kanban.ico"; AppUserModelID: "GWS.BusinessSuite.kanban"
Name: "{autodesktop}\GWS Business Suite"; Filename: "{app}\{#AppExe}"; AppUserModelID: "GWS.BusinessSuite"; Tasks: desktopicons
Name: "{autodesktop}\GWS Sentinel"; Filename: "{app}\{#AppExe}"; Parameters: "--workspace sentinel"; IconFilename: "{app}\WorkspaceIcons\sentinel.ico"; AppUserModelID: "GWS.BusinessSuite.sentinel"; Tasks: desktopicons
Name: "{autodesktop}\GWS Kanban"; Filename: "{app}\{#AppExe}"; Parameters: "--workspace kanban"; IconFilename: "{app}\WorkspaceIcons\kanban.ico"; AppUserModelID: "GWS.BusinessSuite.kanban"; Tasks: desktopicons

[Registry]
Root: HKCU; Subkey: "Software\Classes\gws-workspace-sentinel"; ValueType: string; ValueData: "URL:GWS Sentinel"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\gws-workspace-sentinel"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\gws-workspace-sentinel\DefaultIcon"; ValueType: string; ValueData: "{app}\WorkspaceIcons\sentinel.ico"
Root: HKCU; Subkey: "Software\Classes\gws-workspace-sentinel\shell\open\command"; ValueType: string; ValueData: """{app}\{#AppExe}"" --workspace sentinel --launch ""%1"""
Root: HKCU; Subkey: "Software\Classes\gws-workspace-kanban"; ValueType: string; ValueData: "URL:GWS Kanban"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\gws-workspace-kanban"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\gws-workspace-kanban\DefaultIcon"; ValueType: string; ValueData: "{app}\WorkspaceIcons\kanban.ico"
Root: HKCU; Subkey: "Software\Classes\gws-workspace-kanban\shell\open\command"; ValueType: string; ValueData: """{app}\{#AppExe}"" --workspace kanban --launch ""%1"""

[Run]
Filename: "{app}\{#AppExe}"; Description: "Open GWS Business Suite"; Flags: nowait postinstall skipifsilent
