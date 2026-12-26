param(
    [string]$DistributionDirectory = '',
    [string]$VideoBoothArchive = '',
    [string]$VideoBoothManifest = '',
    [string]$BuildScratchDirectory = '',
    [switch]$KeepBuildScratch
)
$ErrorActionPreference = 'Stop'
$classroomProjectRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
Set-Location $classroomProjectRoot
$classroomDistributionRoot = if ($DistributionDirectory) { [IO.Path]::GetFullPath($DistributionDirectory) } else { Join-Path $classroomProjectRoot 'dist' }
$classroomBuildRoot = if ($BuildScratchDirectory) { [IO.Path]::GetFullPath($BuildScratchDirectory) } else { Join-Path $classroomProjectRoot '.tools\classroom-build' }
$classroomWorkDirectory = Join-Path $classroomBuildRoot ('run-' + [Guid]::NewGuid().ToString('N'))

function Assert-ClassroomWorkDirectory([string]$Path) {
    $absolute = [IO.Path]::GetFullPath($Path)
    if ((Split-Path -Parent $absolute).TrimEnd('\') -ne $classroomBuildRoot.TrimEnd('\') -or
        (Split-Path -Leaf $absolute) -notmatch '^run-[0-9a-f]{32}$') {
        throw "Unexpected classroom build directory: $absolute"
    }
    $ancestor = $absolute
    while ($ancestor) {
        if (Test-Path -LiteralPath $ancestor) {
            $item = Get-Item -LiteralPath $ancestor -Force
            if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Build directory must not contain links or junctions: $ancestor"
            }
        }
        $ancestor = Split-Path -Parent $ancestor
    }
}

Assert-ClassroomWorkDirectory $classroomWorkDirectory
$classroomDotnet = 'dotnet'
if (Test-Path -LiteralPath '.tools\dotnet\dotnet.exe') { $classroomDotnet = (Resolve-Path -LiteralPath '.tools\dotnet\dotnet.exe').Path }
if (Test-Path -LiteralPath '.tools\desktop-sdk\runtime\dotnet.exe') { $classroomDotnet = (Resolve-Path -LiteralPath '.tools\desktop-sdk\runtime\dotnet.exe').Path }
if ($env:ICECLASS_DOTNET) { $classroomDotnet = $env:ICECLASS_DOTNET }
$classroomPython = 'python.exe'
if ($env:ICECLASS_PYTHON) { $classroomPython = $env:ICECLASS_PYTHON }

New-Item -ItemType Directory -Path $classroomWorkDirectory -Force | Out-Null
try {
    $videoBoothArguments = @()
    if ($VideoBoothArchive -or $VideoBoothManifest) {
        if (!$VideoBoothArchive -or !$VideoBoothManifest) { throw '请同时提供 -VideoBoothArchive 和 -VideoBoothManifest。' }
        . (Join-Path $PSScriptRoot 'video-booth-release.ps1')
        $stagedZip = Join-Path $classroomWorkDirectory 'VideoBooth.zip'
        $stagedReceipt = Join-Path $classroomWorkDirectory 'VideoBooth.json'
        $stagedSignature = Join-Path $classroomWorkDirectory 'VideoBooth.sig'
        Copy-Item -LiteralPath ([IO.Path]::ChangeExtension($VideoBoothManifest, '.sig')) -Destination $stagedSignature
        Copy-Item -LiteralPath $VideoBoothArchive -Destination $stagedZip
        Copy-Item -LiteralPath $VideoBoothManifest -Destination $stagedReceipt
        $null = Read-VideoBoothBuildManifest $stagedZip $stagedReceipt $classroomDotnet -ArtifactsPath (Join-Path $classroomWorkDirectory 'artifacts')
        $videoBoothArguments = @("-p:VideoBoothManifest=$stagedReceipt", "-p:VideoBoothSignature=$stagedSignature")
    }
    Write-Host '[1/3] Checking .NET SDK...'
    & $classroomDotnet --version
    if ($LASTEXITCODE -ne 0) { throw '.NET 8 SDK was not found.' }
    Write-Host '[2/3] Preparing verified offline voice assets...'
    & $classroomPython (Join-Path $PSScriptRoot 'prepare-banban-voice.py')
    if ($LASTEXITCODE -ne 0) { throw 'Voice asset preparation failed.' }

    Write-Host '[3/3] Building the self-contained classroom program...'
    $publishDirectory = Join-Path $classroomWorkDirectory 'publish'
    $artifactsDirectory = Join-Path $classroomWorkDirectory 'artifacts'
    & $classroomDotnet publish (Join-Path $classroomProjectRoot 'Receiver\Receiver.csproj') `
        -c Release -r win-x64 --self-contained true -o $publishDirectory `
        --artifacts-path $artifactsDirectory -p:EmbedVoiceResources=false @videoBoothArguments `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Classroom build failed.' }
    $program = Join-Path $publishDirectory 'ICeClass.exe'
    if (-not (Test-Path -LiteralPath $program -PathType Leaf)) { throw 'Classroom build did not produce ICeClass.exe.' }
    $outputDirectory = Join-Path $classroomDistributionRoot 'receiver'
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    Copy-Item -LiteralPath $program -Destination (Join-Path $outputDirectory 'ICeClass.exe') -Force
    Copy-Item -LiteralPath (Join-Path $publishDirectory 'ICeClass.Maintenance.exe') -Destination $outputDirectory -Force
    Write-Host (Join-Path $outputDirectory 'ICeClass.exe')
    if ($videoBoothArguments.Count) {
        $resources = Join-Path $outputDirectory 'VoiceResources'
        New-Item -ItemType Directory -Path $resources -Force | Out-Null
        Copy-Item -LiteralPath $stagedZip -Destination (Join-Path $resources 'VideoBooth.zip') -Force
        Copy-Item -LiteralPath $stagedReceipt -Destination (Join-Path $outputDirectory 'VideoBooth.json') -Force
        Copy-Item -LiteralPath $stagedSignature -Destination (Join-Path $outputDirectory 'VideoBooth.sig') -Force
    }
} finally {
    # Only remove our unique temporary directory, after validating its absolute ancestry.
    Assert-ClassroomWorkDirectory $classroomWorkDirectory
    if (!$KeepBuildScratch -and (Test-Path -LiteralPath $classroomWorkDirectory)) {
        Remove-Item -LiteralPath $classroomWorkDirectory -Recurse -ErrorAction Stop
    }
}
