param([switch]$NoLaunch)
$ErrorActionPreference = 'Stop'
$desktopSource = Join-Path $PSScriptRoot 'ICeClass.Desktop.exe'
if (-not (Test-Path -LiteralPath $desktopSource)) { throw '请将安装脚本和 ICeClass.Desktop.exe 放在同一个文件夹。' }
$desktopInstall = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\ICeClassDesktop'
$desktopTarget = Join-Path $desktopInstall 'ICeClass.Desktop.exe'
. (Join-Path $PSScriptRoot 'install-voice-resources.ps1')
Install-VoiceResources -PackageDirectory $PSScriptRoot -InstallDirectory $desktopInstall -ValidateOnly
$desktopRunning = Get-CimInstance Win32_Process -Filter "Name='ICeClass.Desktop.exe'" | Where-Object { $_.ExecutablePath -eq $desktopTarget }
if ($desktopRunning) { throw '请先从系统托盘退出 ICeClass 班伴 · 教师端，再运行安装。' }
New-Item -ItemType Directory -Force -Path $desktopInstall | Out-Null
if ([IO.Path]::GetFullPath($desktopSource) -ne [IO.Path]::GetFullPath($desktopTarget)) { Copy-Item -LiteralPath $desktopSource -Destination $desktopTarget -Force }
Install-VoiceResources -PackageDirectory $PSScriptRoot -InstallDirectory $desktopInstall
$desktopShell = New-Object -ComObject WScript.Shell
foreach ($desktopShortcutFolder in @([Environment]::GetFolderPath('DesktopDirectory'), (Join-Path ([Environment]::GetFolderPath('Programs')) 'ICeClass'))) {
    New-Item -ItemType Directory -Force -Path $desktopShortcutFolder | Out-Null
    foreach ($desktopPreviousName in @('班伴工作台.lnk', '班伴教师端.lnk')) {
        $desktopPreviousLink = Join-Path $desktopShortcutFolder $desktopPreviousName
        if (Test-Path -LiteralPath $desktopPreviousLink) {
            $desktopPreviousShortcut = $desktopShell.CreateShortcut($desktopPreviousLink)
            if ($desktopPreviousShortcut.TargetPath -eq $desktopTarget) { Remove-Item -LiteralPath $desktopPreviousLink -Force }
            [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($desktopPreviousShortcut)
        }
    }
    $desktopShortcut = $desktopShell.CreateShortcut((Join-Path $desktopShortcutFolder 'ICeClass 班伴 教师端.lnk'))
    if ($desktopShortcut.TargetPath -and [IO.Path]::GetFileName($desktopShortcut.TargetPath) -ne 'ICeClass.Desktop.exe') { continue }
    $desktopShortcut.TargetPath = $desktopTarget
    $desktopShortcut.WorkingDirectory = $desktopInstall
    $desktopShortcut.IconLocation = $desktopTarget + ',0'
    $desktopShortcut.Description = 'ICeClass 班伴 · 教师与管理员工作台'
    $desktopShortcut.Save()
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($desktopShortcut)
}
[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($desktopShell)
& $desktopTarget '--register-maintenance' | Out-Null
if ($LASTEXITCODE -ne 0) { throw '教师端已复制，但未能登记重置与卸载工具。请检查程序目录权限。' }
Write-Host 'ICeClass 班伴 · 教师端安装完成，桌面图标已创建。'
if (-not $NoLaunch) { Start-Process -FilePath $desktopTarget -WindowStyle Hidden }
