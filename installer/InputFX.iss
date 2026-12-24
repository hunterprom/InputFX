; Makes InputFX-Setup.exe. Built by .github/workflows/build.yml:
;   iscc /DAppVersion=1.2.0 /DSource=..\publish\app /O..\out installer\InputFX.iss
; Installs for the current user only, so Windows never asks for an administrator.
#ifndef AppVersion
  #error Pass /DAppVersion=x.y.z
#endif
#ifndef Source
  #define Source "..\publish\app"
#endif

[Setup]
AppId={{6B0E5C5B-7E0B-4B0C-9C2E-1F0D7C1F1A11}
AppName=InputFX
AppVersion={#AppVersion}
AppVerName=InputFX {#AppVersion}
AppPublisher=InputFX
AppPublisherURL=https://github.com/hunterprom/InputFX
AppSupportURL=https://github.com/hunterprom/InputFX/issues
VersionInfoVersion={#AppVersion}
PrivilegesRequired=lowest
DefaultDirName={autopf}\InputFX
DisableProgramGroupPage=yes
DisableReadyPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputBaseFilename=InputFX-Setup
SetupIconFile=..\src\InputFX\Assets\InputFX.ico
UninstallDisplayIcon={app}\InputFX.exe
UninstallDisplayName=InputFX
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
CloseApplications=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Put an InputFX icon on the desktop"

[InstallDelete]
; files of an older version that the new one no longer has
Type: files; Name: "{app}\*.dll"

[Files]
Source: "{#Source}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\docs\THIRD-PARTY.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\InputFX"; Filename: "{app}\InputFX.exe"
Name: "{autodesktop}\InputFX"; Filename: "{app}\InputFX.exe"; Tasks: desktopicon

[Registry]
; "Start with Windows" was already on, maybe for a copy in another folder: let it start this one
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "InputFX"; ValueData: """{app}\InputFX.exe"" --minimized"; Check: StartsWithWindows

[Run]
Filename: "{app}\InputFX.exe"; Description: "Open InputFX now"; Flags: nowait postinstall skipifsilent

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  Running = 'InputFX.SingleInstance.7c1f';
  EVENT_MODIFY_STATE = 2;

function OpenEvent(Access: DWORD; Inherit: BOOL; Name: String): THandle; external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Event: THandle): BOOL; external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL; external 'CloseHandle@kernel32.dll stdcall';

{ Asks a running InputFX to close the normal way, which also gives the lights back. A save into a mouse takes a few seconds. }
function CloseInputFX: Boolean;
var
  Event: THandle;
  I: Integer;
begin
  if CheckForMutexes(Running) then
  begin
    Event := OpenEvent(EVENT_MODIFY_STATE, False, 'InputFX.Quit.7c1f');
    if Event <> 0 then
    begin
      SetEvent(Event);
      CloseHandle(Event);
      for I := 1 to 100 do
      begin
        if not CheckForMutexes(Running) then Break;
        Sleep(200);
      end;
      Sleep(500);
    end;
  end;
  Result := not CheckForMutexes(Running);
end;

{ Version 1.1.2 and older do not listen for the request, so the person has to close them. }
function CloseOrAsk: Boolean;
begin
  Result := CloseInputFX;
  while not Result do
  begin
    if SuppressibleMsgBox('InputFX is still open.' + #13#10#13#10 +
      'Right-click its icon near the clock (bottom right of the screen), choose "Quit InputFX", then press Retry.',
      mbInformation, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then Exit;
    Result := CloseInputFX;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not CloseOrAsk then Result := 'InputFX is still open. Quit it from its icon near the clock, then run this installer again.';
end;

function StartsWithWindows: Boolean;
begin
  Result := RegValueExists(HKEY_CURRENT_USER, RunKey, 'InputFX');
end;

function InitializeUninstall: Boolean;
begin
  Result := CloseOrAsk;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Command, Settings: String;
begin
  if (Step = usUninstall) and RegQueryStringValue(HKEY_CURRENT_USER, RunKey, 'InputFX', Command) and (Pos(Lowercase(ExpandConstant('{app}\')), Lowercase(Command)) > 0) then
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, 'InputFX');
  if Step <> usPostUninstall then Exit;
  Settings := ExpandConstant('{userappdata}\InputFX');
  if DirExists(Settings) then
    if SuppressibleMsgBox('Also delete your InputFX settings, profiles and macros?' + #13#10#13#10 +
      'Choose No if you may install InputFX again.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(Settings, True, True, True);
end;
