[Setup]
AppId=DBI.SoftPLC.Runtime.{#ProjectId}
AppName=DBI.SoftPLC - {#ProjectName}
AppVersion={#AppVersion}
AppPublisher=DBI
DefaultDirName={localappdata}\Programs\DBI.SoftPLC.Projects\{#ProjectId}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
Compression=lzma2/fast
SolidCompression=yes
OutputBaseFilename=ControllerSetup
SetupIconFile={#BrandIcon}
UninstallDisplayIcon={app}\{#ProjectName}-PLC.exe
CloseApplications=no
RestartApplications=no
Uninstallable=not PortableMode
CreateUninstallRegKey=not PortableMode
VersionInfoCompany=DBI
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName=DBI.SoftPLC
VersionInfoProductVersion={#AppVersion}.0
[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion
[Icons]
Check: not PortableMode; Name: "{autoprograms}\DBI.SoftPLC\{#ProjectName} - PLC"; Filename: "{app}\{#ProjectName}-PLC.exe"; WorkingDir: "{app}"
Check: not PortableMode; Name: "{autodesktop}\{#ProjectName} - PLC"; Filename: "{app}\{#ProjectName}-PLC.exe"; WorkingDir: "{app}"

[Code]
function PortableMode: Boolean;
begin
  Result := ExpandConstant('{param:PORTABLE|0}') = '1';
end;

#include "install-guard.iss"
