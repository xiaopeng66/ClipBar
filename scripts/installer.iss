; ClipBar installer (Inno Setup 6).
; Build with scripts\build-installer.ps1, which passes the source exe, the icon and the version.
; Per-user by default: {autopf} resolves to %LOCALAPPDATA%\Programs when PrivilegesRequired=lowest,
; so a normal user can install without UAC. The command line also supports /ALLUSERS.
;
; The uninstaller deliberately keeps %LOCALAPPDATA%\ClipBar (history, images, settings): removing
; the program must not destroy the user's clipboard history.

#ifndef SourceExe
  #error Pass /DSourceExe=<path to ClipBar.exe> to ISCC.
#endif
#ifndef SourceIcon
  #error Pass /DSourceIcon=<path to app.ico> to ISCC.
#endif
#ifndef MyVersion
  #define MyVersion "1.2.1"
#endif

[Setup]
AppId={{9F1C2E47-6B3A-4C58-9E2D-7B4A1F8C5D30}
AppName=ClipBar
AppVersion={#MyVersion}
AppVerName=ClipBar {#MyVersion}
VersionInfoVersion={#MyVersion}.0
VersionInfoProductVersion={#MyVersion}.0
AppPublisher=ClipBar contributors
AppPublisherURL=https://clipbar.us.ci
AppSupportURL=https://clipbar.us.ci
AppUpdatesURL=https://github.com/xiaopeng66/ClipBar/releases/latest
DefaultDirName={autopf}\ClipBar
DefaultGroupName=ClipBar
DisableProgramGroupPage=yes
UsePreviousTasks=no
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
OutputBaseFilename=ClipBar-Setup-{#MyVersion}
SetupIconFile={#SourceIcon}
UninstallDisplayIcon={app}\ClipBar.exe
UninstallDisplayName=ClipBar
UninstallLogMode=overwrite
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
CloseApplications=yes
RestartApplications=no
AllowNoIcons=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl,{#SourcePath}\installer\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "{cm:AutoStartProgram,ClipBar}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; DestName: "ClipBar.exe"; Flags: ignoreversion
Source: "{#SourceIcon}"; DestDir: "{app}"; DestName: "ClipBar.ico"; Flags: ignoreversion

[Icons]
Name: "{group}\ClipBar"; Filename: "{app}\ClipBar.exe"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallProgram,ClipBar}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\ClipBar"; Filename: "{app}\ClipBar.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; \
    ValueName: "ClipBar"; ValueData: "{code:GetStartupCommand}"; Tasks: startup; \
    Flags: createvalueifdoesntexist; Check: CanCreateStartupValue

[Run]
Filename: "{app}\ClipBar.exe"; Description: "{cm:LaunchProgram,ClipBar}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; The uninstaller already removes every file it installed. Do not recurse through {app}:
; a portable.marker beside the installed exe puts live history in {app}\data, and a recursive
; delete destroyed it together with any other file the user kept there (F-001). Remove the
; folder only when nothing else remains.
Type: dirifempty; Name: "{app}"

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

function GetStartupCommand(Param: String): String;
begin
  Result := ExpandConstant('"{app}\ClipBar.exe"');
  if FileExists(ExpandConstant('{app}\portable.marker')) then
    Result := Result + ExpandConstant(' --data-dir "{app}\data"');
end;

function CanCreateStartupValue: Boolean;
var
  Names: TArrayOfString;
  Index: Integer;
begin
  Result := False;
  if not RegGetValueNames(HKCU, RunKey, Names) then
    Exit;
  for Index := 0 to GetArrayLength(Names) - 1 do
    if (CompareText(Names[Index], 'ClipBar') = 0) or
       (CompareText(Names[Index], 'Clipboard11') = 0) then
      Exit;
  Result := True;
end;

function TargetsThisInstall(Command: String): Boolean;
var
  Expected, Separator: String;
begin
  Result := False;
  Command := Trim(Command);
  Expected := ExpandConstant('{app}\ClipBar.exe');
  if Copy(Command, 1, 1) = '"' then
    Expected := '"' + Expected + '"'
  else if (Pos(' ', Expected) > 0) or (Pos(#9, Expected) > 0) then
    Exit;
  if CompareText(Copy(Command, 1, Length(Expected)), Expected) <> 0 then
    Exit;
  Separator := Copy(Command, Length(Expected) + 1, 1);
  Result := (Separator = '') or (Separator = ' ') or (Separator = #9);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
begin
  if CurUninstallStep = usPostUninstall then
    if RegQueryStringValue(HKCU, RunKey, 'ClipBar', Command) then
      if TargetsThisInstall(Command) then
        RegDeleteValue(HKCU, RunKey, 'ClipBar');
end;
