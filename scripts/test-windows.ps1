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

# Only unattended suites with local fixtures. Camera, audio and interactive
# UI checks remain explicit. Avoid running a fixture executable as a test.
$suites = 'CardQuizChecks', 'CardQuizServiceChecks', 'DesktopChecks', 'UpdateChecks'
$failed = @()
foreach ($project in $projects) {
    Write-Host "Building $($project.BaseName)"
    & $DotNet build $project.FullName -c Release --artifacts-path $Artifacts -p:EmbedVoiceResources=false --nologo
    if ($LASTEXITCODE -ne 0) { $failed += $project.Name }
}
if ($failed.Count) { throw "Failed .NET test projects: $($failed -join ', ')" }
Write-Host "Compiled $($projects.Count) .NET test projects."
foreach ($name in $suites) {
    $dll = Join-Path $Artifacts "bin\$name\release\$name.dll"
    if (!(Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Missing test assembly: $dll" }
    Write-Host "Running $name"
    & $DotNet $dll
    if ($LASTEXITCODE -ne 0) { $failed += $name }
}
if ($failed.Count) { throw "Failed Windows suites: $($failed -join ', ')" }
Write-Host "Passed $($suites.Count) Windows suites."
