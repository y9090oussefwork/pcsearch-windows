#define MyAppName "PCSearch"
#define MyAppVersion "1.3.0"
#define MyAppPublisher "PCSearch contributors"
#define MyAppExeName "PCSearch.exe"
#define MyAppUrl "https://github.com/y9090oussefwork/pcsearch-windows"

[Setup]
AppId={{AA77FB99-CE5A-4B0D-94DB-9032647F99D4}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppUrl}
AppSupportURL={#MyAppUrl}/issues
AppUpdatesURL={#MyAppUrl}/releases
DefaultDirName={autopf}\PCSearch
UsePreviousAppDir=no
DefaultGroupName=PCSearch
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\artifacts\installer
OutputBaseFilename=PCSearch-Setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\PCSearch.App\Assets\PCSearch.ico
LicenseFile=..\LICENSE
UninstallDisplayIcon={app}\{#MyAppExeName}
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=Private offline AI file search for Windows
VersionInfoCopyright=Copyright (c) 2026 PCSearch contributors
SetupLogging=yes
CloseApplications=yes
RestartApplications=no

[Files]
Source: "..\artifacts\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "redist\vc_redist.x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Icons]
Name: "{group}\PCSearch"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\PCSearch"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Run]
Filename: "{sys}\sc.exe"; Parameters: "create PCSearchJournal binPath= ""{app}\JournalService\PCSearch.JournalService.exe"" start= delayed-auto obj= LocalSystem DisplayName= ""PCSearch Journal Service"""; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "config PCSearchJournal binPath= ""{app}\JournalService\PCSearch.JournalService.exe"" start= delayed-auto obj= LocalSystem DisplayName= ""PCSearch Journal Service"""; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "description PCSearchJournal ""Provides read-only NTFS journal recovery for PCSearch."""; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "sidtype PCSearchJournal unrestricted"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "failure PCSearchJournal reset= 86400 actions= restart/5000/restart/15000/restart/60000"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "start PCSearchJournal"; Flags: runhidden waituntilterminated
Filename: "{app}\{#MyAppExeName}"; Description: "Launch PCSearch"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\net.exe"; Parameters: "stop PCSearchJournal /y"; Flags: runhidden waituntilterminated; RunOnceId: "StopPCSearchJournal"
Filename: "{sys}\sc.exe"; Parameters: "delete PCSearchJournal"; Flags: runhidden waituntilterminated; RunOnceId: "DeletePCSearchJournal"

[Code]
var
  VCRuntimeNeedsRestart: Boolean;
  RemoveUserData: Boolean;

function HasUninstallParameter(const Name: String): Boolean;
var
  Index: Integer;
begin
  Result := False;
  for Index := 1 to ParamCount do
  begin
    if CompareText(ParamStr(Index), Name) = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function InitializeUninstall(): Boolean;
begin
  RemoveUserData := HasUninstallParameter('/REMOVEUSERDATA');
  if not RemoveUserData then
  begin
    RemoveUserData := SuppressibleMsgBox(
      'Also remove the local PCSearch index and settings for this Windows account?' + #13#10 + #13#10 +
      'Your original files are never removed. Choose No to keep the index for a future reinstall.',
      mbConfirmation, MB_YESNO, IDNO) = IDYES;
  end;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
  BootstrapPath: String;
begin
  if (CurUninstallStep = usUninstall) and RemoveUserData then
  begin
    BootstrapPath := ExpandConstant('{localappdata}\PCSearch\bootstrap-settings.json');
    if not Exec(ExpandConstant('{app}\{#MyAppExeName}'),
      '--purge-user-data --bootstrap-path "' + BootstrapPath + '"',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    begin
      SuppressibleMsgBox(
        'PCSearch could not remove all local index data. The application itself will still be uninstalled.',
        mbError, MB_OK, IDOK);
    end;
  end;
end;

procedure InstallVCRuntime;
var
  ResultCode: Integer;
begin
  if not Exec(ExpandConstant('{tmp}\vc_redist.x64.exe'),
    '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated,
    ResultCode) then
  begin
    RaiseException('The bundled Microsoft Visual C++ runtime could not be started.');
  end;

  if (ResultCode <> 0) and (ResultCode <> 1638) and (ResultCode <> 3010) then
  begin
    RaiseException(Format('The bundled Microsoft Visual C++ runtime failed with exit code %d.', [ResultCode]));
  end;

  VCRuntimeNeedsRestart := ResultCode = 3010;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    InstallVCRuntime;
end;

function NeedRestart(): Boolean;
begin
  Result := VCRuntimeNeedsRestart;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  { Stop the privileged reader before files are replaced during an upgrade. }
  Exec(ExpandConstant('{sys}\net.exe'), 'stop PCSearchJournal /y', '', SW_HIDE,
    ewWaitUntilTerminated, ResultCode);
  Result := '';
end;
