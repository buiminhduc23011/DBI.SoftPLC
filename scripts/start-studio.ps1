[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Release', [string]$Project)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
& dotnet build (Join-Path $root 'DBI.Controller.slnx') -c $Configuration -m:4 --nologo
if ($LASTEXITCODE) { throw "SoftPLC build failed ($LASTEXITCODE)." }
$exe = Join-Path $root "src\DBI.Controller.Studio\bin\$Configuration\net10.0-windows\DBI.Controller.Studio.exe"
if ($Project) {
    $inputPath = (Resolve-Path -LiteralPath $Project).Path
    & $exe $inputPath
} else {
    & $exe
}
