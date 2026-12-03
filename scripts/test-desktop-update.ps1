param([string]$Dotnet = '')

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (-not $Dotnet) {
    $Dotnet = Join-Path $projectRoot '.tools\desktop-sdk\runtime\dotnet.exe'
    if (-not (Test-Path -LiteralPath $Dotnet -PathType Leaf)) { $Dotnet = 'dotnet' }
}
Push-Location $projectRoot
try {
    $root = Join-Path ([IO.Path]::GetTempPath()) ('ICeClass-teacher-updates-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $root | Out-Null
    Write-Host "Isolated teacher update test directory: $root"

    $installerChecks = Join-Path $root 'installer-checks'
    & $Dotnet build tests/UpdateChecks/UpdateChecks.csproj -c Release --artifacts-path (Join-Path $root 'installer-build') -o $installerChecks --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Desktop updater checks did not build.' }
    & $Dotnet (Join-Path $installerChecks 'UpdateChecks.dll') --teacher-installer-checks
    if ($LASTEXITCODE -ne 0) { throw 'Desktop updater checks failed.' }

    $desktopChecks = Join-Path $root 'desktop-checks'
    & $Dotnet build tests/DesktopChecks/DesktopChecks.csproj -c Release --artifacts-path (Join-Path $root 'checks-build') -o $desktopChecks --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Desktop startup checks did not build.' }

    $desktop = 'Desktop/ICeClass.Desktop.csproj'
    $publish = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:DebugType=None', '-p:DebugSymbols=false', '--nologo')
    $healthy = Join-Path $root 'healthy'
    & $Dotnet publish $desktop @publish --artifacts-path (Join-Path $root 'healthy-build') -o $healthy
    if ($LASTEXITCODE -ne 0) { throw 'Desktop startup fixture did not build.' }

    $broken = Join-Path $root 'broken'
    $fixtureTargets = Join-Path $root 'BrokenBridge.targets'
    Set-Content -LiteralPath (Join-Path $root 'broken.js') -Encoding UTF8 -Value 'throw new Error("Bundled bridge fixture failed to initialize");'
    Set-Content -LiteralPath $fixtureTargets -Encoding UTF8 -Value @'
<Project>
  <Target Name="SubstituteTeacherBridge" BeforeTargets="PrepareForBuild">
    <ItemGroup>
      <EmbeddedResource Remove="teacher-actions.js" />
      <EmbeddedResource Include="$(MSBuildThisFileDirectory)broken.js" LogicalName="ICeClass.Desktop.teacher-actions.js" />
    </ItemGroup>
  </Target>
</Project>
'@
    & $Dotnet publish $desktop @publish --artifacts-path (Join-Path $root 'broken-build') -o $broken '-p:Version=9.0.0' "-p:CustomAfterMicrosoftCommonTargets=$fixtureTargets"
    if ($LASTEXITCODE -ne 0) { throw 'Broken bridge fixture did not build.' }

    & $Dotnet (Join-Path $desktopChecks 'DesktopChecks.dll') --teacher-startup-checks `
        (Join-Path $healthy 'ICeClass.Desktop.exe') (Join-Path $broken 'ICeClass.Desktop.exe') (Join-Path $root 'startup')
    if ($LASTEXITCODE -ne 0) { throw 'Desktop startup checks failed.' }
} finally { Pop-Location }
