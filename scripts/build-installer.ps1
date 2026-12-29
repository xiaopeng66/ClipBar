[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SourceExe,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [ValidatePattern('\A[0-9]+\.[0-9]+\.[0-9]+\z')][string]$Version = '1.2.1',
    [string]$IsccPath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module Microsoft.PowerShell.Utility -ErrorAction Stop

function Resolve-NativePath([string]$Value) {
    if ($Value -notmatch '^[A-Za-z]:[\\/]' -or $Value.Substring(2) -match '[:*?]|[. ]([\\/]|$)') {
        throw 'Use an absolute native Windows path without traversal or ambiguous components.'
    }
    return [IO.Path]::GetFullPath($Value).TrimEnd([char[]]@('\', '/'))
}

function Assert-PlainPath([string]$Path) {
    $parent = [IO.Directory]::GetParent($Path)
    if ($null -ne $parent) { Assert-PlainPath $parent.FullName }
    if ([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) {
        throw "A package path is a link or reparse point: $Path"
    }
}

function Assert-Asset([string]$Path, $Asset, [string]$Name, [bool]$SelfContained) {
    if (-not $Name.Equals($Asset.name) -or
        -not $SelfContained.Equals($Asset.selfContained) -or -not $SelfContained.Equals($Asset.compressed) -or
        ($Asset.bytes -isnot [int] -and $Asset.bytes -isnot [long]) -or $Asset.bytes -le 0 -or
        $Asset.sha256 -isnot [string] -or $Asset.sha256 -notmatch '\A[0-9a-f]{64}\z') {
        throw "Invalid package asset metadata: $Name"
    }
    Assert-PlainPath $Path
    if ((Get-Item -LiteralPath $Path).Length -ne $Asset.bytes -or
        (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Asset.sha256) {
        throw "Size or SHA-256 does not match the package manifest: $Path"
    }
}

function Get-VerifiedChecksums([string]$Directory, $Assets, [string]$InstallerName) {
    $standardName = 'ClipBar-win-x64.exe'
    $liteName = 'ClipBar-lite-win-x64.exe'
    Assert-Asset (Join-Path $Directory $standardName) $Assets.standard $standardName $true
    Assert-Asset (Join-Path $Directory $liteName) $Assets.lite $liteName $false
    $path = Join-Path $Directory 'SHA256SUMS.txt'
    Assert-PlainPath $path
    $lines = [IO.File]::ReadAllLines($path)
    if ($lines.Length -lt 2 -or $lines.Length -gt 3 -or
        $lines[0] -cne ($Assets.standard.sha256 + '  ' + $standardName) -or
        $lines[1] -cne ($Assets.lite.sha256 + '  ' + $liteName) -or
        ($lines.Length -eq 3 -and $lines[2] -cnotmatch ('\A[0-9a-fA-F]{64}  ' + [regex]::Escape($InstallerName) + '\z'))) {
        throw 'SHA256SUMS.txt does not belong to this package.'
    }
    return $lines -join "`n"
}

$root = Resolve-NativePath (Split-Path -Parent $PSScriptRoot)
$source = Resolve-NativePath $SourceExe
$output = Resolve-NativePath $OutputDirectory
$package = [IO.Path]::GetDirectoryName($output)
if (-not $package -or $package -eq [IO.Path]::GetPathRoot($package) -or
    -not [StringComparer]::OrdinalIgnoreCase.Equals($output, [IO.Path]::Combine($package, 'installer')) -or
    -not [StringComparer]::OrdinalIgnoreCase.Equals($source, [IO.Path]::Combine($package, 'standard\ClipBar.exe'))) {
    throw 'Use <package>\standard\ClipBar.exe and <package>\installer from the same package.'
}
Assert-PlainPath $package
if ([IO.Directory]::GetFileSystemEntries($package, 'installer').Length -ne 0) {
    throw 'OutputDirectory already exists; choose a fresh package.'
}

$manifestPath = Join-Path $package 'manifest.json'
Assert-PlainPath $manifestPath
$manifestText = [IO.File]::ReadAllText($manifestPath)
$manifest = $manifestText | ConvertFrom-Json
if (($manifest.schemaVersion -isnot [int] -and $manifest.schemaVersion -isnot [long]) -or
    $manifest.schemaVersion -ne 1 -or -not $Version.Equals($manifest.version) -or
    -not 'win-x64'.Equals($manifest.runtime) -or $manifest.sourceTreeSha256 -isnot [string] -or
    $manifest.sourceTreeSha256 -notmatch '\A[0-9a-f]{64}\z') {
    throw 'Expected a version-matched win-x64 package manifest with sourceTreeSha256.'
}
$installerName = "ClipBar-Setup-$Version.exe"
$releaseAssets = Join-Path $package 'release-assets'
$sums = Join-Path $releaseAssets 'SHA256SUMS.txt'
$originalSums = Get-VerifiedChecksums $releaseAssets $manifest.assets $installerName

$icon = Join-Path $root 'src\ClipBar.App\Assets\app.ico'
$script = Join-Path $root 'scripts\installer.iss'
Assert-PlainPath $icon
Assert-PlainPath $script

if (-not $IsccPath) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    $IsccPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $IsccPath) {
        $command = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($command) { $IsccPath = $command.Source }
    }
    if (-not $IsccPath) { throw 'ISCC.exe (Inno Setup 6) not found. Install it or pass -IsccPath.' }
}

$id = [Guid]::NewGuid().ToString('N')
$stage = Join-Path $package ('.installer-' + $id)
$stagedExe = Join-Path $stage $installerName
$pending = Join-Path $releaseAssets ('.SHA256SUMS-' + $id + '.tmp')
$stageCreated = $false
$pendingCreated = $false
Assert-PlainPath $source
$sourceLock = [IO.File]::OpenRead($source)
try {
    Assert-Asset $source $manifest.assets.standard 'ClipBar-win-x64.exe' $true
    $payloadVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($source).FileVersion
    if ($payloadVersion -cne "$Version.0") {
        throw "Source exe FileVersion '$payloadVersion' does not match '$Version.0'."
    }
    New-Item -ItemType Directory -Path $stage | Out-Null
    $stageCreated = $true
    $arguments = @(
        ('/DSourceExe=' + $source), ('/DSourceIcon=' + $icon), ('/DMyVersion=' + $Version),
        ('/O' + $stage), ('/FClipBar-Setup-' + $Version), $script
    )
    Write-Host ('Compiling installer with ' + $IsccPath)
    & $IsccPath @arguments
    if ($LASTEXITCODE -ne 0) { throw 'ISCC failed.' }

    Assert-PlainPath $stagedExe
    $size = (Get-Item -LiteralPath $stagedExe).Length
    if ($size -le 0 -or [IO.Directory]::GetFileSystemEntries($stage).Length -ne 1) {
        throw 'Expected exactly one non-empty installer.'
    }
    $hash = (Get-FileHash -LiteralPath $stagedExe -Algorithm SHA256).Hash.ToLowerInvariant()
    Assert-PlainPath $manifestPath
    if (-not $manifestText.Equals([IO.File]::ReadAllText($manifestPath)) -or
        -not $originalSums.Equals((Get-VerifiedChecksums $releaseAssets $manifest.assets $installerName))) {
        throw 'The package changed during compilation.'
    }
    $lines = @($originalSums.Split("`n")[0, 1]) + ($hash + '  ' + $installerName)
    $bytes = [Text.Encoding]::ASCII.GetBytes(($lines -join "`n") + "`n")
    $stream = [IO.File]::Open($pending, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $pendingCreated = $true
    try { $stream.Write($bytes, 0, $bytes.Length) }
    finally { $stream.Dispose() }

    [IO.Directory]::Move($stage, $output)
    try {
        Assert-PlainPath $sums
        Assert-PlainPath $pending
        [IO.File]::Replace($pending, $sums, [NullString]::Value)
        $pendingCreated = $false
        $stageCreated = $false
    }
    catch {
        Assert-PlainPath $output
        [IO.Directory]::Move($output, $stage)
        throw
    }
}
finally {
    $sourceLock.Dispose()
    if ($pendingCreated) {
        Assert-PlainPath $pending
        [IO.File]::Delete($pending)
    }
    if ($stageCreated) {
        Assert-PlainPath $stage
        [IO.File]::Delete($stagedExe)
        if ([IO.Directory]::GetFileSystemEntries($stage).Length -eq 0) {
            [IO.Directory]::Delete($stage)
        }
    }
}

$installer = Join-Path $output $installerName
Write-Host ("Installer: $installer ($size bytes, sha256 $hash)")
Write-Host ('Updated ' + $sums)
