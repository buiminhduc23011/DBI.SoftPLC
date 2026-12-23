[CmdletBinding()]
param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = (New-Item -ItemType Directory -Force -Path "$root\artifacts").FullName
$destination = Join-Path $artifacts 'sdk'
$staging = Join-Path $artifacts ('sdk-stage-' + [Guid]::NewGuid().ToString('N'))
$backup = Join-Path $artifacts ('sdk-prior-' + [Guid]::NewGuid().ToString('N'))

function Assert-ArtifactPath([string]$Path) {
    $absolute = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::GetDirectoryName($absolute) -ne $artifacts -or
        [IO.Path]::GetFileName($absolute) -notmatch '^sdk(?:-(?:stage|prior)-[a-f0-9]{32})?$' -or
        ((Get-Item -LiteralPath $artifacts -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unsafe SDK path $Path"
    }
    if ((Test-Path -LiteralPath $absolute) -and ((Get-Item -LiteralPath $absolute -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Linked SDK path $Path"
    }
}
Assert-ArtifactPath $destination
Assert-ArtifactPath $backup
Assert-ArtifactPath $staging
$null = New-Item -ItemType Directory -Path $staging
$sdk = Join-Path $staging 'sdk'
$builderDir = Join-Path $staging 'builder'
$seen = @{}
$canRemoveBackup = $false
try {
foreach ($line in Get-Content -LiteralPath "$root\libs\SHA256SUMS.txt") {
    if ($line -notmatch '^([a-f0-9]{64})  (DBI\.Drivers\.[A-Za-z.]+\.dll)$') { throw "Invalid DLL entry: $line" }
    $leaf = $Matches[2]
    if ($seen.ContainsKey($leaf)) { throw "Duplicate driver $leaf" }
    $seen[$leaf] = $true
    $file = Join-Path "$root\libs" $leaf
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $Matches[1]) {
        throw "Driver checksum mismatch: $file. Update DLLs with sync-driver-libs.ps1."
    }
}
$requiredDrivers = 'DBI.Drivers.Modbus.dll','DBI.Drivers.Delta.PLC.dll','DBI.Drivers.Siemens.dll','DBI.Drivers.Omron.dll',
    'DBI.Drivers.Core.dll','DBI.Drivers.McProtocol.dll','DBI.Drivers.Mitsubishi.dll','DBI.Drivers.Keyence.dll'
foreach ($leaf in $requiredDrivers) {
    if (!$seen.ContainsKey($leaf)) { throw "Missing driver checksum for $leaf" }
}
if ($seen.Count -ne $requiredDrivers.Count) { throw 'Unexpected driver count.' }
# Publish Panel last in the same layout as the console host. The WPF app supplies WindowsDesktop assemblies.
foreach ($app in 'Runtime','Panel','Studio','Builder') {
    $out = switch ($app) {
        'Studio'  { "$sdk\Desktop" }
        'Builder' { $builderDir }
        'Runtime' { "$sdk\Runtime" }
        'Panel'   { "$sdk\Runtime" }
    }
    & dotnet publish "$root\src\DBI.Controller.$app" -c $Configuration -r win-x64 --self-contained true --nologo -warnaserror -m:4 -p:DebugType=None -p:DebugSymbols=false -o $out
    if ($LASTEXITCODE) { throw "$app publish failed ($LASTEXITCODE)." }
}

# Share the self-contained .NET/Roslyn assemblies with the CLI.
foreach ($file in Get-ChildItem -LiteralPath $builderDir -Recurse -File) {
    $dest = Join-Path "$sdk\Desktop" $file.FullName.Substring($builderDir.Length + 1)
    if ($file.Name -like 'DBI.Controller.Builder.*' -or !(Test-Path -LiteralPath $dest)) {
        $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest)
        Copy-Item -LiteralPath $file.FullName -Destination $dest -Force
    }
}
if (Get-ChildItem -LiteralPath "$sdk\Desktop" -Filter 'DBI.Drivers*.dll') { throw 'Driver DLL in Desktop.' }
if (Test-Path -LiteralPath "$sdk\Runtime\boot.dbiplc") { throw 'Unexpected boot program in Runtime SDK.' }
foreach ($dll in Get-ChildItem -LiteralPath "$root\libs" -Filter '*.dll') {
    $published = Join-Path "$sdk\Runtime" $dll.Name
    if ((Get-FileHash -LiteralPath $published).Hash -ne (Get-FileHash -LiteralPath $dll.FullName).Hash) {
        throw "Driver publish mismatch: $published"
    }
}
& (Join-Path $PSScriptRoot 'write-notices.ps1') -Sdk $sdk
$checksums = Get-ChildItem -LiteralPath "$sdk\Runtime" -File | Where-Object Name -ne 'sdk.sha256' |
    Sort-Object Name | ForEach-Object { "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $($_.Name)" }
$checksums | Set-Content -LiteralPath "$sdk\Runtime\sdk.sha256" -Encoding ascii
$sample = New-Item -ItemType Directory -Force -Path "$sdk\Samples\DemoProject\Blocks"
Copy-Item -LiteralPath "$root\Samples\DemoProject\DemoProject.dbiproj" -Destination "$sdk\Samples\DemoProject"
Get-ChildItem -LiteralPath "$root\Samples\DemoProject\Blocks" -Filter '*.cs' -File |
    Copy-Item -Destination $sample.FullName -Force
$docs = New-Item -ItemType Directory -Force -Path "$sdk\Docs"
foreach ($doc in 'README.md','docs\OPERATIONS.md','docs\STUDIO-USER-GUIDE.md','docs\PLATFORM-RESEARCH.md','docs\THIRD-PARTY.md') {
    $source = Join-Path $root $doc
    if ($doc -eq 'README.md') { Copy-Item -LiteralPath $source -Destination $sdk -Force }
    else { Copy-Item -LiteralPath $source -Destination $docs.FullName -Force }
}
$null = New-Item -ItemType Directory -Path "$sdk\Docs\branding"
Copy-Item -LiteralPath "$root\assets\branding\logo.png" -Destination "$sdk\Docs\branding"
$files = Get-ChildItem -LiteralPath $sdk -Recurse -File | Sort-Object FullName
$inventory = foreach ($file in $files) {
    $relative = $file.FullName.Substring($sdk.Length + 1).Replace('\','/')
    "$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)  $relative"
}
$inventory | Set-Content -LiteralPath "$sdk\SDK-SHA256SUMS.txt" -Encoding ascii
# Replace only a successful build. All previous files stay intact on publish errors.
if (Test-Path -LiteralPath $destination) {
    if (!(Test-Path -LiteralPath "$destination\Runtime\sdk.sha256")) {
        throw "Not a generated SoftPLC SDK: $destination"
    }
    if (Get-ChildItem -LiteralPath $destination -Force -Recurse -Attributes ReparsePoint) { throw "Linked files in $destination" }
    try {
        & (Join-Path $PSScriptRoot 'verify-inventory.ps1') -Directory $destination -Inventory 'SDK-SHA256SUMS.txt'
        $canRemoveBackup = $true
    } catch {
        Write-Warning "Previous SDK differs from its inventory. Preserving it at $backup."
    }
    Move-Item -LiteralPath $destination -Destination $backup
}
try {
    Move-Item -LiteralPath $sdk -Destination $destination
} catch {
    if (Test-Path -LiteralPath $backup) { Move-Item -LiteralPath $backup -Destination $destination }
    throw
}
if ($canRemoveBackup -and (Test-Path -LiteralPath $backup)) {
    Assert-ArtifactPath $backup
    Remove-Item -LiteralPath $backup -Recurse -Force
}
Write-Host "Ready: $destination\Desktop\DBI.Controller.Studio.exe"
} finally {
    if (Test-Path -LiteralPath $staging) {
        Assert-ArtifactPath $staging
        Remove-Item -LiteralPath $staging -Recurse -Force
    }
}
