#ifndef AppVersion
  #error AppVersion must be supplied by package-desktop.ps1
#endif
#ifndef SourceDir
  #error SourceDir must be supplied by package-desktop.ps1
#endif
#ifndef OutputDir
  #error OutputDir must be supplied by package-desktop.ps1
#endif

[Setup]
#ifdef SignDesktop
SignTool=production
SignedUninstaller=yes
#endif
AppId={{DB9EB688-8CC9-4CA8-908E-5658412F8E25}
AppName=cleanup
AppVersion={#AppVersion}
AppPublisher=(wired-in) community
AppPublisherURL=https://cleanup-wiredin.vercel.app
AppSupportURL=https://discord.gg/5kRtCcNWU6
AppUpdatesURL=https://github.com/wiredincorp/cleanup/releases
DefaultDirName={localappdata}\Programs\cleanup
DefaultGroupName=cleanup
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
UninstallDisplayIcon={app}\Cleanup.exe
UninstallDisplayName=cleanup
OutputDir={#OutputDir}
OutputBaseFilename=cleanup-{#AppVersion}-windows-x64-setup
SetupIconFile={#SourceDir}\Assets\Cleanup.ico
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
CloseApplications=no
RestartApplications=no
AppMutex=Local\Cleanup.Desktop.MainWindow
UsePreviousAppDir=yes

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Icons]
Name: "{autoprograms}\cleanup"; Filename: "{app}\Cleanup.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\cleanup"; Filename: "{app}\Cleanup.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\Cleanup.exe"; Description: "Open cleanup"; Flags: nowait postinstall skipifsilent runasoriginaluser
; In-app updates run this setup silently with /RELAUNCH=1, so cleanup reopens once the new version is in place.
Filename: "{app}\Cleanup.exe"; Flags: nowait runasoriginaluser; Check: RelaunchAfterUpdate

; Deliberately do not delete %LOCALAPPDATA%\Cleanup on uninstall.

[Code]
const
  SYNCHRONIZE = $00100000;

function OpenProcess(Access: Cardinal; Inherit: Boolean; ProcessId: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

{ An in-app update passes /WAITPID=<id> so its files are no longer in use before they are replaced. }
function InitializeSetup(): Boolean;
var
  ProcessId: Cardinal;
  Process: THandle;
begin
  ProcessId := StrToIntDef(ExpandConstant('{param:WAITPID|0}'), 0);
  if ProcessId <> 0 then
  begin
    Process := OpenProcess(SYNCHRONIZE, False, ProcessId);
    if Process <> 0 then
    begin
      WaitForSingleObject(Process, 30000);
      CloseHandle(Process);
    end;
  end;
  Result := True;
end;

function RelaunchAfterUpdate(): Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;