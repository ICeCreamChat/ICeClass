param([switch]$SkipBuild, [string]$DistributionDirectory = '', [switch]$ProgramOnly, [string]$WebView2Cab = '')
$ErrorActionPreference = 'Stop'
$desktopRoot = Split-Path -Parent $PSScriptRoot
Set-Location $desktopRoot
$desktopDistribution = if ($DistributionDirectory) { [IO.Path]::GetFullPath($DistributionDirectory) } else { Join-Path $desktopRoot 'dist' }
$desktopOutput = Join-Path $desktopDistribution 'desktop'
$desktopDotnet = 'dotnet'
if (Test-Path '.tools\dotnet\dotnet.exe') { $desktopDotnet = (Resolve-Path '.tools\dotnet\dotnet.exe').Path }
if (Test-Path '.tools\desktop-sdk\runtime\dotnet.exe') { $desktopDotnet = (Resolve-Path '.tools\desktop-sdk\runtime\dotnet.exe').Path }
if ($env:ICECLASS_DOTNET) { $desktopDotnet = $env:ICECLASS_DOTNET }
if (-not $SkipBuild) {
    & $desktopDotnet publish 'Desktop\ICeClass.Desktop.csproj' -c Release -r win-x64 --self-contained true -o $desktopOutput -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Windows 教师端构建失败。' }
}
$desktopExecutable = Join-Path $desktopOutput 'ICeClass.Desktop.exe'
if (-not (Test-Path -LiteralPath $desktopExecutable)) { throw '找不到Windows 教师端 EXE。' }
if ($ProgramOnly) { return }
# Standalone delivery uses exactly the resources of the integrated full package.
. (Join-Path $PSScriptRoot 'direct-resources.ps1')
$python = if ($env:ICECLASS_PYTHON) { $env:ICECLASS_PYTHON } else { 'python.exe' }
& $python (Join-Path $PSScriptRoot 'prepare-banban-asr.py')
if ($LASTEXITCODE -ne 0) { throw '教师端识别资源准备失败。' }
$delivery = Join-Path $desktopDistribution 'desktop-delivery'
if (Test-Path -LiteralPath $delivery) {
    $delivery += '-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
}
$desktopPackage = Join-Path $delivery 'Windows教师端'
New-Item -ItemType Directory -Path $desktopPackage | Out-Null
Copy-Item -LiteralPath $desktopExecutable -Destination $desktopPackage
Copy-TeacherResources $desktopPackage $WebView2Cab
Copy-Item -LiteralPath (Join-Path $desktopOutput 'ICeClass.Maintenance.exe') -Destination (Join-Path $desktopPackage 'Resources\重置与卸载.exe')
$desktopProject = [xml](Get-Content -LiteralPath 'Desktop\ICeClass.Desktop.csproj' -Raw -Encoding UTF8)
$desktopVersion = [string]$desktopProject.Project.PropertyGroup.Version
$desktopZip = Join-Path $delivery "ICeClass-$desktopVersion-desktop-windows-x64-offline.zip"
Compress-Archive -LiteralPath $desktopPackage -DestinationPath $desktopZip
Write-Host "完整解压后直接打开：$desktopPackage\ICeClass.Desktop.exe"
Write-Host "教师端完整包：$desktopZip"
