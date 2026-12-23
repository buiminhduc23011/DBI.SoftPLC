// An upgrade must never implicitly stop the PLC or overwrite a running installation.
// Probe only application binaries in the selected directory. Other installed copies may be in use.
function CheckBinary(const RelativeName: String): Boolean;
var
  Path: String;
  Probe: TFileStream;
begin
  Result := True;
  Path := ExpandConstant('{app}\') + RelativeName;
  if not FileExists(Path) then Exit;
  try
    Probe := TFileStream.Create(Path, fmOpenReadWrite or fmShareExclusive);
    Probe.Free;
  except
    Log('DBI.SoftPLC installation in use or inaccessible: ' + Path);
    Result := False;
  end;
end;

function InstallationAvailable: Boolean;
begin
#ifdef ProjectId
  Result := CheckBinary('{#ProjectName}-PLC.exe') and
            CheckBinary('DBI.Controller.Runtime.exe') and
            CheckBinary('DBI.Controller.Panel.dll') and
            CheckBinary('DBI.Controller.Runtime.dll');
#else
  Result := CheckBinary('Desktop\DBI.Controller.Studio.exe') and
            CheckBinary('Desktop\DBI.Controller.Builder.exe') and
            CheckBinary('Runtime\DBI.Controller.Runtime.exe') and
            CheckBinary('Runtime\DBI.Controller.Panel.exe') and
            CheckBinary('Runtime\DBI.Controller.Runtime.dll');
#endif
end;

function InUseMessage: String;
begin
  Result := 'DBI.SoftPLC files are in use or inaccessible. Follow the machine shutdown procedure. ' +
    'Confirm STOP and the physical outputs, then exit Runtime, Panel and Studio before continuing. ' +
    'If they are already closed, check folder permissions.';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not InstallationAvailable then Result := InUseMessage;
end;

function InitializeUninstall: Boolean;
begin
  Result := InstallationAvailable;
  if not Result then SuppressibleMsgBox(InUseMessage, mbError, MB_OK, IDOK);
end;
