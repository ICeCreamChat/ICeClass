param([string]$InstallDirectory = '', [switch]$NoLaunch, [switch]$ValidateOnly, [switch]$RequirePreviewBinding)
$ErrorActionPreference = 'Stop'
$classroomSource = Join-Path $PSScriptRoot 'ICeClass.exe'
$classroomManifestPath = Join-Path $PSScriptRoot 'program-manifest.json'
if (-not (Test-Path -LiteralPath $classroomSource -PathType Leaf) -or -not (Test-Path -LiteralPath $classroomManifestPath -PathType Leaf)) {
    throw '请先完整解压教室端安装包，再运行“安装或升级”。'
}
function Assert-ClassroomPath([string]$Path) {
    for ($ancestor = [IO.Path]::GetFullPath($Path); $ancestor; $ancestor = Split-Path -Parent $ancestor) {
        $item = Get-Item -LiteralPath $ancestor -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw '教室端安装文件和目录不能使用链接或目录联接。'
        }
    }
}
function Test-ClassroomPayload([string]$Path, $Metadata) {
    (Test-Path -LiteralPath $Path -PathType Leaf) -and
        (Get-Item -LiteralPath $Path).Length -eq $Metadata.size -and
        (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ieq $Metadata.sha256
}
function Assert-ClassroomMetadata($Actual, $Expected) {
    if (!$Actual -or !$Expected -or $Actual.size -ne $Expected.size -or $Actual.sha256 -ine $Expected.sha256) {
        throw '安装文件与签名发布清单不一致。请重新下载并完整解压安装包。'
    }
}
Assert-ClassroomPath $classroomManifestPath
Assert-ClassroomPath $classroomSource
$classroomManifest = Get-Content -LiteralPath $classroomManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$classroomPackage = Get-Item -LiteralPath $classroomSource
if (-not (Test-ClassroomPayload $classroomSource $classroomManifest)) {
    throw '安装文件校验失败，请重新解压或下载完整安装包。'
}

$resources = @()
$catalog = $null
if ($classroomManifest.offlineVoice -eq $true -or (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'update-plan.json')) -or
    (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'update-plan.sig'))) {
    $mode = if ($classroomManifest.offlineVoice -eq $true) { 'offline' } else { 'light' }
    $catalogJson = & $classroomSource '--classroom-install-catalog' $PSScriptRoot $mode | Out-String
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($catalogJson)) { throw '无法核验教室端安装资源清单。' }
    $catalog = $catalogJson | ConvertFrom-Json
    if ($catalog.program) {
        Assert-ClassroomMetadata $classroomManifest $catalog.program
        if ($catalog.videoBooth -or $classroomManifest.videoBooth) {
            Assert-ClassroomMetadata $classroomManifest.videoBooth $catalog.videoBooth
        }
        if ($classroomManifest.webView2 -or ($mode -eq 'offline' -and $catalog.webView2)) {
            Assert-ClassroomMetadata $classroomManifest.webView2 $catalog.webView2
        }
    }
    $resources = @($catalog.voice)
}
if ($classroomManifest.videoBooth) {
    $resources += [pscustomobject]@{ path = 'VoiceResources/VideoBooth.zip'; size = $classroomManifest.videoBooth.size; sha256 = $classroomManifest.videoBooth.sha256 }
}
foreach ($resource in $resources) {
    $source = Join-Path $PSScriptRoot $resource.path
    Assert-ClassroomPath $source
    if (-not (Test-ClassroomPayload $source $resource)) { throw "安装资源未通过完整性检查：$($resource.path)" }
}
$cab = $null
if ($classroomManifest.webView2) {
    $cab = Join-Path $PSScriptRoot 'WebView2-x64.cab'
    Assert-ClassroomPath $cab
    if (-not (Test-ClassroomPayload $cab $classroomManifest.webView2)) { throw '白板网页组件未通过完整性检查。' }
}
if ($ValidateOnly) { return }

# Prefer the existing installation so legacy bindings beside the EXE stay in place.
if ($RequirePreviewBinding -and -not $InstallDirectory) {
    throw '预览安装需要指定安装目录。'
}
if (-not $InstallDirectory) {
    $classroomLink = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'ICeClass 班伴 教室端.lnk'
    if (Test-Path -LiteralPath $classroomLink) {
        $classroomShell = New-Object -ComObject WScript.Shell
        try {
            $classroomShortcut = $classroomShell.CreateShortcut($classroomLink)
            $classroomExisting = $classroomShortcut.TargetPath
            if ($classroomExisting -and [IO.Path]::GetFileName($classroomExisting) -ieq 'ICeClass.exe' -and (Test-Path -LiteralPath $classroomExisting)) {
                $InstallDirectory = Split-Path -Parent $classroomExisting
            }
        } finally {
            if ($classroomShortcut) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($classroomShortcut) }
            [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($classroomShell)
        }
    }
    if (-not $InstallDirectory) {
        $classroomRun = (Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name ICeClass -ErrorAction SilentlyContinue).ICeClass
        if ($classroomRun -match '^"([^"]+\\ICeClass\.exe)"(?:\s|$)' -and (Test-Path -LiteralPath $Matches[1])) {
            $InstallDirectory = Split-Path -Parent $Matches[1]
        }
    }
    if (-not $InstallDirectory) { $InstallDirectory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\ICeClass' }
}
$classroomInstall = [IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
if ($classroomInstall -eq [IO.Path]::GetPathRoot($classroomInstall).TrimEnd('\')) { throw '请选择应用文件夹，不能直接安装到磁盘根目录。' }
$classroomTarget = Join-Path $classroomInstall 'ICeClass.exe'
$classroomUpdates = Join-Path $classroomInstall '.updates'
$classroomLockPath = Join-Path $classroomUpdates '.classroom-install.lock'
Assert-ClassroomPath $classroomLockPath
$installId = [Guid]::NewGuid().ToString('N')
$classroomMarker = Join-Path $classroomUpdates ('installed-' + $installId + '.ok')
$classroomProcess = $null
$classroomBoothTransaction = $false
$classroomBoothScope = if ($RequirePreviewBinding) { 'preview' } else { 'profile' }
$classroomDefaultSource = Join-Path $PSScriptRoot 'cloud-url.txt'
$classroomDefaultTarget = Join-Path $classroomInstall 'cloud-url.txt'
$classroomDefaultInstalled = $false
$classroomFiles = $resources + [pscustomobject]@{ path = 'ICeClass.exe'; size = $classroomManifest.size; sha256 = $classroomManifest.sha256 }
$classroomStaged = [Collections.Generic.List[object]]::new()
New-Item -ItemType Directory -Force -Path $classroomUpdates | Out-Null
$classroomLock = [IO.File]::Open($classroomLockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $classroomSession = (Get-Process -Id $PID).SessionId
    $classroomRunning = Get-Process -Name ICeClass -ErrorAction SilentlyContinue | Where-Object {
        $_.SessionId -eq $classroomSession -and (-not $RequirePreviewBinding -or -not $_.Path -or $_.Path -ieq $classroomTarget)
    }
    if ($classroomRunning) { throw '请先在教室端托盘菜单点击“退出”，再运行安装或升级。绑定、课表和设置会保留。' }
    Assert-ClassroomPath $classroomTarget
    if ((Test-Path -LiteralPath $classroomTarget -PathType Leaf) -and [version](Get-Item -LiteralPath $classroomTarget).VersionInfo.FileVersion -gt [version]$classroomPackage.VersionInfo.FileVersion) {
        throw '本机已安装更新的版本，本安装包不会将它降级。'
    }
    foreach ($file in $classroomFiles) {
        $source = Join-Path $PSScriptRoot $file.path
        $target = [IO.Path]::GetFullPath((Join-Path $classroomInstall $file.path))
        Assert-ClassroomPath $target
        if (Test-Path -LiteralPath $target -PathType Container) { throw "安装文件位置已有同名目录：$($file.path)" }
        if (Test-ClassroomPayload $target $file) { continue }
        $stage = $target + '.' + $installId + '.tmp'
        $backup = if ($NoLaunch -and $file.path -eq 'ICeClass.exe') { $target + '.previous' } else { $target + '.' + $installId + '.previous' }
        Assert-ClassroomPath $backup
        $classroomStaged.Add([pscustomobject]@{ Target = $target; Stage = $stage; Backup = $backup; Replaced = $false; HadPrevious = (Test-Path -LiteralPath $target -PathType Leaf) })
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        [IO.File]::Copy($source, $stage)
        if (-not (Test-ClassroomPayload $stage $file)) { throw "复制安装文件后校验失败：$($file.path)" }
    }
    if ($cab) {
        Write-Host '正在校验并准备教室端自带的白板网页组件…'
        & $classroomSource '--install-classroom-webview2' $classroomInstall $cab | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw '无法准备白板网页组件。请完整解压教室端安装包，检查磁盘空间与程序目录写入权限后重试。'
        }
    }
    foreach ($item in $classroomStaged) {
        if ($item.HadPrevious) { [IO.File]::Replace($item.Stage, $item.Target, $item.Backup) }
        else { [IO.File]::Move($item.Stage, $item.Target) }
        $item.Replaced = $true
    }
    # Seed the package endpoint without overwriting an existing installation's defaults.
    if ((Test-Path -LiteralPath $classroomDefaultSource -PathType Leaf) -and -not (Test-Path -LiteralPath $classroomDefaultTarget)) {
        [IO.File]::Copy($classroomDefaultSource, $classroomDefaultTarget)
        $classroomDefaultInstalled = $true
    }
    if ($classroomManifest.videoBooth) {
        Write-Host '正在校验并准备随包的视频展台…'
        $classroomBoothTransaction = $true
        & $classroomSource '--install-classroom-booth' 'prepare' $classroomInstall $installId $classroomBoothScope | Out-Null
        if ($LASTEXITCODE -ne 0) { throw '无法准备视频展台。请完整解压安装包，检查磁盘空间后重试。' }
    }
    if (-not $NoLaunch) {
        $classroomProcess = Start-Process -FilePath $classroomTarget -ArgumentList ('--update-marker="' + $classroomMarker + '"') -WorkingDirectory $classroomInstall -WindowStyle Hidden -PassThru
        $classroomStarted = $false
        for ($classroomAttempt = 0; $classroomAttempt -lt 120; $classroomAttempt++) {
            if (Test-Path -LiteralPath $classroomMarker) { $classroomStarted = $true; break }
            $classroomProcess.Refresh()
            if ($classroomProcess.HasExited) { break }
            Start-Sleep -Milliseconds 500
        }
        if (-not $classroomStarted) { throw '新版未能确认启动，已尝试恢复原程序。请查看本机日志后重试。' }
        if ($classroomBoothTransaction) {
            & $classroomSource '--install-classroom-booth' 'commit' $classroomInstall $installId $classroomBoothScope | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Warning '展台已就绪，本次安装的回退文件已保留。' }
        }
    }
} catch {
    if ($classroomProcess) {
        $classroomProcess.Refresh()
        if (-not $classroomProcess.HasExited) { Stop-Process -Id $classroomProcess.Id -Force -ErrorAction SilentlyContinue }
        [void]$classroomProcess.WaitForExit(5000)
    }
    if ($classroomBoothTransaction) {
        & $classroomSource '--install-classroom-booth' 'rollback' $classroomInstall $installId $classroomBoothScope | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning '无法恢复原展台安装。回退文件已保留。' }
    }
    if ($classroomDefaultInstalled) { Remove-Item -LiteralPath $classroomDefaultTarget -Force -ErrorAction SilentlyContinue }
    $classroomStaged.Reverse()
    foreach ($item in $classroomStaged) {
        if (-not $item.Replaced) { continue }
        try {
            if ($item.HadPrevious) { [IO.File]::Replace($item.Backup, $item.Target, [NullString]::Value) }
            else { Remove-Item -LiteralPath $item.Target -ErrorAction Stop }
        } catch { Write-Warning "无法回退安装文件：$($item.Target)。$($_.Exception.Message)" }
    }
    throw
} finally {
    foreach ($item in $classroomStaged) { Remove-Item -LiteralPath $item.Stage -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $classroomMarker -ErrorAction SilentlyContinue
    $classroomLock.Dispose()
}
if (-not $NoLaunch) {
    foreach ($item in $classroomStaged) {
        if ($item.HadPrevious) { Remove-Item -LiteralPath $item.Backup -ErrorAction SilentlyContinue }
    }
}
Write-Host ('教室端 ' + $classroomManifest.version + ' 已安装到：' + $classroomInstall)
Write-Host '原有班级绑定、课表、登录与语音设置已保留。'
if ($NoLaunch -and ($classroomStaged | Where-Object { $_.Target -eq $classroomTarget -and $_.HadPrevious })) {
    Write-Host '尚未启动验证；旧程序保留为 ICeClass.exe.previous。'
}
