param(
    [string]$DotNet = 'dotnet',
    [string]$Artifacts = (Join-Path $PSScriptRoot ("..\output\windows-tests\" + [guid]::NewGuid().ToString('N')))
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$Artifacts = [IO.Path]::GetFullPath($Artifacts)
if (Test-Path -LiteralPath $Artifacts) { throw "Use a fresh test directory: $Artifacts" }
$projects = @(Get-ChildItem -LiteralPath (Join-Path $root 'tests'), (Join-Path $root 'plugins\VideoBooth\tests') -Filter '*.csproj' -Recurse -File | Sort-Object FullName)
if (!$projects.Count) { throw 'No .NET test projects were found.' }

# The lens suite renders synthetic frames offscreen. Physical devices and
# interactive UI checks remain explicit. Keys are project names, values are assemblies.
$suites = [ordered]@{
    CardQuizChecks = 'CardQuizChecks'
    CardQuizServiceChecks = 'CardQuizServiceChecks'
    DesktopChecks = 'DesktopChecks'
    UpdateChecks = 'UpdateChecks'
    BanbanCameraLensChecks = 'ICeClass.ReceiverOfflineChecks'
}
$failed = @()
foreach ($project in $projects) {
    Write-Host "Building $($project.BaseName)"
    & $DotNet build $project.FullName -c Release --artifacts-path $Artifacts -p:EmbedVoiceResources=false --nologo
    if ($LASTEXITCODE -ne 0) { $failed += $project.Name }
}
if ($failed.Count) { throw "Failed .NET test projects: $($failed -join ', ')" }
Write-Host "Compiled $($projects.Count) .NET test projects."
foreach ($name in $suites.Keys) {
    $dll = Join-Path $Artifacts "bin\$name\release\$($suites[$name]).dll"
    if (!(Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Missing test assembly: $dll" }
    Write-Host "Running $name"
    & $DotNet $dll
    if ($LASTEXITCODE -ne 0) { $failed += $name }
}
if ($failed.Count) { throw "Failed Windows suites: $($failed -join ', ')" }
& $DotNet msbuild (Join-Path $root 'tests/MaintenanceChecks.proj') "-p:ChecksRoot=$Artifacts\maintenance" -nologo
if ($LASTEXITCODE -ne 0) { throw 'Failed isolated maintenance checks.' }
Write-Host "Passed $($suites.Count) Windows suites."
