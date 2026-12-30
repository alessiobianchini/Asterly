#define MyAppName "Asterly"
; The build passes /DMyAppVersion; the fallback only marks a script compiled by hand.
#ifndef MyAppVersion
#define MyAppVersion "0.0.0"
#endif
#define MyAppPublisher "Asterly"
#define MyAppExeName "Asterly.exe"

[Setup]
AppId={{8D6B4F1C-2A77-4E90-9A1D-6C3D4B7E8F21}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
OutputDir=..\publish
OutputBaseFilename=Asterly-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Issue #1041: publish our presence so the watchdog skips its turn instead of starting the old build while this Setup
; holds {app}\Asterly.exe (that race made a silent install exit 5). Both namespaces: a double-click install lands in
; the session one, a deployment tool running as SYSTEM in the global one. The names are pinned by a Desktop test.
SetupMutex=Asterly.Setup,Global\Asterly.Setup
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=..\src\Asterly.Desktop\Assets\asterly.ico

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "italian"; MessagesFile: "compiler:Languages\Italian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Start {#MyAppName} when I sign in to Windows (keeps the bots running)"; GroupDescription: "Background:"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Asterly"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue; Tasks: startup
; Issue 433: the entry of a build from before the rename pointed at MAFBot.exe, which is removed below.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "MAFBot"; Flags: deletevalue; Tasks: startup

[InstallDelete]
; Issue 433: an upgrade over a build from before the rename leaves the old executable beside the new one.
Type: files; Name: "{app}\MAFBot.exe"

[Files]
Source: "..\publish\Asterly-win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; Issue #224: per-user silent self-updates must relaunch the tray after the installer. Machine installs leave launch
; to the standard user, never the elevated installer.
; Issue 1029: through Explorer, which hands the launch to the running shell. Started directly, the app inherits Setup's
; RedirectionGuard (an Inno Setup defect while Setup is not elevated) and bot terminals cannot follow junctions.
Filename: "{win}\explorer.exe"; Parameters: """{app}\{#MyAppExeName}"""; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall runascurrentuser; Check: not IsAdminInstallMode

[UninstallRun]
; Issue #209: the watchdog task must not outlive the exe it points at, or it fails every minute forever and leaves a
; stale persistence entry behind. Removal goes through the app's own switch so the task name stays defined in exactly
; one place (WatchdogTask.TaskName); the switch exits 0 on machines that never had the task.
Filename: "{app}\{#MyAppExeName}"; Parameters: "--unregister-watchdog"; Flags: runhidden; RunOnceId: "RemoveWatchdog"
