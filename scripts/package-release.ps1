param(
    [switch]$SkipBuild,
    [string]$DistributionDirectory = '',
    [string]$PreviousServerDirectory = '',
    [string]$WebView2Cab = '',
    [switch]$RequireSignedUpdates,
    [string]$VideoBoothArchive = '',
    [string]$VideoBoothManifest = '',
    [switch]$RequireAuthenticode,
    [switch]$KeepStage
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $projectRoot
$authenticode = Join-Path $PSScriptRoot 'release-authenticode.ps1'
if ($RequireAuthenticode) { & $authenticode -Operation Check }
$signUpdates = $RequireSignedUpdates -or $env:ICECLASS_UPDATE_PRIVATE_KEY_FILE
if ($signUpdates -and $SkipBuild) { throw '签名发布必须重新构建两端，以验证构建内置的发布公钥。' }
$videoBoothArguments = @{}
if ($signUpdates -or $VideoBoothArchive -or $VideoBoothManifest) {
    if (!$VideoBoothArchive -or !$VideoBoothManifest) { throw '请同时提供 -VideoBoothArchive 和 -VideoBoothManifest。签名发布必须包含获准的视频展台 ZIP。' }
    if ($SkipBuild) { throw '提供视频展台插件时必须重建教室端，以内嵌签名收据。' }
    $videoBoothArguments.VideoBoothArchive = [IO.Path]::GetFullPath($VideoBoothArchive)
    $videoBoothArguments.VideoBoothManifest = [IO.Path]::GetFullPath($VideoBoothManifest)
    $videoBoothSignature = [IO.Path]::ChangeExtension($videoBoothArguments.VideoBoothManifest, '.sig')
    if (-not (Test-Path -LiteralPath $videoBoothSignature -PathType Leaf)) {
        throw "缺少视频展台签名 $videoBoothSignature。请先用发布 RSA 密钥签名展台收据。"
    }
}
$signingDotnet = if ($env:ICECLASS_DOTNET) { $env:ICECLASS_DOTNET } else { 'dotnet' }
$signingProject = Join-Path $PSScriptRoot 'UpdateSigning\UpdateSigning.csproj'
function Invoke-ReleaseSigning([string[]]$SignerArguments) {
    & $signingDotnet run --project $signingProject -c Release --no-launch-profile -- @SignerArguments
    if ($LASTEXITCODE -ne 0) { throw '发布签名或签名校验失败。' }
}
if ($signUpdates) { Invoke-ReleaseSigning -SignerArguments @('check-key') }
$distributionRoot = if ($DistributionDirectory) { [IO.Path]::GetFullPath($DistributionDirectory) } else { Join-Path $projectRoot 'dist' }
if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot 'build-classroom.ps1') -DistributionDirectory $distributionRoot -BuildScratchDirectory (Join-Path $distributionRoot 'build') -KeepBuildScratch:$KeepStage @videoBoothArguments
    & (Join-Path $PSScriptRoot 'build-desktop.ps1') -DistributionDirectory $distributionRoot -ProgramOnly
    if ($LASTEXITCODE -ne 0) { throw 'Windows 教师端构建失败。' }
}
$desktopExecutable = Join-Path $distributionRoot 'desktop\ICeClass.Desktop.exe'
if (-not (Test-Path -LiteralPath $desktopExecutable)) { throw '缺少Windows 教师端，请先运行 build-desktop.bat。' }
$receiver = Join-Path $distributionRoot 'receiver\ICeClass.exe'
if (-not (Test-Path -LiteralPath $receiver)) { throw '缺少 dist\receiver\ICeClass.exe，请先构建。' }
$payloadPython = 'python.exe'
if ($env:ICECLASS_PYTHON) { $payloadPython = $env:ICECLASS_PYTHON }
$previousServerRoot = if ($PreviousServerDirectory) { [IO.Path]::GetFullPath($PreviousServerDirectory) } else { '' }
if ($previousServerRoot) {
    foreach ($directory in @('receiver_release', 'desktop_release')) {
        if (-not (Test-Path -LiteralPath (Join-Path $previousServerRoot "$directory\update-plan.json") -PathType Leaf) -or
            -not (Test-Path -LiteralPath (Join-Path $previousServerRoot "$directory\payloads") -PathType Container)) {
            throw "上一版服务端缺少 $directory 的 update-plan.json 或 payloads：$previousServerRoot"
        }
    }
}
$project = [xml](Get-Content -LiteralPath (Join-Path $projectRoot 'Receiver\Receiver.csproj') -Raw -Encoding UTF8)
$version = [string]$project.Project.PropertyGroup.Version
$desktopProject = [xml](Get-Content -LiteralPath (Join-Path $projectRoot 'Desktop\ICeClass.Desktop.csproj') -Raw -Encoding UTF8)
$desktopVersion = [string]$desktopProject.Project.PropertyGroup.Version
$programs = @($receiver, $desktopExecutable)
if ($signUpdates -or $RequireAuthenticode) {
    foreach ($program in $programs) {
        $expectedVersion = if ($program -eq $desktopExecutable) { $desktopVersion } else { $version }
        $builtVersion = [version]([Diagnostics.FileVersionInfo]::GetVersionInfo($program).FileVersion)
        if ($builtVersion.ToString(3) -cne $expectedVersion) { throw "客户端程序版本与待签名版本不一致：$program" }
    }
}
# Authenticating the PE changes its bytes. Finish before delivery copies, manifests, deltas and ZIPs.
if ($RequireAuthenticode) { & $authenticode -Operation Sign -Executable $programs }
$releaseRoot = Join-Path $distributionRoot 'release'
foreach ($obsolete in @('classroom', 'desktop-windows-x64')) {
    if (Test-Path -LiteralPath (Join-Path $releaseRoot "ICeClass-$version-$obsolete.zip")) {
        throw '发布目录中存在同版本旧轻量包，请使用新的输出目录。'
    }
}
$stage = Join-Path $releaseRoot ('stage-' + [Guid]::NewGuid().ToString('N'))
$windowsRoot = Join-Path $stage 'ICeClass'
$serverRoot = Join-Path $stage 'ICeClass-server'
New-Item -ItemType Directory -Force -Path $windowsRoot, $serverRoot | Out-Null
try {
    $deliveryVideoBooth = @{}
    if ($videoBoothArguments.Count) {
        $deliveryVideoBooth.VideoBoothArchive = Join-Path $distributionRoot 'receiver\VoiceResources\VideoBooth.zip'
        $deliveryVideoBooth.VideoBoothManifest = Join-Path $distributionRoot 'receiver\VideoBooth.json'
    }
    & (Join-Path $PSScriptRoot 'prepare-delivery.ps1') -Unconfigured -OutputDirectory $windowsRoot -DistributionDirectory $distributionRoot -WebView2Cab $WebView2Cab @deliveryVideoBooth
    foreach ($directory in @('server', 'cloud\migrations', 'receiver_release', 'desktop_release', 'scripts')) {
        New-Item -ItemType Directory -Force -Path (Join-Path $serverRoot $directory) | Out-Null
    }
    $serverModules = Get-ChildItem -LiteralPath (Join-Path $projectRoot 'server') -File |
        Where-Object { $_.Extension -eq '.py' -and $_.Name -notlike 'test_*' -and $_.Name -ne 'preview.py' }
    foreach ($module in $serverModules) {
        Copy-Item -LiteralPath $module.FullName -Destination (Join-Path $serverRoot 'server')
    }
    foreach ($name in @('requirements.txt', 'install-ubuntu.sh')) {
        Copy-Item -LiteralPath (Join-Path $projectRoot "server\$name") -Destination (Join-Path $serverRoot 'server')
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'update-ubuntu.sh') -Destination (Join-Path $serverRoot 'scripts\update-ubuntu.sh')
    foreach ($relative in @('server\database_backup.py', 'scripts\update-ubuntu.sh')) {
        $file = Join-Path $serverRoot $relative
        $source = [IO.File]::ReadAllText($file)
        $lf = $source.Replace("`r`n", "`n").Replace("`r", "`n")
        [IO.File]::WriteAllText($file, $lf, [Text.UTF8Encoding]::new($false))
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'create-client-archives.py') -Destination (Join-Path $serverRoot 'scripts')
    Copy-Item -LiteralPath (Join-Path $projectRoot 'web_controller') -Destination $serverRoot -Recurse
    $boothSite = Join-Path $serverRoot 'plugins\VideoBooth\Site'
    New-Item -ItemType Directory -Path $boothSite -Force | Out-Null
    $boothRuntimeFiles = [ordered]@{}
    foreach ($name in @('phone.html', 'phone.js', 'phone-camera.js', 'phone-tools.css', 'shared.js', 'orientation.js', 'preparation-client.js',
                         'booth-media.js', 'process-recorder.js', 'lesson-audio.js', 'lesson-audio-worklet.js', 'styles.css', 'control-focus.css')) {
        Copy-Item -LiteralPath (Join-Path $projectRoot "plugins\VideoBooth\Site\$name") -Destination $boothSite
        $boothRuntimeFiles["plugins/VideoBooth/Site/$name"] = (Get-FileHash -LiteralPath (Join-Path $boothSite $name)).Hash.ToLowerInvariant()
    }
    $portrait = 'web_controller/assets/banban/portrait.webp'
    $boothRuntimeFiles[$portrait] = (Get-FileHash -LiteralPath (Join-Path $serverRoot $portrait)).Hash.ToLowerInvariant()
    $boothRuntimeManifest = Join-Path $boothSite 'runtime-manifest.json'
    [IO.File]::WriteAllText($boothRuntimeManifest, ($boothRuntimeFiles | ConvertTo-Json) + "`n")
    $boothRuntimeHash = (Get-FileHash -LiteralPath $boothRuntimeManifest).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $boothSite 'runtime-manifest.sha256'), "$boothRuntimeHash  runtime-manifest.json`n")
    Get-ChildItem -LiteralPath (Join-Path $projectRoot 'cloud\migrations') -Filter '*.sql' -File |
        Copy-Item -Destination (Join-Path $serverRoot 'cloud\migrations')
    Copy-Item -LiteralPath (Join-Path $windowsRoot 'docs') -Destination $serverRoot -Recurse
    # Installer scripts remain confined to the legacy lightweight distribution.
    $classroom = Join-Path $serverRoot 'receiver_release'
    $desktopFolder = Join-Path $serverRoot 'desktop_release'
    # Windows PowerShell 5.1 needs the BOM to display Chinese installer messages.
    [IO.File]::WriteAllText((Join-Path $classroom 'install.ps1'), (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'install-classroom.ps1') -Raw -Encoding UTF8), (New-Object Text.UTF8Encoding($true)))
    [IO.File]::WriteAllText((Join-Path $classroom '安装或升级.cmd'), "@echo off`r`ncd /d `"%~dp0`"`r`npowershell.exe -NoProfile -ExecutionPolicy Bypass -File `"%~dp0install.ps1`"`r`nif errorlevel 1 pause`r`n", [Text.Encoding]::ASCII)
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install-desktop.ps1') -Destination (Join-Path $desktopFolder 'install.ps1') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install-voice-resources.ps1') -Destination $desktopFolder -Force
    [IO.File]::WriteAllText((Join-Path $desktopFolder '安装到本机.cmd'), "@echo off`r`ncd /d `"%~dp0`"`r`npowershell.exe -NoProfile -ExecutionPolicy Bypass -File `"%~dp0install.ps1`"`r`nif errorlevel 1 pause`r`n", [Text.Encoding]::ASCII)
    foreach ($name in @('program-manifest.json', '一步使用说明.txt', '重置与卸载.exe')) {
        Copy-Item -LiteralPath (Join-Path $windowsRoot "教室端\Resources\$name") -Destination $classroom
    }
    $receiverPayloadArguments = @(
        (Join-Path $PSScriptRoot 'prepare-update-payloads.py'),
        '--project', (Join-Path $projectRoot 'Receiver\Receiver.csproj'),
        '--executable', $receiver,
        '--voice-directory', (Join-Path $projectRoot 'Receiver\Assets\Voice'),
        '--webview2-cab', (Join-Path $windowsRoot '教室端\Resources\VoiceResources\WebView2-x64.cab'),
        '--release-directory', (Join-Path $serverRoot 'receiver_release')
    )
    if ($deliveryVideoBooth.Count) {
        $receiverPayloadArguments += @('--video-booth-zip', (Join-Path $windowsRoot '教室端\Resources\VoiceResources\VideoBooth.zip'))
        foreach ($name in @('VideoBooth.json', 'VideoBooth.sig')) {
            Copy-Item -LiteralPath (Join-Path $windowsRoot "教室端\Resources\$name") -Destination (Join-Path $serverRoot 'receiver_release')
        }
    }
    $desktopPayloadArguments = @(
        (Join-Path $PSScriptRoot 'prepare-update-payloads.py'),
        '--project', (Join-Path $projectRoot 'Desktop\ICeClass.Desktop.csproj'),
        '--executable', $desktopExecutable,
        '--release-directory', (Join-Path $serverRoot 'desktop_release')
    )
    if ($previousServerRoot) {
        $receiverPayloadArguments += @('--previous-release-directory', (Join-Path $previousServerRoot 'receiver_release'))
        $desktopPayloadArguments += @('--previous-release-directory', (Join-Path $previousServerRoot 'desktop_release'))
    }
    & $payloadPython @receiverPayloadArguments
    if ($LASTEXITCODE -ne 0) { throw '教室端文件更新计划或 MSDelta 验证失败，未生成本次发布包。' }
    & $payloadPython @desktopPayloadArguments
    if ($LASTEXITCODE -ne 0) { throw '教师端文件更新计划或 MSDelta 验证失败，未生成本次发布包。' }
    if ($signUpdates) {
        foreach ($kind in @('receiver_release', 'desktop_release')) {
            $updateDirectory = Join-Path $serverRoot $kind
            Invoke-ReleaseSigning -SignerArguments @('sign', (Join-Path $updateDirectory 'update-plan.json'), (Join-Path $updateDirectory 'update-plan.sig'))
        }
        foreach ($name in @('update-plan.json', 'update-plan.sig')) {
            Copy-Item -LiteralPath (Join-Path $serverRoot "receiver_release\$name") -Destination (Join-Path $windowsRoot '教室端\Resources')
        }
    }
    $clientDownloads = Join-Path $stage 'client-downloads'
    $archiveArguments = @((Join-Path $PSScriptRoot 'create-client-archives.py'), $serverRoot, $clientDownloads)
    if ($signUpdates) { $archiveArguments += '--write-manifest' }
    & $payloadPython @archiveArguments
    if ($LASTEXITCODE -ne 0) { throw '完整离线包校验失败。' }
    if ($signUpdates) {
        $schoolManifest = Join-Path $serverRoot 'receiver_release\ICeClass-school-downloads.json'
        $schoolSignature = Join-Path $serverRoot 'receiver_release\ICeClass-school-downloads.sig'
        Invoke-ReleaseSigning -SignerArguments @('sign', $schoolManifest, $schoolSignature)
    }
    foreach ($name in @('README.md', 'LICENSE')) {
        Copy-Item -LiteralPath (Join-Path $projectRoot $name) -Destination $serverRoot -Recurse
    }
    $windowsZip = Join-Path $releaseRoot "ICeClass-$version-windows-x64.zip"
    $serverZip = Join-Path $releaseRoot "ICeClass-$version-server.zip"
    Compress-Archive -LiteralPath $windowsRoot -DestinationPath $windowsZip -Force
    Compress-Archive -LiteralPath $serverRoot -DestinationPath $serverZip -Force
    $archivePaths = @($windowsZip, $serverZip)
    foreach ($kind in @('classroom-offline', 'teacher-offline')) {
        $releaseKind = if ($kind.StartsWith('teacher')) { $kind.Replace('teacher', 'desktop-windows-x64') } else { $kind }
        $archive = Join-Path $releaseRoot "ICeClass-$version-$releaseKind.zip"
        Copy-Item -LiteralPath (Join-Path $clientDownloads "ICeClass-$kind.zip") -Destination $archive -Force
        $archivePaths += $archive
    }
    if ($signUpdates) {
        $archiveEntries = foreach ($archive in $archivePaths) {
            [ordered]@{ name = Split-Path -Leaf $archive; size = (Get-Item -LiteralPath $archive).Length; sha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant() }
        }
        $archiveManifest = Join-Path $releaseRoot "ICeClass-$version-archives.json"
        $archiveSignature = Join-Path $releaseRoot "ICeClass-$version-archives.sig"
        if (Test-Path -LiteralPath $archiveSignature) { Remove-Item -LiteralPath $archiveSignature -ErrorAction Stop }
        $manifestJson = [ordered]@{ schema = 1; purpose = 'iceclass-install-archives'; version = $version; files = @($archiveEntries) } | ConvertTo-Json -Depth 5
        [IO.File]::WriteAllText($archiveManifest, $manifestJson, (New-Object Text.UTF8Encoding($false)))
        Invoke-ReleaseSigning -SignerArguments @('sign', $archiveManifest, $archiveSignature)
    }
    Write-Host 'ICeClass 班伴发布包已生成：' -ForegroundColor Green
    Write-Host $windowsZip
    Write-Host $serverZip
    Write-Host '教室端和教师端完整包已生成。'
} finally {
    $resolvedStage = [IO.Path]::GetFullPath($stage)
    $resolvedReleaseRoot = [IO.Path]::GetFullPath($releaseRoot).TrimEnd('\') + '\'
    if ($KeepStage) {
        Write-Host "Staging retained for local verification: $resolvedStage"
    } elseif ($resolvedStage.StartsWith($resolvedReleaseRoot, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $resolvedStage)) {
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}
