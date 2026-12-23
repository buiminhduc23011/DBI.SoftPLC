[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Directory,
    [string]$Inventory = 'SHA256SUMS.txt',
    [switch]$PermitExtraFiles
)
$ErrorActionPreference = 'Stop'
$base = (Get-Item -LiteralPath $Directory -Force).FullName.TrimEnd('\')
if ($Inventory -notmatch '^[a-zA-Z0-9_.-]+$' -or $Inventory -in '.','..') { throw 'Invalid inventory filename.' }
if ((Get-Item -LiteralPath $base -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked directory: $base" }
if (Get-ChildItem -LiteralPath $base -Force -Recurse -Attributes ReparsePoint) { throw "Linked files under $base" }
$expected = @{}
foreach ($line in Get-Content -LiteralPath (Join-Path $base $Inventory) -Encoding UTF8) {
    if ($line -notmatch '^([A-Fa-f0-9]{64})  (.+)$') { throw "Invalid checksum line: $line" }
    $digest = $Matches[1]
    $path = $Matches[2]
    if ($path -match '[\\:*?"<>|]|(^|/)(\.{1,2})?(/|$)|[. ](/|$)' -or $path -eq $Inventory -or $expected.ContainsKey($path)) {
        throw "Invalid inventory path: $path"
    }
    $expected[$path] = $digest
}
if ($expected.Count -eq 0) { throw "Empty inventory: $Inventory" }
$count = $expected.Count
foreach ($item in Get-ChildItem -LiteralPath $base -Force -File -Recurse) {
    $path = $item.FullName.Substring($base.Length + 1).Replace('\','/')
    if ($path -eq $Inventory) { continue }
    if (!$expected.ContainsKey($path)) {
        if ($PermitExtraFiles) { continue }
        throw "Unexpected file: $path"
    }
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $item.FullName).Hash -ne $expected[$path]) {
        throw "Checksum mismatch: $path"
    }
    $expected.Remove($path)
}
if ($expected.Count) { throw "Missing files: $($expected.Keys -join ', ')" }
Write-Host "Verified $count files in $base"
