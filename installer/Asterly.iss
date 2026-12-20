#define MyAppName "Asterly"
#define MyAppVersion "1.8.0"
#define MyAppPublisher "Asterly"
#define MyAppExeName "Asterly.exe"

[Setup]
AppId={{8D6B4F1C-2A77-4E90-9A1D-6C3D4B7E8F21}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
OutputDir=..\publish
OutputBaseFilename=Asterly-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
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
; Issue #224: no skipifsilent here - that flag is what left Asterly stopped until the next sign-in after every silent
; self-update, because GitHubUpdateService installs with /VERYSILENT. The app hands the relaunch to the installer and
; exits with a clean marker, so this line is the only thing that brings it back; runascurrentuser keeps the tray in the
; user's session rather than elevated.
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall runascurrentuser

[UninstallRun]
; Issue #209: the watchdog task must not outlive the exe it points at, or it fails every minute forever and leaves a
; stale persistence entry behind. Removal goes through the app's own switch so the task name stays defined in exactly
; one place (WatchdogTask.TaskName); the switch exits 0 on machines that never had the task.
Filename: "{app}\{#MyAppExeName}"; Parameters: "--unregister-watchdog"; Flags: runhidden; RunOnceId: "RemoveWatchdog"
