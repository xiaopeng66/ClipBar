# Builds the ClipBar installer from an already-published single-file exe.
# Usage:
#   powershell -File scripts\build-installer.ps1 -SourceExe <ClipBar.exe> -OutputDirectory <new-dir> [-Version 1.2.0]
# The exe must be the standard self-contained build: the installer carries one binary, not the lite one.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SourceExe,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version = '1.2.0',
    [string]$IsccPath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Resolve-NativePath([string]$Value) {
    if ($Value -notmatch '^[A-Za-z]:[\\/]' -or $Value -match '(^|[\\/])\.\.([\\/]|$)') {
        throw 'Use an absolute native Windows path without parent traversal.'
    }
    return [IO.Path]::GetFullPath($Value)
}

$root = Resolve-NativePath (Split-Path -Parent $PSScriptRoot)
$source = Resolve-NativePath $SourceExe
$output = Resolve-NativePath $OutputDirectory
if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Source exe not found: $source" }
if (Test-Path -LiteralPath $output) { throw 'OutputDirectory already exists; choose a fresh directory.' }

# The installer is named and versioned from -Version, so the payload must agree. A stale exe in a
# correctly named folder used to produce an installer whose metadata said one version while the
# binary carried another (F-072).
$payloadVersion = (Get-Item -LiteralPath $source).VersionInfo.FileVersion
if ([string]::IsNullOrWhiteSpace($payloadVersion) -or
    -not ($payloadVersion -eq $Version -or $payloadVersion.StartsWith($Version + '.'))) {
    throw "Source exe version '$payloadVersion' does not match installer version '$Version'."
}

$icon = Join-Path $root 'src\ClipBar.App\Assets\app.ico'
if (-not (Test-Path -LiteralPath $icon -PathType Leaf)) { throw "Icon not found: $icon" }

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
        $IsccPath = $command.Source
    }
    if (-not $IsccPath) { throw 'ISCC.exe (Inno Setup 6) not found. Install it or pass -IsccPath.' }
}

# Fresh output only: ISCC refuses to overwrite an existing installer otherwise.
New-Item -ItemType Directory -Path $output | Out-Null
$arguments = @(
    ('/DSourceExe=' + $source),
    ('/DSourceIcon=' + $icon),
    ('/DMyVersion=' + $Version),
    ('/O' + $output),
    ('/FClipBar-Setup-' + $Version),
    (Join-Path $root 'scripts\installer.iss')
)
Write-Host ('Compiling installer with ' + $IsccPath)
& $IsccPath @arguments
if ($LASTEXITCODE -ne 0) { throw 'ISCC failed.' }

$installer = Join-Path $output ('ClipBar-Setup-' + $Version + '.exe')
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw 'Installer was not produced.' }
$size = (Get-Item -LiteralPath $installer).Length
$hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()

# The public download page promises that SHA256SUMS covers every listed file, including the
# installer, but package.ps1 can only hash the two EXEs it produced (F-003). When the packaged
# release-assets folder is the chosen output (or a sibling), append this installer so the published
# checksum file is complete instead of silently missing an entry.
$sums = @(
    (Join-Path $output 'SHA256SUMS.txt'),
    (Join-Path (Join-Path (Split-Path -Parent $output) 'release-assets') 'SHA256SUMS.txt')
) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if ($sums) {
    $name = Split-Path -Leaf $installer
    $line = $hash + '  ' + $name
    $existing = @(Get-Content -LiteralPath $sums | Where-Object { $_ -and ($_ -notmatch ([regex]::Escape('  ' + $name) + '$')) })
    $existing += $line
    [IO.File]::WriteAllText($sums, ($existing -join "`n") + "`n", [Text.Encoding]::ASCII)
    Write-Host ('Updated ' + $sums)
}

Write-Host ("Installer: $installer ($size bytes, sha256 $hash)")
