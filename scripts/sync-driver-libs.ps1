param([string]$Source = (Join-Path $PSScriptRoot '..\..\DBI.Drivers'))
$ErrorActionPreference = 'Stop'
$sourceRoot = (Resolve-Path -LiteralPath $Source).Path
$libs = New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot '..\libs')
$names = 'DBI.Drivers.Modbus','DBI.Drivers.Delta.PLC','DBI.Drivers.Omron','DBI.Drivers.Siemens',
    'DBI.Drivers.Core','DBI.Drivers.McProtocol','DBI.Drivers.Mitsubishi','DBI.Drivers.Keyence'
# Build just the DLLs this application consumes, avoiding samples and unrelated protocol dependencies.
foreach ($name in $names) {
    & dotnet build (Join-Path $sourceRoot "$name\$name.csproj") -c Release --nologo -m:3
    if ($LASTEXITCODE) { throw "Driver $name build failed ($LASTEXITCODE)." }
}
$assemblies = foreach ($name in $names) {
    $path = Join-Path $sourceRoot "$name\bin\Release\net8.0\$name.dll"
    $identity = [Reflection.AssemblyName]::GetAssemblyName($path)
    if ($identity.Name -ne $name) { throw "Unexpected assembly at $path" }
    Write-Host "$name $($identity.Version)"
    Get-Item -LiteralPath $path
}
$sums = foreach ($dll in $assemblies) {
    Copy-Item -LiteralPath $dll.FullName -Destination $libs.FullName -Force
    "$((Get-FileHash -LiteralPath $dll.FullName -Algorithm SHA256).Hash)  $($dll.Name)"
}
$sums | Set-Content -LiteralPath (Join-Path $libs.FullName 'SHA256SUMS.txt') -Encoding ascii
