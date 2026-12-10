; TimeVault installer (Inno Setup 6)
; Build: iscc /DAppVersion=0.1.0 /DPublishDir=..\publish installer\TimeVault.iss

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif

[Setup]
AppId={{6F3E7B0A-6C1D-4E5B-9A57-54696D655661}
AppName=TimeVault
AppVersion={#AppVersion}
AppPublisher=Vítek Parma
DefaultDirName={autopf}\TimeVault
DefaultGroupName=TimeVault
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=TimeVault-Setup-{#AppVersion}
SetupIconFile=..\assets\timevault.ico
UninstallDisplayIcon={app}\TimeVault.exe
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
WizardStyle=modern
CloseApplications=yes

[Languages]
Name: "czech"; MessagesFile: "compiler:Languages\Czech.isl"

[Tasks]
Name: "autostart"; Description: "Spouštět ikonu TimeVault po přihlášení"; Flags: checkedonce

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Dirs]
Name: "{commonappdata}\TimeVault"

[Icons]
Name: "{group}\TimeVault"; Filename: "{app}\TimeVault.exe"; Parameters: "--show"
Name: "{autodesktop}\TimeVault"; Filename: "{app}\TimeVault.exe"; Parameters: "--show"

[Registry]
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TimeVault"; \
  ValueData: """{app}\TimeVault.exe"""; Flags: uninsdeletevalue; Tasks: autostart

Root: HKCR; Subkey: "*\shell\TimeVault"; ValueType: string; ValueData: "TimeVault – historie verzí"; Flags: uninsdeletekey
Root: HKCR; Subkey: "*\shell\TimeVault"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\TimeVault.exe"
Root: HKCR; Subkey: "*\shell\TimeVault\command"; ValueType: string; ValueData: """{app}\TimeVault.exe"" --history ""%1"""
Root: HKCR; Subkey: "Directory\shell\TimeVault"; ValueType: string; ValueData: "TimeVault – historie verzí"; Flags: uninsdeletekey
Root: HKCR; Subkey: "Directory\shell\TimeVault"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\TimeVault.exe"
Root: HKCR; Subkey: "Directory\shell\TimeVault\command"; ValueType: string; ValueData: """{app}\TimeVault.exe"" --history ""%1"""

[Run]
Filename: "{sys}\sc.exe"; Parameters: "create TimeVault binPath= ""\""{app}\TimeVault.Service.exe\"""" start= delayed-auto DisplayName= ""TimeVault zálohování"""; Flags: runhidden waituntilterminated; StatusMsg: "Registruji službu…"
Filename: "{sys}\sc.exe"; Parameters: "config TimeVault binPath= ""\""{app}\TimeVault.Service.exe\"""" start= delayed-auto"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "description TimeVault ""Zálohuje vybrané složky na síťový disk, USB disk nebo do cloudu podle plánu (TimeVault)."""; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "failure TimeVault reset= 86400 actions= restart/60000/restart/60000/restart/300000"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "start TimeVault"; Flags: runhidden waituntilterminated; StatusMsg: "Spouštím službu…"
Filename: "{app}\TimeVault.exe"; Parameters: "--show"; Description: "Otevřít TimeVault"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "delete TimeVault"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteSvc"

[Code]
// Stops the service (and WAITS until it is really stopped – "sc stop" only asks) and kills every process
// running from the install folder (tray of any user, service, rclone helper), so no file stays locked.
procedure StopTimeVault();
var
  Script, Path: String;
  ResultCode: Integer;
begin
  Path := ExpandConstant('{tmp}\timevault-stop.ps1');
  Script :=
    '$ErrorActionPreference = "SilentlyContinue"' + #13#10 +
    '$app = "' + ExpandConstant('{app}') + '"' + #13#10 +
    'if (Get-Service TimeVault) {' + #13#10 +
    '  Stop-Service TimeVault -Force -NoWait' + #13#10 +
    '  $deadline = (Get-Date).AddSeconds(60)' + #13#10 +
    '  while ((Get-Service TimeVault).Status -ne "Stopped" -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }' + #13#10 +
    '}' + #13#10 +
    'for ($i = 0; $i -lt 20; $i++) {' + #13#10 +
    '  $p = Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith($app, [StringComparison]::OrdinalIgnoreCase) }' + #13#10 +
    '  if (-not $p) { break }' + #13#10 +
    '  $p | Stop-Process -Force' + #13#10 +
    '  Start-Sleep -Milliseconds 500' + #13#10 +
    '}';
  SaveStringToFile(Path, Script, False);
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + Path + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  DeleteFile(Path);
end;

// Upgrade: free all files before they are replaced.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopTimeVault();
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then StopTimeVault();
end;
