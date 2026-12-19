#ifndef AppVersion
#define AppVersion "1.5.0"
#endif

#ifndef AppBuildDir
#define AppBuildDir "..\artifacts\windows-publish"
#endif

#ifndef OutputDir
#define OutputDir "..\artifacts"
#endif

[Setup]
AppId={{e544ea86-4f40-48a9-a320-115b58559156}
AppName=Buoy
AppVersion={#AppVersion}
AppVerName=Buoy {#AppVersion}
AppPublisher=Buoy
DefaultDirName={localappdata}\Programs\Buoy
DefaultGroupName=Buoy
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=Buoy-Setup-{#AppVersion}
SetupIconFile=..\assets\Buoy.ico
UninstallDisplayIcon={app}\Buoy.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion={#AppVersion}.0
CloseApplications=yes
RestartApplications=no

[Files]
Source: "{#AppBuildDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Buoy"; Filename: "{app}\Buoy.exe"
Name: "{autodesktop}\Buoy"; Filename: "{app}\Buoy.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Run]
Filename: "{app}\Buoy.exe"; Description: "Launch Buoy"; Flags: nowait postinstall
