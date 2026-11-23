#ifndef AppVersion
  #define AppVersion "1.0.0-rc.1"
#endif

[Setup]
AppId={{B71B6E01-42B4-4F00-8D2B-9D8E00001001}
AppName=PrintWork
AppVersion={#AppVersion}
AppVerName=PrintWork {#AppVersion}
AppPublisher=Truong Thinh Advertising
DefaultDirName={localappdata}\Programs\PrintWork
DefaultGroupName=PrintWork
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=PrintWork-Setup-{#AppVersion}-x64
SetupIconFile=..\client\src\PrintWork.Desktop\Assets\printwork.ico
UninstallDisplayIcon={app}\PrintWork.Desktop.exe
CloseApplications=no
RestartApplications=no
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "autostart"; Description: "Start PrintWork in system tray on Windows sign-in"
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "PrintWork"; ValueData: """{app}\PrintWork.Desktop.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Files]
Source: "..\client\src\PrintWork.Desktop\bin\Release\net48\*"; DestDir: "{app}"; Excludes: "*.pdb,*.xml"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\PrintWork\PrintWork"; Filename: "{app}\PrintWork.Desktop.exe"
Name: "{userprograms}\PrintWork\Uninstall PrintWork"; Filename: "{uninstallexe}"
Name: "{userdesktop}\PrintWork"; Filename: "{app}\PrintWork.Desktop.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\PrintWork.Desktop.exe"; Description: "Launch PrintWork"; Flags: nowait postinstall skipifsilent
Filename: "{app}\PrintWork.Desktop.exe"; Parameters: "--minimized"; Check: WizardSilent; Flags: nowait

[Code]
const
  SYNCHRONIZE_ACCESS = $00100000;
  WAIT_OBJECT_0 = $00000000;
  WAIT_TIMEOUT = $00000102;
  MAX_WAIT_SLICES = 10;
  WAIT_SLICE_MS = 500;
  APP_MUTEX_NAME = 'Local\PrintWorkDesktopSingleInstance';

function OpenProcess(dwDesiredAccess: DWORD; bInheritHandle: Boolean; dwProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(hHandle: THandle; dwMilliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function WaitForPreviousProcessAndMutex(): Boolean;
var
  PidStr: String;
  RawPid: Integer;
  WaitPid: DWORD;
  ProcHandle: THandle;
  WaitRes: DWORD;
  Slice: Integer;
begin
  PidStr := ExpandConstant('{param:WAITPID|0}');
  RawPid := StrToIntDef(PidStr, 0);
  if RawPid > 0 then
  begin
    WaitPid := RawPid;
    ProcHandle := OpenProcess(SYNCHRONIZE_ACCESS, False, WaitPid);
    if ProcHandle <> 0 then
    begin
      try
        Slice := 0;
        WaitRes := WaitForSingleObject(ProcHandle, WAIT_SLICE_MS);
        while (Slice < MAX_WAIT_SLICES) and (WaitRes = WAIT_TIMEOUT) do
        begin
          Slice := Slice + 1;
          WaitRes := WaitForSingleObject(ProcHandle, WAIT_SLICE_MS);
        end;
      finally
        CloseHandle(ProcHandle);
      end;
    end;
  end;

  Slice := 0;
  while CheckForMutexes(APP_MUTEX_NAME) and (Slice < 30) do
  begin
    Sleep(WAIT_SLICE_MS);
    Slice := Slice + 1;
  end;

  Result := not CheckForMutexes(APP_MUTEX_NAME);
end;

function InitializeSetup(): Boolean;
begin
  Result := WaitForPreviousProcessAndMutex();
  if not Result then
  begin
    if WizardSilent then
    begin
      Log('PrintWork Desktop mutex remained locked after waiting 15 seconds; aborting silent update cleanly.');
    end
    else
    begin
      MsgBox('PrintWork is currently running. Please close it from the system tray and retry.', mbError, MB_OK);
    end;
  end;
end;
