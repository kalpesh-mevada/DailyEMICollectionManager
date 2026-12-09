#ifndef ProductVersion
  #define ProductVersion "1.11.1"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#ifndef SetupOutputDir
  #define SetupOutputDir "..\artifacts"
#endif
#ifdef IsolatedTest
  #define ProductName "Daily EMI Collection Manager (Installer Test)"
  #define ProductId "64E3B26C-0542-4F15-B028-81F5EAD1B965"
  #ifndef TestDataParent
    #define TestDataParent "DailyEMICollectionManager-InstallerTest"
  #endif
  #define DataParent TestDataParent
  #define OperatorGroup "Daily EMI Installer Test Operators"
  #define SetupName "DailyEMICollectionManager-TestSetup-" + ProductVersion + "-x64"
#else
  #define ProductName "Daily EMI Collection Manager"
  #define ProductId "0D6E3F54-628C-4398-AFB8-2CAC95800AF2"
  #define DataParent "DailyEMICollectionManager"
  #define OperatorGroup "Daily EMI Collection Operators"
  #define SetupName "Setup"
#endif

[Setup]
AppId={{{#ProductId}}
AppName={#ProductName}
AppVersion={#ProductVersion}
VersionInfoVersion={#ProductVersion}
SetupIconFile=DailyEMI.ico
DefaultDirName={autopf}\{#ProductName}
DisableDirPage=yes
DisableWelcomePage=no
DefaultGroupName={#ProductName}
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\DailyEMICollectionManager.exe
OutputDir={#SetupOutputDir}
OutputBaseFilename={#SetupName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
PrivilegesRequired=admin
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
CloseApplicationsFilter=*.exe,*.dll
SetupLogging=yes
#ifdef SignedBuild
SignTool=release
SignedUninstaller=yes
#endif

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\doc\User-Guide.html"; DestDir: "{app}\doc"; Flags: ignoreversion
Source: "..\doc\images\*.png"; DestDir: "{app}\doc\images"; Flags: ignoreversion
Source: "..\doc\User-Guide.pdf"; DestDir: "{app}\doc"; Flags: ignoreversion
Source: "..\doc\User-Guide.gu.html"; DestDir: "{app}\doc"; Flags: ignoreversion
Source: "..\doc\User-Guide.gu.pdf"; DestDir: "{app}\doc"; Flags: ignoreversion
Source: "..\doc\images\gu\*.png"; DestDir: "{app}\doc\images\gu"; Flags: ignoreversion
#ifdef GoogleClientFile
Source: "{#GoogleClientFile}"; DestDir: "{app}"; DestName: "google-client.json"; Flags: ignoreversion
#endif

[Icons]
Name: "{group}\{#ProductName}"; Filename: "{app}\DailyEMICollectionManager.exe"; WorkingDir: "{app}"
Name: "{group}\User Guide"; Filename: "{app}\doc\User-Guide.html"; WorkingDir: "{app}\doc"
Name: "{group}\User Guide (PDF)"; Filename: "{app}\doc\User-Guide.pdf"; WorkingDir: "{app}\doc"
Name: "{group}\User Guide - Gujarati (PDF)"; Filename: "{app}\doc\User-Guide.gu.pdf"; WorkingDir: "{app}\doc"
Name: "{autodesktop}\{#ProductName}"; Filename: "{app}\DailyEMICollectionManager.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\DailyEMICollectionManager.exe"; Description: "Launch Application"; WorkingDir: "{app}"; Flags: postinstall nowait skipifsilent runasoriginaluser

[Code]
const
  CurrentSession = $FFFFFFFF;
  SessionUserName = 5;
  SessionDomainName = 7;

function WTSQuerySessionInformation(Server, Session, InfoClass: Cardinal;
  var Buffer: Cardinal; var Bytes: Cardinal): Boolean;
  external 'WTSQuerySessionInformationW@wtsapi32.dll stdcall';
procedure WTSFreeMemory(Buffer: Cardinal);
  external 'WTSFreeMemory@wtsapi32.dll stdcall';
function CopyWideString(Target: String; Source: Cardinal; Capacity: Integer): Cardinal;
  external 'lstrcpynW@kernel32.dll stdcall';

function DataDirectory: String;
begin
  Result := ExpandConstant('{commonappdata}\{#DataParent}\Data');
end;

function RunSystemTool(FileName, Parameters: String): Boolean;
var
  ExitCode: Integer;
begin
  Log(FileName + ' ' + Parameters);
  Result := Exec(ExpandConstant('{sys}\') + FileName, Parameters, '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
  if Result then
  begin
    Log('Exit code: ' + IntToStr(ExitCode));
    Result := ExitCode = 0;
  end;
end;

function SessionText(InfoClass: Cardinal): String;
var
  Buffer, Bytes: Cardinal;
  Terminator: Integer;
begin
  Result := '';
  if not WTSQuerySessionInformation(0, CurrentSession, InfoClass, Buffer, Bytes) then Exit;
  try
    if Bytes > 2 then
    begin
      SetLength(Result, Integer(Bytes div 2));
      CopyWideString(Result, Buffer, Length(Result));
      Terminator := Pos(#0, Result);
      if Terminator > 0 then SetLength(Result, Terminator - 1);
    end;
  finally
    WTSFreeMemory(Buffer);
  end;
end;

function OperatorAccount: String;
var
  UserName, Domain: String;
begin
  Result := Trim(ExpandConstant('{param:DATAUSER|}'));
  if Result <> '' then Exit;
  UserName := SessionText(SessionUserName);
  Domain := SessionText(SessionDomainName);
  if UserName = '' then
  begin
    UserName := GetEnv('USERNAME');
    Domain := GetEnv('USERDOMAIN');
  end;
  Result := UserName;
  if (UserName <> '') and (Domain <> '') then Result := Domain + '\' + UserName;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  AppDir, DataDir, Account, Group, Permissions: String;
begin
  Result := '';
  AppDir := AddBackslash(Lowercase(ExpandConstant('{app}')));
  DataDir := AddBackslash(Lowercase(DataDirectory));
  if (Pos(AppDir, DataDir) = 1) or (Pos(DataDir, AppDir) = 1) then
  begin
    Result := 'The installation folder must be separate from the business data folder.';
    Exit;
  end;
  Account := OperatorAccount;
  if (Pos('"', Account) > 0) or (Pos('/', Account) > 0) or (Pos(':', Account) > 0) or
     (Pos(#13, Account) > 0) or (Pos(#10, Account) > 0) then
  begin
    Result := 'Enter a Windows account in COMPUTER\username or DOMAIN\username format.';
    Exit;
  end;
  Group := '"{#OperatorGroup}"';
  if not RunSystemTool('net.exe', 'localgroup ' + Group) then
    if not RunSystemTool('net.exe', 'localgroup ' + Group + ' /add') then
    begin
      Result := 'Setup could not create the local Windows operator group.';
      Exit;
    end;
  if not ForceDirectories(DataDirectory) then
  begin
    Result := 'Setup could not create the persistent data folder.';
    Exit;
  end;
  Permissions := '"' + DataDirectory + '" /grant:r "*S-1-5-18:(OI)(CI)F" ' +
    '"*S-1-5-32-544:(OI)(CI)F" "' + GetEnv('COMPUTERNAME') + '\{#OperatorGroup}:(OI)(CI)M"';
  if not RunSystemTool('icacls.exe', Permissions) or
    not RunSystemTool('icacls.exe', '"' + DataDirectory + '" /inheritance:r') then
  begin
    Result := 'Setup could not secure the persistent business data folder.';
    Exit;
  end;
  if (Account <> '') and
    not RunSystemTool('icacls.exe', '"' + DataDirectory + '" /grant "' + Account + ':(OI)(CI)M"') then
    Result := 'Setup could not give your Windows account access to the business records. Sign in to the account that will use the application and run Setup again.';
end;
