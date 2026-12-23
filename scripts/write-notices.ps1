[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$Sdk)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$cache = $env:NUGET_PACKAGES
if (!$cache) {
    $assets = Get-Content -Raw -Encoding UTF8 -LiteralPath "$root\src\DBI.Controller.Runtime\obj\project.assets.json" | ConvertFrom-Json
    $cache = $assets.packageFolders.PSObject.Properties.Name | Select-Object -First 1
}
function Read-License([string]$File) {
    Get-Content -Raw -Encoding UTF8 -LiteralPath $File
}
foreach ($app in 'Runtime','Desktop') {
    $target = Join-Path $Sdk $app
    $versions = @{}
    foreach ($file in Get-ChildItem -LiteralPath $target -File -Filter 'DBI.Controller.*.deps.json') {
        $deps = Get-Content -Raw -Encoding UTF8 -LiteralPath $file.FullName | ConvertFrom-Json
        foreach ($item in $deps.libraries.PSObject.Properties) {
            $parts = $item.Name.Split('/')
            if ($item.Value.type -eq 'package' -or $parts[0] -like 'runtimepack.*') {
                $versions[$parts[0].Replace('runtimepack.','')] = $parts[1]
            }
        }
    }
    $net = Join-Path $cache ('microsoft.netcore.app.runtime.win-x64\' + $versions['Microsoft.NETCore.App.Runtime.win-x64'])
    Copy-Item -LiteralPath "$net\LICENSE.TXT" -Destination "$target\LICENSE.txt"
    $lines = @('DBI.SoftPLC - Third-party components', '')
    $licenses = @()
    foreach ($id in ($versions.Keys | Sort-Object)) {
        $pkg = Join-Path $cache ($id.ToLowerInvariant() + '\' + $versions[$id])
        $spec = Get-ChildItem -LiteralPath $pkg -File -Filter '*.nuspec' | Select-Object -First 1
        $meta = ([xml](Read-License $spec.FullName)).package.metadata
        $credit = $meta.copyright
        if (!$credit) { $credit = $meta.authors }
        $license = $meta.license.'#text'
        if ($id -eq 'Sharp7') {
            $license = 'MIT'
            $licenses += Read-License "$root\build\notices\Sharp7-LICENSE.txt"
        } elseif ($meta.license.type -eq 'file') {
            $licenses += Read-License (Join-Path $pkg $license)
            $license = "see included $license"
        } elseif ($license -ne 'MIT') {
            throw "Review license for $id $($versions[$id])"
        }
        $lines += "$id $($versions[$id]) | $license | $credit"
    }
    if ($app -eq 'Desktop') {
        $lines += 'Codicons | Microsoft | https://github.com/microsoft/vscode-codicons | CC BY 4.0 | via MahApps, colors and sizes adapted'
        $licenses += Read-License "$root\build\notices\Codicons-LICENSE.txt"
    }
    $lines += (Read-License "$net\LICENSE.TXT")
    $lines += $licenses
    $lines += (Read-License "$net\THIRD-PARTY-NOTICES.TXT")
    $lines | Set-Content -LiteralPath "$target\THIRD-PARTY-NOTICES.txt" -Encoding UTF8
}
