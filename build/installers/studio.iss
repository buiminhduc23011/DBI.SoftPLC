[Setup]
AppId=DBI.SoftPLC.Engineering
AppName=DBI.SoftPLC
AppVersion={#AppVersion}
AppPublisher=DBI
DefaultDirName={localappdata}\Programs\DBI.SoftPLC
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
Compression=lzma2/fast
SolidCompression=yes
OutputBaseFilename=DBI.SoftPLC-Setup-{#AppVersion}
SetupIconFile={#BrandDir}\app.ico
UninstallDisplayIcon={app}\Desktop\DBI.Controller.Studio.exe
CloseApplications=no
RestartApplications=no
Uninstallable=not PortableMode
CreateUninstallRegKey=not PortableMode
VersionInfoCompany=DBI
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName=DBI.SoftPLC
VersionInfoProductVersion={#AppVersion}.0
[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
[Files]
Source: "{#SdkDir}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SdkDir}\SDK-SHA256SUMS.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SdkDir}\Desktop\*"; DestDir: "{app}\Desktop"; Flags: recursesubdirs ignoreversion
Source: "{#SdkDir}\Runtime\*"; DestDir: "{app}\Runtime"; Flags: recursesubdirs ignoreversion
Source: "{#SdkDir}\Samples\*"; DestDir: "{app}\Samples"; Flags: recursesubdirs ignoreversion
Source: "{#SdkDir}\Docs\*"; DestDir: "{app}\Docs"; Flags: recursesubdirs ignoreversion
[Icons]
Check: not PortableMode; Name: "{autoprograms}\DBI.SoftPLC\DBI.SoftPLC"; Filename: "{app}\Desktop\DBI.Controller.Studio.exe"; WorkingDir: "{app}\Desktop"
Check: not PortableMode; Name: "{autodesktop}\DBI.SoftPLC"; Filename: "{app}\Desktop\DBI.Controller.Studio.exe"; Tasks: desktopicon
[Run]
Check: not PortableMode; Filename: "{app}\Desktop\DBI.Controller.Studio.exe"; Description: "Open DBI.SoftPLC"; Flags: postinstall nowait skipifsilent

[Code]
function PortableMode: Boolean;
begin
  Result := ExpandConstant('{param:PORTABLE|0}') = '1';
end;

#include "install-guard.iss"
