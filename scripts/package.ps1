# Build trusted ClipBar source only. No tests, data copy, process termination or release upload.
# Build products go to a new OutputDirectory inside WorkspaceRoot.
# Optional PackageSource selects an existing LOCAL feed/cache for offline builds.
# Otherwise dotnet uses the caller's normal NuGet configuration.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ProjectRoot,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [Parameter(Mandatory = $true)][string]$WorkspaceRoot,
    [string]$PackageSource,
    [string]$Version = '1.2.1'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Test-ReleaseVersion([string]$Value) {
    $parts = $Value.Split('.')
    if ($parts.Count -ne 3) { return $false }
    foreach ($part in $parts) {
        if ($part -notmatch '\A(?:0|[1-9][0-9]{0,4})\z' -or [int]$part -gt 65534) { return $false }
    }
    return $true
}

function Get-NativePath([string]$Value) {
    if ($Value -notmatch '^[A-Za-z]:[\\/]' -or $Value -match '(^|[\\/])\.\.([\\/]|$)') {
        throw 'Use an absolute native Windows path without parent traversal.'
    }
    $full = [IO.Path]::GetFullPath($Value)
    if ($full -eq [IO.Path]::GetPathRoot($full) -or $full -match '^[A-Za-z]:[\\/](tmp|temp|e)([\\/]|$)') {
        throw 'A drive root or reserved temporary root is not a legal workspace path.'
    }
    return $full.TrimEnd([char[]]@('\', '/'))
}

function Assert-NoLinks([string]$Path) {
    $current = $Path
    while ($current) {
        $item = Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Symlink/reparse point is not allowed: $current"
        }
        $parent = [IO.Directory]::GetParent($current)
        if ($null -eq $parent) { break }
        $current = $parent.FullName
    }
}

function Test-Within([string]$Path, [string]$Parent) {
    return ($Path -eq $Parent -or $Path.StartsWith($Parent + '\', [StringComparison]::OrdinalIgnoreCase))
}

function Get-StreamSha256([IO.Stream]$Stream) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString($sha.ComputeHash($Stream)).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $Stream.Dispose()
        $sha.Dispose()
    }
}

function Get-TreeFiles([IO.DirectoryInfo]$Directory, [switch]$SkipBuildOutputs) {
    foreach ($entry in $Directory.EnumerateFileSystemInfos()) {
        $isDirectory = $entry -is [IO.DirectoryInfo]
        if ($isDirectory -and $SkipBuildOutputs -and $entry.Name -in 'bin', 'obj') { continue }
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Symlink/reparse point is not allowed: $($entry.FullName)"
        }
        if ($isDirectory) {
            Get-TreeFiles $entry -SkipBuildOutputs:$SkipBuildOutputs
        } else {
            $entry.FullName
        }
    }
}

function Get-SourceTreeSha256([string]$Root) {
    $source = Join-Path $Root 'src'
    Assert-NoLinks $source
    $paths = [Collections.Generic.List[string]]::new()
    foreach ($file in (Get-TreeFiles $source -SkipBuildOutputs)) {
        $paths.Add($file.Substring($Root.Length + 1).Replace('\', '/'))
    }
    foreach ($name in @('global.json', 'NuGet.Config', 'packages.lock.json', 'Directory.Packages.props',
                        'Directory.Build.props', 'Directory.Build.targets', 'Directory.Build.rsp', 'MSBuild.rsp',
                        '.editorconfig', '.globalconfig', 'ClipBar.slnx', 'build.cmd', 'scripts/package.ps1')) {
        $path = Join-Path $Root $name
        if (Test-Path -LiteralPath $path -PathType Leaf) {
            Assert-NoLinks $path
            $paths.Add($name)
        }
    }
    $paths.Sort([StringComparer]::Ordinal)
    $index = [Text.StringBuilder]::new()
    foreach ($name in $paths) {
        $hash = Get-StreamSha256 ([IO.File]::OpenRead((Join-Path $Root $name)))
        [void]$index.Append($hash).Append('  ').Append($name).Append("`n")
    }
    return Get-StreamSha256 ([IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($index.ToString())))
}

function Get-ProjectGitHead([string]$Root) {
    $gitDir = Join-Path $Root '.git'
    if (-not (Test-Path -LiteralPath $gitDir)) { return }
    $git = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $git) { return }
    try {
        $head = & $git.Source --git-dir $gitDir --work-tree $Root rev-parse --verify --quiet HEAD 2>$null
        if ($LASTEXITCODE -eq 0 -and $head -is [string] -and $head -match '^(?:[0-9a-f]{40}|[0-9a-f]{64})$') {
            return $head.ToLowerInvariant()
        }
    }
    catch { Write-Verbose 'Git HEAD is unavailable.' }
}

if (-not (Test-ReleaseVersion $Version)) {
    throw 'Version must have three decimal components (0-65534) without leading zeros.'
}
$ProjectRoot = Get-NativePath $ProjectRoot
$OutputDirectory = Get-NativePath $OutputDirectory
$WorkspaceRoot = Get-NativePath $WorkspaceRoot
if ($PackageSource) {
    $PackageSource = Get-NativePath $PackageSource
    Assert-NoLinks $PackageSource
}
foreach ($path in @($WorkspaceRoot, $ProjectRoot, $OutputDirectory)) {
    Assert-NoLinks $path
}
if (-not (Test-Path -LiteralPath $WorkspaceRoot -PathType Container) -or
    -not (Test-Within $ProjectRoot $WorkspaceRoot) -or
    -not (Test-Within $OutputDirectory $WorkspaceRoot)) {
    throw 'ProjectRoot and OutputDirectory must be inside the existing explicit workspace.'
}
if (Test-Within $OutputDirectory $ProjectRoot) { throw 'Output and project must not overlap.' }
if (Test-Within $ProjectRoot $OutputDirectory) { throw 'Output and project must not overlap.' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'OutputDirectory already exists; choose a fresh directory.' }
$outputParent = [IO.Path]::GetDirectoryName($OutputDirectory)
if (-not (Test-Path -LiteralPath $outputParent -PathType Container)) {
    throw 'The output parent must already exist.'
}
if ($PackageSource -and -not (Test-Path -LiteralPath $PackageSource -PathType Container)) {
    throw 'PackageSource must be an existing local NuGet package directory.'
}
$project = Join-Path $ProjectRoot 'src\ClipBar.App\ClipBar.App.csproj'
Assert-NoLinks $project
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw 'ClipBar.App.csproj is missing.' }
$dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source

$staging = Get-NativePath (Join-Path $outputParent ('.clipbar-' + [Guid]::NewGuid().ToString('N')))
if ([IO.Path]::GetDirectoryName($staging) -ne $outputParent -or -not (Test-Within $staging $WorkspaceRoot) -or
    $staging -eq $OutputDirectory -or (Test-Path -LiteralPath $staging)) {
    throw 'Expected a fresh sibling staging directory.'
}
Assert-NoLinks $staging
$work = Join-Path $staging 'work'
$release = Join-Path $staging 'release'
$owner = [Guid]::NewGuid().ToString('N')
$marker = Join-Path $staging '.owner'
$environment = @{
    PYTHONUTF8 = '1'; PYTHONIOENCODING = 'utf-8'; PYTHONDONTWRITEBYTECODE = '1'
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'; DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'; DOTNET_NOLOGO = '1'
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'; DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = '1'
    MSBUILDDISABLENODEREUSE = '1'; DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
}
$previous = @{}
$pushed = $false
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    Assert-NoLinks $staging
    New-Item -ItemType File -Path $marker -Value $owner | Out-Null
    New-Item -ItemType Directory -Path $work | Out-Null
    foreach ($name in @('DOTNET_CLI_HOME', 'TEMP', 'TMP', 'NUGET_PACKAGES', 'NUGET_HTTP_CACHE_PATH',
                        'NUGET_SCRATCH', 'NUGET_PLUGINS_CACHE_PATH', 'DOTNET_BUNDLE_EXTRACT_BASE_DIR')) {
        $directory = Join-Path $work $name.ToLowerInvariant()
        New-Item -ItemType Directory -Path $directory | Out-Null
        $environment[$name] = $directory
    }
    foreach ($name in $environment.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $environment[$name], 'Process')
    }
    Push-Location -LiteralPath $ProjectRoot
    $pushed = $true
    $sourceTreeSha256 = Get-SourceTreeSha256 $ProjectRoot
    $gitHead = Get-ProjectGitHead $ProjectRoot
    $sdkVersion = (& $dotnet --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or -not $sdkVersion) { throw 'Unable to identify the selected .NET SDK.' }
    $modes = @(
        @{ Name = 'standard'; SelfContained = 'true'; Compression = 'true'; Asset = 'ClipBar-win-x64.exe' },
        @{ Name = 'lite'; SelfContained = 'false'; Compression = 'false'; Asset = 'ClipBar-lite-win-x64.exe' }
    )
    foreach ($mode in $modes) {
        $publish = Join-Path $work $mode.Name
        $artifacts = Join-Path $work ('artifacts-' + $mode.Name)
        $arguments = @(
            'publish', $project, '-c', 'Release', '-r', 'win-x64',
            '--self-contained', $mode.SelfContained, '--artifacts-path', $artifacts,
            '--output', $publish, '--disable-build-servers',
            '-p:UseSharedCompilation=false',
            '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
            ('-p:EnableCompressionInSingleFile=' + $mode.Compression),
            '-p:DebugType=None', '-p:DebugSymbols=false', '-p:CopyOutputSymbolsToPublishDirectory=false',
            '-p:Deterministic=true', '-p:ContinuousIntegrationBuild=true',
            '-p:EnableSourceControlManagerQueries=false', '-p:EnableSourceLink=false',
            '-p:IncludeSourceRevisionInInformationalVersion=false',
            ('-p:PathMap=' + $ProjectRoot + '=/_/src'),
            ('-p:Version=' + $Version), ('-p:AssemblyVersion=' + $Version + '.0'),
            ('-p:FileVersion=' + $Version + '.0')
        )
        if ($PackageSource) { $arguments += @('--source', $PackageSource, '-p:NuGetAudit=false') }
        Write-Host ('Publishing ' + $mode.Name + ' with SDK ' + $sdkVersion)
        & $dotnet @arguments
        if ($LASTEXITCODE -ne 0) { throw ('dotnet publish failed: ' + $mode.Name) }
    }
    if ((Get-SourceTreeSha256 $ProjectRoot) -ne $sourceTreeSha256) {
        throw 'Source inputs changed during packaging. Retry with a stable source tree.'
    }

    Assert-NoLinks $staging
    $releaseAssets = Join-Path $release 'release-assets'
    New-Item -ItemType Directory -Path $release | Out-Null
    New-Item -ItemType Directory -Path $releaseAssets | Out-Null
    $assets = [ordered]@{}
    $checksums = [Collections.Generic.List[string]]::new()
    foreach ($mode in $modes) {
        $publish = Join-Path $work $mode.Name
        Assert-NoLinks $publish
        $published = @(Get-ChildItem -LiteralPath $publish -Force)
        if ($published.Count -ne 1 -or $published[0].Name -cne 'ClipBar.exe' -or
            $published[0].PSIsContainer -or $published[0].Length -eq 0) {
            throw ('Expected only ClipBar.exe (no PDB/data/extra content): ' + $mode.Name)
        }
        Assert-NoLinks $published[0].FullName
        $destination = Join-Path $release $mode.Name
        New-Item -ItemType Directory -Path $destination | Out-Null
        $executable = Join-Path $destination 'ClipBar.exe'
        [IO.File]::Move($published[0].FullName, $executable)
        $assetPath = Join-Path $releaseAssets $mode.Asset
        [IO.File]::Copy($executable, $assetPath)
        $hash = Get-StreamSha256 ([IO.File]::OpenRead($assetPath))
        $assets[$mode.Name] = [ordered]@{
            name = $mode.Asset; bytes = [long](Get-Item -LiteralPath $assetPath).Length; sha256 = $hash
            selfContained = ($mode.SelfContained -eq 'true'); compressed = ($mode.Compression -eq 'true')
        }
        $checksums.Add($hash + '  ' + $mode.Asset)
    }
    $metadata = [ordered]@{
        schemaVersion = 1; version = $Version; runtime = 'win-x64'; sdkVersion = $sdkVersion; assets = $assets
        sourceTreeSha256 = $sourceTreeSha256
    }
    if ($gitHead) { $metadata['gitHead'] = $gitHead }
    [IO.File]::WriteAllText((Join-Path $release 'manifest.json'),
        ($metadata | ConvertTo-Json -Depth 5) + "`n", (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText((Join-Path $releaseAssets 'SHA256SUMS.txt'),
        ($checksums -join "`n") + "`n", [Text.Encoding]::ASCII)
    Assert-NoLinks $release
    Assert-NoLinks $OutputDirectory
    if (Test-Path -LiteralPath $OutputDirectory) { throw 'OutputDirectory already exists; refusing to replace it.' }
    [IO.Directory]::Move($release, $OutputDirectory)
    Write-Host ('Release assets: ' + (Join-Path $OutputDirectory 'release-assets'))
    Write-Host ('Metadata: ' + (Join-Path $OutputDirectory 'manifest.json'))
}
finally {
    if ($pushed) { Pop-Location }
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
    }
    try {
        Assert-NoLinks $marker
        $resolved = (Resolve-Path -LiteralPath $staging).ProviderPath
        if ($resolved -ne $staging -or [IO.Path]::GetDirectoryName($resolved) -ne $outputParent -or
            -not (Test-Within $resolved $WorkspaceRoot) -or [IO.File]::ReadAllText($marker) -cne $owner) {
            throw 'Staging ownership could not be verified.'
        }
        Get-TreeFiles $resolved | Out-Null
        Remove-Item -LiteralPath $resolved -Force -Recurse
    }
    catch { Write-Warning "Staging retained at ${staging}: $_" }
}
