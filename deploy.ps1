# Installs RevitFlux for the current user. Touches only RevitFlux paths; settings, standards,
# graphs, project memory, metrics and issue logs in ~/.revitflux are never touched.
#   ./deploy.ps1 -RevitVersion 2026          build, back up the installed copy, install, verify
#   ./deploy.ps1 -ServerOnly                 only the MCP server (Revit may stay open)
#   ./deploy.ps1 -Rollback -RevitVersion 2026   put the previous install back
#   ./deploy.ps1 -Uninstall -RevitVersion 2026  remove the add-in and server, keep the data
# -AddinsRoot / -HomeRoot install somewhere else (tests); -SkipBuild uses ./publish (or -From).
param(
    [ValidateSet('2023','2024','2025','2026')][string]$RevitVersion = '2024',
    [switch]$ServerOnly,
    [switch]$Rollback,
    [switch]$Uninstall,
    [switch]$SkipBuild,
    [string]$From,
    [string]$AddinsRoot,
    [string]$HomeRoot,
    [string]$ExpectedVersion
)
$ErrorActionPreference = 'Stop'
$isolated = [bool]($AddinsRoot -or $HomeRoot)
if (-not $AddinsRoot) { $AddinsRoot = Join-Path $env:APPDATA 'Autodesk\Revit\Addins' }
if (-not $HomeRoot) { $HomeRoot = Join-Path $env:USERPROFILE '.revitflux' }
if (-not $From) { $From = Join-Path $PSScriptRoot 'publish' }
if (-not $ExpectedVersion) {
    $ExpectedVersion = ([xml](Get-Content (Join-Path $PSScriptRoot 'src\Directory.Build.props') -Raw)).Project.PropertyGroup.RevitFluxVersion
}

$addins = Join-Path $AddinsRoot $RevitVersion
$addinTarget = Join-Path $addins 'RevitFlux'
$addinFile = Join-Path $addins 'RevitFlux.addin'
$serverTarget = Join-Path $HomeRoot 'server'
$parts = @(@{ Name = 'server'; Target = $serverTarget })
if (-not $ServerOnly) { $parts += @{ Name = 'add-in'; Target = $addinTarget } }

# A running Revit or server holds the files open (not checked for an isolated test install).
if (-not $isolated) {
    $blockers = @('RevitFlux.Server'); if (-not $ServerOnly) { $blockers += 'Revit' }
    if (Get-Process $blockers -ErrorAction SilentlyContinue) {
        throw 'Close Revit and any assistant using RevitFlux first.'
    }
}

# .NET directly: Get-FileHash lives in a module that a PowerShell started from PowerShell 7
# (inherited PSModulePath) may fail to load.
function Get-Sha256($path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($path)
    try { return [System.BitConverter]::ToString($sha.ComputeHash($stream)) }
    finally { $stream.Dispose(); $sha.Dispose() }
}

function Restore-Part($target) {
    $backup = "$target.backup"
    if (-not (Test-Path $backup)) { return $false }
    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    Move-Item $backup $target
    return $true
}

if ($Uninstall) {
    foreach ($p in $parts) {
        foreach ($d in @($p.Target, "$($p.Target).backup")) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
    }
    if (-not $ServerOnly -and (Test-Path $addinFile)) { Remove-Item $addinFile -Force }
    Write-Host "Removed RevitFlux$(if ($ServerOnly) { ' server' } else { " for Revit $RevitVersion" }). Data in $HomeRoot is kept."
    return
}

if ($Rollback) {
    foreach ($p in $parts) {
        if (-not (Restore-Part $p.Target)) { throw "No previous $($p.Name) to put back ($($p.Target).backup)." }
    }
    Write-Host 'The previous install is back.'
    return
}

# Build.
$out = Join-Path $From $RevitVersion
$server = Join-Path $From 'server'
if (-not $SkipBuild) {
    $cfg = "Release R$($RevitVersion.Substring(2))"
    $builds = @($server); if (-not $ServerOnly) { $builds += $out }
    foreach ($d in $builds) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
    $projects = if ($ServerOnly) { @() } else { 'Plugin', 'Tools' }
    foreach ($p in $projects) {
        dotnet publish -c $cfg "$PSScriptRoot\src\RevitFlux.$p\RevitFlux.$p.csproj" -o $out --no-self-contained
        if ($LASTEXITCODE -ne 0) { throw "$p publish failed" }
    }
    dotnet publish -c Release "$PSScriptRoot\src\RevitFlux.Server\RevitFlux.Server.csproj" -o $server
    if ($LASTEXITCODE -ne 0) { throw 'Server publish failed' }
}
$sources = @{ 'server' = $server; 'add-in' = $out }
$checks = @{ 'server' = 'RevitFlux.Server.dll'; 'add-in' = 'RevitFlux.Plugin.dll' }

# The build must carry the expected version before anything installed is touched.
foreach ($p in $parts) {
    $dll = Join-Path $sources[$p.Name] $checks[$p.Name]
    if (-not (Test-Path $dll)) { throw "Missing ${dll}: build first or check -From." }
    $v = (Get-Item $dll).VersionInfo.ProductVersion.Split('+')[0]
    if ($v -ne $ExpectedVersion) { throw "$($p.Name) build is $v, expected $ExpectedVersion. Nothing was installed." }
}

# Back up, copy, verify; on any failure put the previous install back.
$done = @()
try {
    foreach ($p in $parts) {
        $backup = "$($p.Target).backup"
        if (Test-Path $backup) { Remove-Item $backup -Recurse -Force }
        if (Test-Path $p.Target) { Move-Item $p.Target $backup }
        $done += $p
        New-Item -ItemType Directory -Force $p.Target | Out-Null
        Copy-Item (Join-Path $sources[$p.Name] '*') $p.Target -Recurse
        foreach ($f in Get-ChildItem $sources[$p.Name] -Recurse -File) {
            $rel = $f.FullName.Substring($sources[$p.Name].Length).TrimStart('\')
            $copy = Join-Path $p.Target $rel
            if (-not (Test-Path $copy) -or (Get-Sha256 $copy) -ne (Get-Sha256 $f.FullName)) { throw "Copy of $rel does not match the build." }
        }
        $installed = (Get-Item (Join-Path $p.Target $checks[$p.Name])).VersionInfo.ProductVersion.Split('+')[0]
        if ($installed -ne $ExpectedVersion) { throw "Installed $($p.Name) is $installed, expected $ExpectedVersion." }
    }
    if (-not $ServerOnly) { Copy-Item "$PSScriptRoot\src\RevitFlux.Plugin\RevitFlux.addin" $addins -Force }
}
catch {
    # A first install has nothing to put back: remove the half-copied files.
    foreach ($p in $done) { if (-not (Restore-Part $p.Target) -and (Test-Path $p.Target)) { Remove-Item $p.Target -Recurse -Force } }
    throw "Install failed and was rolled back: $($_.Exception.Message)"
}

Write-Host "Installed RevitFlux $ExpectedVersion$(if ($ServerOnly) { ' (server)' } else { " for Revit $RevitVersion" }); previous copy kept as .backup (./deploy.ps1 -Rollback)."
Write-Host "Register: claude mcp add revitflux -- `"$serverTarget\RevitFlux.Server.exe`""
