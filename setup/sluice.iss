; Inno Setup script for Sluice.
; Build the payload first:  pwsh build.ps1
; Then compile this with Inno Setup 6 (iscc setup\sluice.iss).

#define AppName      "Sluice"
#define AppVersion   "0.1.0"
#define AppPublisher "Eden Kabamba"
#define AppExe       "Sluice.App.exe"
#define BridgeExe    "Sluice.Bridge.exe"
#define HostName     "com.sluice.bridge"
; The extension pins its own ID with a public key in its manifest, so this never
; changes and nothing has to be pasted anywhere. See tools/make-extension-key.py.
#define ExtensionId  "iobcablenibhmbnlpoicmihndbihffkp"

[Setup]
AppId={{9C2B6F41-4E8A-4C1D-9F33-7A51D2E8B604}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
OutputDir=..\dist
OutputBaseFilename=Sluice-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
; Per-user by default so no admin prompt is needed; the native-messaging keys this writes
; are per-user anyway, so asking for admin would buy nothing.
PrivilegesRequiredOverridesAllowed=dialog
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
SetupIconFile=..\src\Sluice.App\Assets\sluice.ico

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon";  Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "startup";      Description: "Start {#AppName} when Windows starts"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
Source: "..\dist\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\src\Sluice.App\Assets\sluice.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\src\Sluice.Extension\*"; DestDir: "{app}\extension"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "com.sluice.bridge.json,EXTENSION_ID"

[Icons]
Name: "{group}\{#AppName}";          Filename: "{app}\{#AppExe}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}";     Filename: "{app}\{#AppExe}"; Tasks: desktopicon
Name: "{userstartup}\{#AppName}";     Filename: "{app}\{#AppExe}"; Parameters: "--tray"; Tasks: startup

[Registry]
; Native messaging host registration. Per-user keys: no admin needed, and the user can find
; and remove them. The app can re-run this itself from Options -> Connect browsers.
Root: HKCU; Subkey: "Software\Google\Chrome\NativeMessagingHosts\{#HostName}"; \
  ValueType: string; ValueName: ""; ValueData: "{app}\{#HostName}.json"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Edge\NativeMessagingHosts\{#HostName}"; \
  ValueType: string; ValueName: ""; ValueData: "{app}\{#HostName}.json"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\{#HostName}"; \
  ValueType: string; ValueName: ""; ValueData: "{app}\{#HostName}.json"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Vivaldi\NativeMessagingHosts\{#HostName}"; \
  ValueType: string; ValueName: ""; ValueData: "{app}\{#HostName}.json"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Opera Software\NativeMessagingHosts\{#HostName}"; \
  ValueType: string; ValueName: ""; ValueData: "{app}\{#HostName}.json"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Chromium\NativeMessagingHosts\{#HostName}"; \
  ValueType: string; ValueName: ""; ValueData: "{app}\{#HostName}.json"; Flags: uninsdeletekey

[Run]
Filename: "{app}\{#AppExe}"; Description: "Start {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: files; Name: "{app}\{#HostName}.json"

[Code]

procedure WriteNativeHostManifest;
var
  Json, EscapedPath: string;
begin
  // A Windows path inside JSON needs its backslashes escaped. Escape the path on its own,
  // not the whole document, so the structure is never touched.
  EscapedPath := AddBackslash(ExpandConstant('{app}')) + '{#BridgeExe}';
  // Pascal strings have no backslash escapes: '\' is one backslash, '\\' is two.
  StringChangeEx(EscapedPath, '\', '\\', True);

  Json :=
    '{' + #13#10 +
    '  "name": "{#HostName}",' + #13#10 +
    '  "description": "Sluice native messaging bridge",' + #13#10 +
    '  "path": "' + EscapedPath + '",' + #13#10 +
    '  "type": "stdio",' + #13#10 +
    '  "allowed_origins": [' + #13#10 +
    '    "chrome-extension://{#ExtensionId}/"' + #13#10 +
    '  ]' + #13#10 +
    '}' + #13#10;

  SaveStringToFile(ExpandConstant('{app}\{#HostName}.json'), Json, False);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    WriteNativeHostManifest;
end;
