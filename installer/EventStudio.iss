; EventStudio installer (§14, Inno Setup 6). Build:
;   iscc /DAppVersion=0.5.0 /DPublishDir=..\publish installer\EventStudio.iss
; Silent install:   EventStudio-Setup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
; Silent uninstall: "C:\Program Files\EventStudio\unins000.exe" /VERYSILENT [/DELETEDATA=1]

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef Compression
  ; CI test builds pass /DCompression=lzma2/fast (much quicker); release builds keep the smallest download.
  #define Compression "lzma2/max"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif

#define AppName "EventStudio"
#define AppExe "EventStudio.exe"
#define FirewallRule "EventStudio (guests)"
#define PhoneFirewallRule "EventStudio (phone camera)"

[Setup]
; AppId must never change: it is how upgrades find the existing installation.
AppId={{5D7C3E91-4B6A-4E0F-9C2D-8A1B7F3E6C40}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Pure Heart Events
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=Output
OutputBaseFilename=EventStudio-Setup-{#AppVersion}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 10 22H2 or later (NFR-06)
MinVersion=10.0.19045
PrivilegesRequired=admin
; D-041: "Install for me only" needs no administrator rights (installs to %LocalAppData%\Programs, no firewall rule;
; guests on other devices then need the rule added once from Settings or by an administrator).
; Silent per-user install: /CURRENTUSER
PrivilegesRequiredOverridesAllowed=dialog commandline
UsedUserAreasWarning=no
WizardStyle=modern
#ifdef Sign
; D-063: sign the installer and its uninstaller ("EventStudio Live"). ISCC gets /DSign and /Ses_sign=<signtool command>.
SignTool=es_sign
SignedUninstaller=yes
#endif
Compression={#Compression}
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
VersionInfoVersion={#AppVersion}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "autostart"; Description: "Start EventStudio when Windows starts"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Dirs]
; Data folder: normal (non-admin) users must be able to write events, logs and recordings (NFR-06).
Name: "{commonappdata}\EventStudio"; Permissions: users-modify; Check: IsAdminInstallMode

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; D-139: self-update (the task that installs EventStudio's own updates, and what opens EventStudio again after).
Source: "update\*.ps1"; DestDir: "{app}\update"; Flags: ignoreversion

[Icons]
; One Start-menu entry (no sub-folder, current Windows convention). Uninstall via Settings → Apps.
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon
Name: "{autostartup}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: autostart

[Run]
; FR-NET-02: inbound firewall rule for the guest ports (LAN 8080, HTTP 80, HTTPS 443).
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#FirewallRule}"""; Flags: runhidden; StatusMsg: "Configuring Windows Firewall..."; Check: IsAdminInstallMode
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#FirewallRule}"" dir=in action=allow protocol=TCP localport=80,443,8080 program=""{app}\{#AppExe}"" profile=any"; Flags: runhidden; Check: IsAdminInstallMode
; D-050: the phone camera's WebRTC relay receives video on port 8189 UDP/TCP (its only port reachable from outside).
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#PhoneFirewallRule}"""; Flags: runhidden; Check: IsAdminInstallMode
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#PhoneFirewallRule}"" dir=in action=allow program=""{app}\mediamtx\mediamtx.exe"" profile=any"; Flags: runhidden; Check: IsAdminInstallMode
; D-139: the scheduled task that installs EventStudio's own updates as SYSTEM (administrator installs only).
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\update\register-task.ps1"" -AppDir ""{app}"""; Flags: runhidden; StatusMsg: "Setting up automatic updates..."; Check: IsAdminInstallMode
; Never when silent: a silent install may be the update task (SYSTEM), and relaunch.ps1 opens EventStudio as the user.
Filename: "{app}\{#AppExe}"; Description: "Start EventStudio now"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#FirewallRule}"""; Flags: runhidden; RunOnceId: "RemoveFirewallRule"; Check: IsAdminInstallMode
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#PhoneFirewallRule}"""; Flags: runhidden; RunOnceId: "RemovePhoneFirewallRule"; Check: IsAdminInstallMode
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""\EventStudio\Update"" /F"; Flags: runhidden; RunOnceId: "RemoveUpdateTask"; Check: IsAdminInstallMode

[Code]
var
  DeleteData: Boolean;

// §14: the uninstaller keeps events and recordings unless the user asks (or /DELETEDATA=1 when silent).
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    DeleteData := ExpandConstant('{param:DELETEDATA|0}') = '1';
    if (not DeleteData) and (not UninstallSilent) then
      DeleteData := MsgBox('Also delete all events, recordings, settings and the HTTPS certificate?' + #13#10#13#10 +
        'Choose No to keep them (recommended) — they will be there if you install EventStudio again.',
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  end;
  if (CurUninstallStep = usPostUninstall) and DeleteData then
  begin
    DataDir := ExpandConstant('{commonappdata}\EventStudio');
    if DirExists(DataDir) then DelTree(DataDir, True, True, True);
    // D-041 fallback location when %ProgramData% was not writable for this user.
    DataDir := ExpandConstant('{localappdata}\EventStudio');
    if DirExists(DataDir) then DelTree(DataDir, True, True, True);
  end;
end;
