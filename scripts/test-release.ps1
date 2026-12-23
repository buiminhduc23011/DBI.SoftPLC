[CmdletBinding()]
param(
    [switch]$PortableOnly,
    [ValidateRange(1,86400)][int]$SoakSeconds = 60,
    [string]$ReleaseDir
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$verify = Join-Path $PSScriptRoot 'verify-inventory.ps1'
if (!$ReleaseDir) {
    $ReleaseDir = if ($PortableOnly) { "$root\artifacts\portable" } else { "$root\artifacts\releases" }
}
$release = (Resolve-Path -LiteralPath $ReleaseDir).Path
& $verify -Directory $release
$version = ([xml](Get-Content -LiteralPath "$root\Directory.Build.props" -Raw -Encoding UTF8)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText.Trim()
$bundle = Get-Content -LiteralPath "$release\DemoProject.dbiplc" -Encoding UTF8 -Raw | ConvertFrom-Json
if ($bundle.revision -notmatch '^[A-F0-9]{64}$' -or $bundle.program.projectName -ne 'DemoProject' -or
    $bundle.program.devices.Count -ne 1 -or $bundle.program.devices[0].driverType -ne 'DBI.Controller.Driver.Simulation' -or
    $bundle.program.startAfterDeploy -or $bundle.program.settings.autoStart) { throw 'Expected the Simulation demo in STOP.' }
$tempRoot = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\')
$work = Join-Path $tempRoot ('DBI.Check.' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
$report = (New-Item -ItemType Directory -Force -Path "$root\artifacts\verification").FullName
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Invoke-CheckedApplication([string]$Exe, [string[]]$Arguments, [int]$TimeoutMs = 120000, [int]$ExpectedExit = 0) {
    $process = Start-Process -FilePath $Exe -WorkingDirectory $work -ArgumentList $Arguments -WindowStyle Hidden -PassThru
    try {
        if (!$process.WaitForExit($TimeoutMs)) {
            $process.Kill()
            throw "Timed out: $Exe"
        }
        if ($process.ExitCode -ne $ExpectedExit) { throw "$Exe exited with code $($process.ExitCode), expected $ExpectedExit" }
    } finally { $process.Dispose() }
}

function Test-PortableSetup([string]$Setup, [string]$Name, [string]$Manifest, [string]$ZipDir) {
    $out = Join-Path $work $Name
    $log = Join-Path $report "$Name.log"
    $arguments = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-','/PORTABLE=1',('/DIR="' + $out + '"'),('/LOG="' + $log + '"'))
    Invoke-CheckedApplication "$release\$Setup" $arguments
    & $verify -Directory $out -Inventory $Manifest
    if ((Get-FileHash -LiteralPath "$out\$Manifest").Hash -ne (Get-FileHash -LiteralPath "$ZipDir\$Manifest").Hash) {
        throw "$Name does not match the corresponding ZIP."
    }
    if (Get-ChildItem -LiteralPath $out -Filter 'unins*.exe') { throw 'Unexpected uninstaller in portable mode.' }
    Write-Host "Setup matches ZIP: $Name"

    # Exercise the upgrade preflight in a sandbox, including the runtime hosted without a console window.
    $files = if ($Name -eq 'StudioSetup') {
        @('Desktop\DBI.Controller.Studio.exe', 'Runtime\DBI.Controller.Runtime.exe')
    } else { @('DemoProject-PLC.exe', 'DBI.Controller.Runtime.exe') }
    foreach ($file in $files) {
        $probe = [IO.File]::Open((Join-Path $out $file), [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            $lockedLog = $log + '.' + [IO.Path]::GetFileName($file) + '.locked.log'
            $lockedArguments = $arguments[0..5] + ('/LOG="' + $lockedLog + '"')
            Invoke-CheckedApplication "$release\$Setup" $lockedArguments -ExpectedExit 7
            if (!(Select-String -LiteralPath $lockedLog -SimpleMatch 'DBI.SoftPLC installation in use')) {
                throw "Installer did not identify the busy installation for $file"
            }
        } finally { $probe.Dispose() }
    }
    & $verify -Directory $out -Inventory $Manifest
    Write-Host "Update refused before replacing locked binaries: $Name"
}

try {
    $sdk = Join-Path $work 'Studio'
    $demo = Join-Path $work 'PLC'
    [IO.Compression.ZipFile]::ExtractToDirectory("$release\DBI.SoftPLC-$version-win-x64.zip", $sdk)
    [IO.Compression.ZipFile]::ExtractToDirectory("$release\DemoProject-PLC.zip", $demo)
    & $verify -Directory $sdk -Inventory 'SDK-SHA256SUMS.txt'
    & $verify -Directory $demo
    if ((Get-FileHash "$demo\boot.dbiplc").Hash -ne (Get-FileHash "$release\DemoProject.dbiplc").Hash) {
        throw 'DemoProject.dbiplc does not match boot.dbiplc'
    }
    if (!$PortableOnly) {
        Test-PortableSetup "DBI.SoftPLC-Setup-$version.exe" 'StudioSetup' 'SDK-SHA256SUMS.txt' $sdk
        Test-PortableSetup 'DemoProject-PLC-Setup.exe' 'ProjectSetup' 'SHA256SUMS.txt' $demo
    }
    Invoke-CheckedApplication "$sdk\Desktop\DBI.Controller.Studio.exe" @('--self-test', $bundle.revision) 60000
    Write-Host "Published Studio opened and compiled the demo: $($bundle.revision)"
    & "$sdk\Desktop\DBI.Controller.Builder.exe" "$sdk\Samples\DemoProject\DemoProject.dbiproj" "$sdk\Runtime" "$work\rebuilt.dbiplc"
    if ($LASTEXITCODE -or (Get-FileHash "$work\rebuilt.dbiplc").Hash -ne (Get-FileHash "$release\DemoProject.dbiplc").Hash) {
        throw 'Published Builder failed to reproduce the demo.'
    }
    & "$sdk\Desktop\DBI.Controller.Builder.exe" --restore "$release\DemoProject.dbisrc" "$work\Restored"
    if ($LASTEXITCODE) { throw 'Source archive failed to restore.' }
    & "$sdk\Desktop\DBI.Controller.Builder.exe" "$work\Restored\DemoProject.dbiproj" "$sdk\Runtime" "$work\from-source.dbiplc"
    if ($LASTEXITCODE -or (Get-FileHash "$work\from-source.dbiplc").Hash -ne (Get-FileHash "$release\DemoProject.dbiplc").Hash) {
        throw 'Restored source does not reproduce the released program.'
    }
    Write-Host "Source archive reproduces $($bundle.revision)"
    $priorCapture = $env:DBI_PANEL_CAPTURE_DIRECTORY
    Push-Location $root
    try {
        & dotnet run --project tests/DBI.Controller.VisualChecks -c Release -- "$sdk\Runtime\DBI.Controller.Runtime.exe"
        if ($LASTEXITCODE) { throw "WPF test failed ($LASTEXITCODE)." }
        $env:DBI_PANEL_CAPTURE_DIRECTORY = "$root\artifacts\screenshots"
        # Run from the test directory so an extended soak never locks the solution build outputs.
        $acceptance = Join-Path $work 'Acceptance'
        & dotnet publish tests/DBI.Controller.Acceptance -c Release --no-self-contained --nologo -warnaserror -o $acceptance
        if ($LASTEXITCODE) { throw "Acceptance publish failed ($LASTEXITCODE)." }
        & dotnet "$acceptance\DBI.Controller.Acceptance.dll" "$release\DemoProject-PLC.zip" --soak $SoakSeconds "$report\soak.json"
        if ($LASTEXITCODE) { throw "Standalone test failed ($LASTEXITCODE)." }
    } finally {
        $env:DBI_PANEL_CAPTURE_DIRECTORY = $priorCapture
        Pop-Location
    }
    Write-Host "Release verification passed: $release"
} finally {
    $absolute = (Get-Item -LiteralPath $work -Force).FullName
    if ([IO.Path]::GetDirectoryName($absolute) -ne $tempRoot -or
        [IO.Path]::GetFileName($absolute) -notmatch '^DBI\.Check\.[0-9a-f]{32}$' -or
        ((Get-Item -LiteralPath $absolute -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $absolute -Recurse -Force -Attributes ReparsePoint)) { throw "Unexpected test path $work" }
    Remove-Item -LiteralPath $absolute -Recurse -Force
}
