[CmdletBinding()]
param([string]$Compiler = $env:DBI_ISCC, [string]$SdkDir, [switch]$PortableOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$SdkDir) {
    & (Join-Path $PSScriptRoot 'build-sdk.ps1')
    $SdkDir = Join-Path $root 'artifacts\sdk'
}
$sdk = (Resolve-Path -LiteralPath $SdkDir).Path
$version = ([xml](Get-Content -LiteralPath "$root\Directory.Build.props" -Raw -Encoding UTF8)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText.Trim()
if (!$version) { throw 'Version is missing from Directory.Build.props.' }
$verify = Join-Path $PSScriptRoot 'verify-inventory.ps1'
& $verify -Directory $sdk -Inventory 'SDK-SHA256SUMS.txt'
$artifacts = (New-Item -ItemType Directory -Force -Path "$root\artifacts").FullName
$destination = Join-Path $artifacts 'releases'
if ($PortableOnly) { $destination = Join-Path $artifacts 'portable' }
if ((Get-Item -LiteralPath $artifacts -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked artifacts directory.' }
$release = Join-Path $artifacts ('release-stage-' + [Guid]::NewGuid().ToString('N'))
$backup = Join-Path $artifacts ('release-prior-' + [Guid]::NewGuid().ToString('N'))
function Assert-ReleasePath([string]$Path) {
    $absolute = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::GetDirectoryName($absolute) -ne $artifacts -or
        [IO.Path]::GetFileName($absolute) -notmatch '^(releases|portable|release-(stage|prior)-[a-f0-9]{32})$' -or
        ((Test-Path -LiteralPath $absolute) -and ((Get-Item -LiteralPath $absolute -Force).Attributes -band [IO.FileAttributes]::ReparsePoint))) {
        throw "Unsafe release path: $Path"
    }
}
Assert-ReleasePath $release
Assert-ReleasePath $destination
Assert-ReleasePath $backup
$null = New-Item -ItemType Directory -Path $release
try {
$builder = "$sdk\Desktop\DBI.Controller.Builder.exe"
$sample = "$sdk\Samples\DemoProject\DemoProject.dbiproj"
foreach ($file in $builder, $sample, "$sdk\Desktop\DBI.Controller.Studio.exe", "$sdk\Runtime\sdk.sha256") {
    if (!(Test-Path -LiteralPath $file)) { throw "Incomplete SDK: $file" }
}

if ((Get-Item -LiteralPath "$sdk\Desktop\DBI.Controller.Studio.exe").VersionInfo.FileVersion -ne "$version.0") {
    throw "SDK version does not match $version. Rebuild the SDK first."
}
$targets = @("$release\DemoProject-PLC.zip", "$release\DemoProject.dbiplc", "$release\DemoProject.dbisrc")
if (!$PortableOnly) {
    if (!$Compiler) {
        $candidates = foreach ($base in (Join-Path $env:LOCALAPPDATA 'Programs'), $env:ProgramFiles, ${env:ProgramFiles(x86)}) {
            foreach ($generation in '6', '7') { Join-Path $base "Inno Setup $generation\ISCC.exe" }
        }
        $Compiler = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
    if (!$Compiler) { throw 'Install Inno Setup or set DBI_ISCC to ISCC.exe, or use -PortableOnly.' }
    $Compiler = (Resolve-Path -LiteralPath $Compiler).Path
    $targets += "$release\DemoProject-PLC-Setup.exe"
    & $Compiler /Q "/O$release" "/DSdkDir=$sdk" "/DBrandDir=$root\assets\branding" "/DAppVersion=$version" "$root\build\installers\studio.iss"
    if ($LASTEXITCODE) { throw "ISCC exited with code $LASTEXITCODE." }
}
$priorCompiler = $env:DBI_ISCC
try {
    $env:DBI_ISCC = $Compiler
    & $builder $sample "$sdk\Runtime" @targets
    if ($LASTEXITCODE) { throw "Demo export failed ($LASTEXITCODE)." }
} finally { $env:DBI_ISCC = $priorCompiler }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$portable = "$release\DBI.SoftPLC-$version-win-x64.zip"
$pending = "$portable.$([Guid]::NewGuid().ToString('N')).tmp"
try {
    [IO.Compression.ZipFile]::CreateFromDirectory($sdk, $pending, [IO.Compression.CompressionLevel]::Optimal, $false)
    Move-Item -LiteralPath $pending -Destination $portable -Force
} finally {
    if (Test-Path -LiteralPath $pending) { Remove-Item -LiteralPath $pending -Force }
}
$targets += $portable
if (!$PortableOnly) { $targets += "$release\DBI.SoftPLC-Setup-$version.exe" }
$targets | Sort-Object | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash)  $(Split-Path -Leaf $_)"
} | Set-Content -LiteralPath "$release\SHA256SUMS.txt" -Encoding ascii
& $verify -Directory $release
$deletePrior = $false
if (Test-Path -LiteralPath $destination) {
    if (Get-ChildItem -LiteralPath $destination -Recurse -Force -Attributes ReparsePoint) { throw "Links in $destination" }
    try {
        & $verify -Directory $destination
        $deletePrior = $true
    } catch {
        Write-Warning "Previous release differs from its inventory. Preserving it at $backup."
    }
    Move-Item -LiteralPath $destination -Destination $backup
}
try {
    Move-Item -LiteralPath $release -Destination $destination
} catch {
    if (Test-Path -LiteralPath $backup) { Move-Item -LiteralPath $backup -Destination $destination }
    throw
}
if ($deletePrior) {
    Assert-ReleasePath $backup
    Remove-Item -LiteralPath $backup -Recurse -Force
}
Get-ChildItem -LiteralPath $destination -File | Format-Table Name, Length
} finally {
    if (Test-Path -LiteralPath $release) {
        Assert-ReleasePath $release
        Remove-Item -LiteralPath $release -Recurse -Force
    }
}
