; Ghost Display Installer Script (Inno Setup 6)

#define MyAppName "Ghost Display"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "Vxiom"
#define MyAppURL "https://github.com/Vxiom/ghost-display"
#define MyAppExeName "GhostDisplay.App.exe"

[Setup]
AppId={{9E3E5C2A-8C62-4F55-9D1C-7A3B2E1F4410}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\Ghost Display
DefaultGroupName=Ghost Display
AllowNoIcons=yes
LicenseFile=..\LICENSE
OutputDir=..\dist
OutputBaseFilename=GhostDisplay-Setup-{#MyAppVersion}
SetupIconFile=..\src\GhostDisplay.App\Assets\GhostDisplay.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "installdriver"; Description: "Install modified Zero-Copy Virtual Display Driver (MttVDD + GhostIddExport) [Recommended]"; GroupDescription: "Virtual Display Driver:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Start Ghost Display automatically when Windows starts"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\dist\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Install or Repair Virtual Display Driver"; Filename: "{app}\driver\GhostMttVDD\Install-Driver.bat"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "GhostDisplay"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\driver\GhostMttVDD\install_driver.ps1"" -Quiet"; StatusMsg: "Installing modified Zero-Copy Virtual Display Driver (MttVDD + GhostIddExport)..."; Flags: runhidden waituntilterminated; Tasks: installdriver
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "sc.exe"; Parameters: "stop GhostDisplayLockMirror"; Flags: runhidden waituntilterminated; RunOnceId: "StopLockMirrorSvc"
Filename: "sc.exe"; Parameters: "delete GhostDisplayLockMirror"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteLockMirrorSvc"

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    if not UninstallSilent then
    begin
      if MsgBox('Also remove the Ghost Display Virtual Display Driver (MttVDD) and local signing certificate from Windows?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        Exec('powershell.exe', '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\driver\GhostMttVDD\uninstall_driver.ps1') + '" -Quiet', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
      end;
    end;
  end;
end;
