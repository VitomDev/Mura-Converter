; Inno Setup script for Mura Converter. Built by build.ps1.
#define AppName "Mura Converter"
#define AppVersion "2.5.0"
#define AppExe "MuraConverter.exe"

[Setup]
AppId={{6E0B9C1A-3F7D-4C55-9A0E-4D2B7C1E8F21}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=VitomDev
AppPublisherURL=https://github.com/VitomDev/Mura-Converter
; Per-user install: no admin prompt, and yt-dlp can update itself in place.
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
OutputDir=..\dist
OutputBaseFilename=MuraSetup
LicenseFile=..\LICENSE
SetupIconFile=..\Mura Converter\appicon.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "contextmenu"; Description: "Add ""Download copied link with Mura"" to the Explorer right-click menu"; GroupDescription: "{cm:AdditionalIcons}"

[Registry]
; Right-click on a folder background (or the desktop) / on a folder: downloads the copied link into that folder.
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\MuraConverter"; ValueType: string; ValueName: ""; ValueData: "Download copied link with Mura"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\MuraConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#AppExe}"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\MuraConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" --clipboard --dir ""%V"""; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\MuraConverter"; ValueType: string; ValueName: ""; ValueData: "Download copied link here with Mura"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\MuraConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#AppExe}"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\MuraConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" --clipboard --dir ""%1"""; Tasks: contextmenu

[Messages]
; Shown above the license on the wizard's license page.
LicenseLabel3=Mura is free and open source. If you paid for it, you were scammed: the official download is only at github.com/VitomDev. Please read the license below and accept it to continue.

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
; Silent installs (e.g. from Vitool Box) open Mura too; silent upgrades only if it was open.
Filename: "{app}\{#AppExe}"; Flags: nowait; Check: WizardSilent and (IsFirstInstall or WasRunning)

[UninstallDelete]
Type: filesandordirs; Name: "{app}\tools"
; Settings. Leftover partial downloads are deleted below.
Type: filesandordirs; Name: "{userappdata}\MuraConverter"

[Code]
var
  MuraWasRunning, MuraWasInstalled: Boolean;

// Mura holds "MuraConverter.Running" while it is open. Up to 2.4.0 it only had a
// mutex with the user's name.
function MuraIsRunning: Boolean;
var
  User: String;
begin
  User := GetUserNameString;
  StringChangeEx(User, ',', '\,', True);
  Result := CheckForMutexes('MuraConverter.Running,MuraConverter-' + User);
end;

function WasRunning: Boolean;
begin
  Result := MuraWasRunning;
end;

function IsFirstInstall: Boolean;
begin
  Result := not MuraWasInstalled;
end;

// Asked before Setup closes Mura to replace its files (CloseApplications).
function InitializeSetup: Boolean;
begin
  MuraWasRunning := MuraIsRunning;
  MuraWasInstalled := RegKeyExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{6E0B9C1A-3F7D-4C55-9A0E-4D2B7C1E8F21}_is1');
  Result := True;
end;

// "--quit" asks the open Mura to close; its downloads are canceled.
procedure CloseRunningMura;
var
  Code, Attempts: Integer;
begin
  if not MuraIsRunning then Exit;
  if not Exec(ExpandConstant('{app}\{#AppExe}'), '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code) then Exit;
  Attempts := 0;
  while MuraIsRunning and (Attempts < 100) do
  begin
    Sleep(100);
    Attempts := Attempts + 1;
  end;
  // Give the process a moment to exit after its mutex is gone.
  Sleep(500);
end;

function InitializeUninstall: Boolean;
begin
  CloseRunningMura;
  Result := True;
  while Result and MuraIsRunning do
    Result := SuppressibleMsgBox('Mura Converter is still open. Close it and try again.',
      mbError, MB_RETRYCANCEL, IDCANCEL) = IDRETRY;
end;

// Leftover partial downloads go, but not finished ones that could not be moved
// to their folder (each of those has an undelivered.json next to it).
procedure DeletePartialDownloads;
var
  Dir: String;
  Found: TFindRec;
  Pending: Boolean;
begin
  Dir := ExpandConstant('{localappdata}\Temp\MuraConverter');
  Pending := False;
  if FindFirst(Dir + '\*', Found) then
  try
    repeat
      if (Found.Name <> '.') and (Found.Name <> '..') then
      begin
        if Found.Attributes and FILE_ATTRIBUTE_DIRECTORY = 0 then
          DeleteFile(Dir + '\' + Found.Name)
        else if FileExists(Dir + '\' + Found.Name + '\undelivered.json') then
          Pending := True
        else
          DelTree(Dir + '\' + Found.Name, True, True, True);
      end;
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
  if Pending then
    SuppressibleMsgBox('Some finished downloads never reached their folder. They are still in:' + #13#10 + Dir,
      mbInformation, MB_OK, IDOK)
  else
    RemoveDir(Dir);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    DeletePartialDownloads;
end;
