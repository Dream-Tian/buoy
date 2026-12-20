#ifndef AppVersion
#define AppVersion "1.11.0"
#endif

#ifndef AppBuildDir
#define AppBuildDir "..\artifacts\windows-publish"
#endif

#ifndef OutputDir
#define OutputDir "..\artifacts"
#endif

[Setup]
; Keep the existing AppId so an upgrade reuses the original directory and uninstall record.
AppId={{e544ea86-4f40-48a9-a320-115b58559156}
AppName=KoiDial
AppVersion={#AppVersion}
AppVerName=KoiDial {#AppVersion}
AppPublisher=KoiDial
DefaultDirName={localappdata}\Programs\KoiDial
DefaultGroupName=KoiDial
UsePreviousAppDir=yes
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=KoiDial-Setup-{#AppVersion}
SetupIconFile=..\assets\KoiDial.ico
UninstallDisplayIcon={app}\KoiDial.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion={#AppVersion}.0
CloseApplications=yes
RestartApplications=no

[InstallDelete]
; The old install may live in a custom directory. Only remove known files from a Buoy install.
Type: files; Name: "{autoprograms}\Buoy.lnk"; Check: IsBuoyUpgrade
Type: files; Name: "{autodesktop}\Buoy.lnk"; Check: IsBuoyUpgrade
Type: files; Name: "{app}\Buoy.Core.dll"; Check: IsBuoyUpgrade
Type: files; Name: "{app}\Buoy.Core.pdb"; Check: IsBuoyUpgrade
Type: files; Name: "{app}\Buoy.deps.json"; Check: IsBuoyUpgrade
Type: files; Name: "{app}\Buoy.runtimeconfig.json"; Check: IsBuoyUpgrade
Type: files; Name: "{app}\Buoy.pdb"; Check: IsBuoyUpgrade
Type: files; Name: "{app}\Buoy.dll"; Check: IsBuoyUpgrade
Type: files; Name: "{app}\Buoy.exe"; Check: IsBuoyUpgrade

[Files]
Source: "{#AppBuildDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\KoiDial"; Filename: "{app}\KoiDial.exe"
Name: "{autodesktop}\KoiDial"; Filename: "{app}\KoiDial.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Run]
Filename: "{app}\KoiDial.exe"; Description: "Launch KoiDial"; Flags: nowait postinstall skipifsilent
Filename: "{app}\KoiDial.exe"; Flags: nowait skipifnotsilent

[Code]
var
  UpgradingBuoy: Boolean;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    UpgradingBuoy := FileExists(ExpandConstant('{app}\Buoy.exe')) and
                     FileExists(ExpandConstant('{app}\Buoy.dll'));
end;

function IsBuoyUpgrade: Boolean;
begin
  Result := UpgradingBuoy;
end;
