#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Classroom', 'Desktop', 'Cleanup')]
    [string]$Action
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$pathComparison = [StringComparison]::OrdinalIgnoreCase

function Assert-NoReparsePoint($Item) {
    if ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "路径包含链接或目录联接，已停止：$($Item.FullName)"
    }
}

function Get-PlainItem([string]$Path) {
    # Check parents from the drive down before inspecting the requested item.
    $parent = [IO.Path]::GetDirectoryName($Path)
    if ($parent) {
        $parentItem = Get-PlainItem $parent
        if ($null -eq $parentItem) { return }
        if (-not $parentItem.PSIsContainer) { throw "需要目录：$parent" }
    }
    try {
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    } catch [System.Management.Automation.ItemNotFoundException] {
        return
    }
    if ($null -eq $item) { return }
    Assert-NoReparsePoint $item
    $item
}

function Initialize-Directory([string]$Path) {
    $item = Get-PlainItem $Path
    if ($null -eq $item) {
        [void][IO.Directory]::CreateDirectory($Path)
        $item = Get-PlainItem $Path
    }
    if ($null -eq $item -or -not $item.PSIsContainer) { throw "需要目录：$Path" }
}

function Get-RequiredFile([string]$Path) {
    $file = Get-PlainItem $Path
    if ($null -eq $file -or $file.PSIsContainer) { throw "找不到所需文件：$Path" }
    $file
}

function Read-PortableLine([string]$Path) {
    $file = Get-RequiredFile $Path
    if ($file.Length -gt 32768) { throw "文件内容过长：$Path" }
    $line = $utf8.GetString([IO.File]::ReadAllBytes($file.FullName)).TrimStart([char]0xfeff).Trim()
    if (-not $line -or $line -match '[\x00-\x1f"]') { throw "需要一行有效的 UTF-8 内容：$Path" }
    $line
}

function Test-OwnedRuntime {
    $directory = Get-PlainItem $runRoot
    if ($null -eq $directory) { return $false }
    if (-not $directory.PSIsContainer) { throw "运行路径已被占用：$runRoot" }
    $marker = Get-RequiredFile $ownerPath
    if ($marker.Length -ne $ownerBytes.Length -or -not [string]::Equals(
        $utf8.GetString([IO.File]::ReadAllBytes($marker.FullName)), $ownerText, [StringComparison]::Ordinal)) {
        throw "运行目录的归属与此便携包不符：$runRoot"
    }
    $true
}

function Write-OwnerMarker {
    $marker = [IO.File]::Open($ownerPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $marker.Write($ownerBytes, 0, $ownerBytes.Length)
        $marker.Flush($true)
    } finally {
        $marker.Dispose()
    }
}

function Assert-PlainTree([string]$Directory) {
    foreach ($item in Get-ChildItem -LiteralPath $Directory -Force) {
        Assert-NoReparsePoint $item
        if ($item.PSIsContainer) { Assert-PlainTree $item.FullName }
    }
}

function Get-WebViewFolder {
    $folder = Read-PortableLine $webViewMarker
    if ($folder -notmatch '^[A-Za-z]:\\' -or $folder.Substring(2).Contains(':')) {
        throw '预检返回的 WebView2 路径不是本机绝对路径。'
    }
    $folder = [IO.Path]::GetFullPath($folder).TrimEnd('\')
    if (-not $folder.StartsWith($runtimePrefix, $pathComparison)) {
        throw '预检返回的 WebView2 路径超出便携运行目录。'
    }
    [void](Get-RequiredFile ([IO.Path]::Combine($folder, 'msedgewebview2.exe')))
    $folder
}

function Get-DesktopServer {
    $endpoint = Read-PortableLine ([IO.Path]::Combine($appRoot, 'Classroom', 'cloud-url.txt'))
    $uri = $null
    if ($endpoint -match '[\s\\?#]' -or -not [Uri]::TryCreate($endpoint, [UriKind]::Absolute, [ref]$uri) -or
        ($uri.Scheme -ne 'https' -and ($uri.Scheme -ne 'http' -or -not $uri.IsLoopback)) -or
        $uri.UserInfo -or -not $uri.Host -or $uri.AbsolutePath -ne '/') {
        throw 'cloud-url.txt 应为学校平台的 HTTPS 地址，或演练用的本机 HTTP 地址。'
    }
    $endpoint
}

function Invoke-PortableChild(
    [string]$Executable, [string]$Arguments, [string]$Description, [int]$TimeoutSeconds = 0, [string]$BrowserFolder
) {
    $program = Get-RequiredFile $Executable
    $bundle = [IO.Path]::Combine($runRoot, 'Bundle')
    $temp = [IO.Path]::Combine($runRoot, 'Temp')
    Initialize-Directory $bundle
    Initialize-Directory $temp

    $start = [Diagnostics.ProcessStartInfo]::new($program.FullName, $Arguments)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $TimeoutSeconds -gt 0
    $start.WorkingDirectory = $program.DirectoryName
    $start.EnvironmentVariables['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = $bundle
    $start.EnvironmentVariables['ICECLASS_PORTABLE_ROOT'] = $runRoot
    $start.EnvironmentVariables['TEMP'] = $temp
    $start.EnvironmentVariables['TMP'] = $temp
    foreach ($name in @($start.EnvironmentVariables.Keys)) {
        if ($name.StartsWith('WEBVIEW2_', $pathComparison)) { $start.EnvironmentVariables.Remove($name) }
    }
    if ($BrowserFolder) { $start.EnvironmentVariables['WEBVIEW2_BROWSER_EXECUTABLE_FOLDER'] = $BrowserFolder }

    $child = [Diagnostics.Process]::Start($start)
    if ($null -eq $child) { throw "$Description 未能启动。" }
    try {
        if ($TimeoutSeconds -gt 0) {
            if (-not $child.WaitForExit($TimeoutSeconds * 1000)) { throw "$Description 等待超时。" }
            return $child.ExitCode
        }
    } finally {
        $child.Dispose()
    }
}

function Get-PortableProcesses {
    $processes = Get-CimInstance -ClassName Win32_Process -Property Name, ProcessId, ExecutablePath, CommandLine
    foreach ($process in $processes) {
        $image = [string]$process.ExecutablePath
        $verified = $image.Length -gt 0
        if (-not $verified -and $process.Name -in 'ICeClass.exe', 'ICeClass.Desktop.exe', 'ICeClass.VideoBooth.exe', 'msedgewebview2.exe') {
            # An inaccessible image may still be a blocker. A command line alone never authorizes an exit.
            $image = [regex]::Match([string]$process.CommandLine, '^\s*("[^"]+"|\S+)').Groups[1].Value.Trim('"')
        }
        if ($image.StartsWith($runtimePrefix, $pathComparison)) {
            # Includes the VideoBooth and private WebView2 executables. Only wait for these processes.
            [pscustomobject]@{ Role = 'Related'; Instance = $process }
            continue
        }
        if ($image.Equals($classroomExe, $pathComparison)) {
            $role = 'Classroom'
            $scopeFlag = '--portable'
            $scopePath = $runRoot
        } elseif ($image.Equals($desktopExe, $pathComparison)) {
            $role = 'Desktop'
            $scopeFlag = '--data-dir'
            $scopePath = $desktopRoot
        } else {
            continue
        }
        # The launcher and client restarts quote whole arguments. The scope paths cannot contain quotes.
        $arguments = @([regex]::Matches([string]$process.CommandLine, '"[^"]*"|[^"\s]+') |
            ForEach-Object { $_.Value.Trim('"') } | Select-Object -Skip 1)
        $scopeIndex = [Array]::IndexOf($arguments, $scopeFlag)
        if ($scopeIndex -lt 0 -or $scopeIndex + 1 -ge $arguments.Count -or -not
            $arguments[$scopeIndex + 1].Equals($scopePath, $pathComparison)) {
            if ($arguments.Count -eq 0 -or ($role -eq 'Classroom' -and $arguments -ccontains '--banban-computer-worker')) {
                [pscustomobject]@{ Role = 'Related'; Instance = $process }
            }
            continue
        }
        if (-not $verified) { $role = 'Related' }
        elseif ($arguments -ccontains '--portable-exit' -or $arguments -ccontains '--portable-prepare' -or
            $arguments -ccontains '--portable-cleanup') { $role = 'Helper' }
        [pscustomobject]@{ Role = $role; Instance = $process }
    }
}

function Wait-ForPortableExit {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $remaining = @(Get-PortableProcesses)
        if ($remaining.Count -eq 0) { return }
        Start-Sleep -Milliseconds 400
    } while ($timer.Elapsed.TotalSeconds -lt 30)
    $names = ($remaining | ForEach-Object { "$($_.Instance.Name) ($($_.Instance.ProcessId))" }) -join '，'
    throw "便携程序尚未退出：$names。请从便携窗口或托盘退出后重试。"
}

function Request-PortableExit([string]$Role, [string]$Executable, [string]$Arguments) {
    $running = @(Get-PortableProcesses | Where-Object Role -eq $Role)
    if ($running.Count -eq 0) { return }
    $target = $running[0].Instance
    try {
        $owner = Invoke-CimMethod -InputObject $target -MethodName GetOwnerSid
        if ($owner.ReturnValue -ne 0 -or $owner.Sid -cne $userSid) { throw '无法确认便携进程属于当前用户。' }
    } catch {
        # A manual tray exit may finish between the snapshot and the ownership check.
        if (-not (Get-PortableProcesses | Where-Object { $_.Instance.ProcessId -eq $target.ProcessId })) { return }
        throw
    }
    $result = Invoke-PortableChild $Executable $Arguments "$Role 退出请求" 15
    if ($result -notin 0, 3) { throw "$Role 退出请求失败（退出码 $result）。" }
}

function Test-ConfirmedCardQuizRecord($JournalFile, $SyncFile, $ReceiptFile) {
    if ($null -eq $ReceiptFile) { return $false }
    try {
        $journal = Get-Content -LiteralPath $JournalFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        $session = $journal.session
        $sequence = $session.seq
        $ended = $session.endedAt
        if ($session.schema -ne 1 -or $session.id -ine $JournalFile.BaseName -or
            ($sequence -isnot [int] -and $sequence -isnot [long]) -or $sequence -lt 1 -or $sequence -gt 100000 -or
            ($ended -isnot [int] -and $ended -isnot [long]) -or $ended -le 0 -or
            $journal.events -isnot [array] -or $journal.events.Count -ne $sequence -or
            $journal.receipts -isnot [pscustomobject] -or @($journal.receipts.PSObject.Properties).Count -ne $sequence) {
            return $false
        }
        $lastEvent = $journal.events[-1]
        if ($lastEvent.action -cne 'end_session' -or $lastEvent.seq -ne $sequence -or $lastEvent.at -ne $ended) {
            return $false
        }
        $progress = $journal
        if ($null -ne $SyncFile) {
            # CardQuizStore uses a separate progress checkpoint in preference to inline sync fields.
            $progress = Get-Content -LiteralPath $SyncFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        }
        $review = $progress.PSObject.Properties['reviewError']
        if ($null -ne $review -and $null -ne $review.Value -and
            ($review.Value -isnot [string] -or $review.Value.Length -gt 0)) { return $false }
        $synced = $progress.syncedSeq
        $receipt = (Get-Content -LiteralPath $ReceiptFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json).seq
        ($synced -is [int] -or $synced -is [long]) -and $synced -eq $sequence -and
            ($receipt -is [int] -or $receipt -is [long]) -and $receipt -eq $sequence
    } catch {
        # Unreadable or unfamiliar records are exported as-is for recovery.
        $false
    }
}

function Get-ExportFiles {
    foreach ($relative in 'logs\receiver.log', 'logs\receiver.log.1', 'Desktop\desktop.log') {
        $file = Get-PlainItem ([IO.Path]::Combine($runRoot, $relative))
        if ($null -eq $file) { continue }
        if ($file.PSIsContainer) { throw "日志路径不是文件：$($file.FullName)" }
        $file
    }
    $quiz = Get-PlainItem ([IO.Path]::Combine($runRoot, 'CardQuiz'))
    if ($null -eq $quiz) { return }
    if (-not $quiz.PSIsContainer) { throw "纸卡记录路径不是目录：$($quiz.FullName)" }
    foreach ($binding in Get-ChildItem -LiteralPath $quiz.FullName -Directory -Force) {
        if ($binding.Name -notmatch '\A[0-9a-f]{24}\z') { continue }
        $sessions = Get-PlainItem ([IO.Path]::Combine($binding.FullName, 'sessions'))
        if ($null -eq $sessions) { continue }
        if (-not $sessions.PSIsContainer) { throw "纸卡记录路径不是目录：$($sessions.FullName)" }
        foreach ($file in Get-ChildItem -LiteralPath $sessions.FullName -File -Force) {
            $id = [Guid]::Empty
            if ($file.Extension -ine '.json' -or -not [Guid]::TryParseExact($file.BaseName, 'D', [ref]$id)) { continue }
            Assert-NoReparsePoint $file
            $sync = Get-PlainItem ([IO.Path]::Combine($binding.FullName, 'cache', "sync-$($file.Name)"))
            $receipt = Get-PlainItem ([IO.Path]::Combine($binding.FullName, 'cache', "receipt-$($file.Name)"))
            foreach ($checkpoint in @($sync, $receipt)) {
                if ($null -ne $checkpoint -and $checkpoint.PSIsContainer) { throw "纸卡同步记录不是文件：$($checkpoint.FullName)" }
            }
            if (-not (Test-ConfirmedCardQuizRecord $file $sync $receipt)) {
                $file
                if ($null -ne $sync) { $sync }
                if ($null -ne $receipt) { $receipt }
            }
        }
    }
}

function Export-PortableData {
    $exports = [IO.Path]::Combine($packageRoot, 'PortableData')
    $computer = [Environment]::MachineName -replace '[^\p{L}\p{Nd}_-]', '_'
    $stamp = [DateTime]::UtcNow.ToString("yyyyMMdd-HHmmss'Z'", [Globalization.CultureInfo]::InvariantCulture)
    $exportBase = [IO.Path]::Combine($exports, "$computer-$stamp")
    try {
        $destination = $exportBase
        $suffix = 1
        while ((Get-PlainItem $destination) -or (Get-PlainItem ($destination + '.partial'))) {
            $destination = "$exportBase-$suffix"
            $suffix++
        }
        $partial = $destination + '.partial'
        Initialize-Directory $partial
        foreach ($file in Get-ExportFiles) {
            $relative = $file.FullName.Substring($runtimePrefix.Length)
            if ($relative -ieq 'Desktop\desktop.log') { $relative = 'logs\desktop.log' }
            $target = [IO.Path]::Combine($partial, $relative)
            Initialize-Directory ([IO.Path]::GetDirectoryName($target))
            $inputFile = [IO.File]::OpenRead((Get-RequiredFile $file.FullName).FullName)
            try {
                $outputFile = [IO.File]::Open($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                try {
                    $inputFile.CopyTo($outputFile)
                    $outputFile.Flush($true)
                } finally {
                    $outputFile.Dispose()
                }
            } finally {
                $inputFile.Dispose()
            }
        }
        [IO.Directory]::Move($partial, $destination)
    } catch {
        throw "导出失败。请检查 U 盘的写入权限和剩余空间，然后重试。$($_.Exception.Message)"
    }
    Write-Host "日志和纸卡记录导出目录：$destination"
}

function Remove-PlainContents([string]$Directory) {
    foreach ($entry in Get-ChildItem -LiteralPath $Directory -Force) {
        if ($entry.FullName.Equals($ownerPath, $pathComparison)) { continue }
        $item = Get-PlainItem $entry.FullName
        if ($null -eq $item) { continue }
        if ($item.PSIsContainer) {
            Remove-PlainContents $item.FullName
            if (Get-ChildItem -LiteralPath $item.FullName -Force | Select-Object -First 1) {
                throw "清理时目录内容发生变化：$($item.FullName)"
            }
        }
        Remove-Item -LiteralPath $item.FullName -ErrorAction Stop
    }
}

function Clear-PortableRuntime {
    Write-Host '正在等待便携程序保存并退出，请保留 U 盘。'
    Request-PortableExit 'Classroom' $classroomExe ('--portable "{0}" --portable-exit' -f $runRoot)
    Request-PortableExit 'Desktop' $desktopExe ('--portable-exit --data-dir "{0}"' -f $desktopRoot)
    Wait-ForPortableExit
    if (-not (Test-OwnedRuntime)) { throw '便携运行目录在清理期间发生变化。' }
    Assert-PlainTree $runRoot
    Export-PortableData

    if (@(Get-PortableProcesses).Count -ne 0) { throw '便携程序仍在运行，请退出后重试。' }
    $result = Invoke-PortableChild $classroomExe ('--portable "{0}" --portable-cleanup' -f $runRoot) '展台环境清理' 60
    if ($result -ne 0) { throw "展台环境清理失败（退出码 $result）。" }
    Wait-ForPortableExit
    if (-not (Test-OwnedRuntime)) { throw '便携运行目录在清理期间发生变化。' }
    Assert-PlainTree $runRoot
    Remove-PlainContents $runRoot
    if (-not (Test-OwnedRuntime)) { throw '便携运行目录在清理期间发生变化。' }
    if (Get-ChildItem -LiteralPath $runRoot -Force | Where-Object { $_.FullName -ine $ownerPath } | Select-Object -First 1) {
        throw '清理时运行目录内容发生变化。'
    }
    Remove-Item -LiteralPath $ownerPath -ErrorAction Stop
    try {
        Remove-Item -LiteralPath $runRoot -ErrorAction Stop
    } catch {
        if ((Get-PlainItem $runRoot) -and -not (Get-ChildItem -LiteralPath $runRoot -Force | Select-Object -First 1)) {
            Write-OwnerMarker
        }
        throw
    }
    if (Get-PlainItem $runRoot) { throw "本机运行目录仍存在：$runRoot" }
    Write-Host '本机便携运行目录已清理。关闭窗口后可安全弹出 U 盘。'
}

function Start-PortableApplication {
    $running = @(Get-PortableProcesses)
    $roles = @($running | ForEach-Object Role)
    if ($roles -contains $Action) {
        Write-Host '此便携程序已在运行，请切换到现有窗口。'
        return
    }
    $active = $roles -contains 'Classroom' -or $roles -contains 'Desktop'
    if ($roles -contains 'Helper' -or ($running.Count -gt 0 -and -not $active)) {
        throw '仍有便携后台进程在工作，请稍后重试。'
    }
    Assert-PlainTree $runRoot
    if ($Action -eq 'Desktop') { $endpoint = Get-DesktopServer }
    if (-not $active) {
        $oldMarker = Get-PlainItem $webViewMarker
        if ($null -ne $oldMarker) {
            if ($oldMarker.PSIsContainer) { throw 'WebView2 路径标记应为文件。' }
            Remove-Item -LiteralPath $webViewMarker -ErrorAction Stop
        }
        Write-Host '正在检查离线语音、WebView2 和视频展台。首次启动可能需要几分钟。'
        $result = Invoke-PortableChild $classroomExe ('--portable "{0}" --portable-prepare' -f $runRoot) '公开课预检' 600
        if ($result -ne 0) { throw "公开课预检失败（退出码 $result）。详情见本机运行目录下的 logs\receiver.log。" }
    }
    $browser = Get-WebViewFolder
    if ($Action -eq 'Classroom') {
        Invoke-PortableChild $classroomExe ('--portable "{0}"' -f $runRoot) '教室端' -BrowserFolder $browser
        Write-Host '离线语音、固定版 WebView2 和签名视频展台均已通过检查。教室端正在打开。'
        Write-Host '首次使用请联网输入学校或单班绑定码，绑定后点班班开始课堂。'
    } else {
        Invoke-PortableChild $desktopExe ('--data-dir "{0}" --server "{1}"' -f $desktopRoot, $endpoint) '教师工作台' -BrowserFolder $browser
        Write-Host '资源检查通过，教师工作台正在打开。'
    }
    Write-Host '请保留 U 盘，用完后双击“结束并清理本机痕迹.cmd”。'
}

$mutex = $null
$locked = $false
$runRoot = $null
$exitCode = 0
try {
    $windows = Get-CimInstance -ClassName Win32_OperatingSystem -Property Version
    $processors = @(Get-CimInstance -ClassName Win32_Processor -Property Architecture)
    if (([version]$windows.Version).Major -lt 10 -or $processors.Count -eq 0 -or
        ($processors | Where-Object Architecture -ne 9 | Select-Object -First 1)) {
        throw '此便携包需要 Windows 10/11 x64。'
    }
    $appRoot = [IO.Path]::GetFullPath($PSScriptRoot)
    if ([IO.Path]::GetFileName($appRoot) -ine 'App' -or $appRoot -notmatch '^[A-Za-z]:\\') {
        throw '请从 U 盘便携包的根目录运行启动或清理命令。'
    }
    [void](Get-PlainItem $appRoot)
    $packageRoot = [IO.Path]::GetDirectoryName($appRoot)
    $source = $packageRoot.ToUpperInvariant()
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $packageId = [BitConverter]::ToString($hash.ComputeHash($utf8.GetBytes($source))).Replace('-', '').Substring(0, 24).ToLowerInvariant()
    } finally {
        $hash.Dispose()
    }
    $userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    if ($localAppData -notmatch '^[A-Za-z]:\\') { throw '找不到本机用户的 LocalAppData 目录。' }
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($localAppData))
    if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ine 'NTFS') {
        throw '本机 LocalAppData 需要位于 NTFS 固定磁盘上。'
    }
    $runRoot = [IO.Path]::Combine($localAppData, 'Temp', "ICeClass-USB-$packageId")
    $runtimePrefix = $runRoot + '\'
    $packagePrefix = $packageRoot.TrimEnd('\') + '\'
    if ($packagePrefix.StartsWith($runtimePrefix, $pathComparison) -or $runtimePrefix.StartsWith($packagePrefix, $pathComparison)) {
        throw '便携包目录与本机运行目录重叠。'
    }
    $ownerPath = [IO.Path]::Combine($runRoot, '.iceclass-usb-owner')
    $ownerText = [string]::Join([string][char]10, @('ICeClass-USB/1', $packageId, $userSid, $source, ''))
    $ownerBytes = $utf8.GetBytes($ownerText)
    $classroomExe = [IO.Path]::Combine($appRoot, 'Classroom', 'ICeClass.exe')
    $desktopExe = [IO.Path]::Combine($appRoot, 'Desktop', 'ICeClass.Desktop.exe')
    $desktopRoot = [IO.Path]::Combine($runRoot, 'Desktop')
    $webViewMarker = [IO.Path]::Combine($runRoot, 'webview2-path.txt')

    $mutex = [Threading.Mutex]::new($false, "Global\ICeClass-USB-$userSid-$packageId")
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw '此便携包正在启动或清理，请稍后重试。' }
    $owned = Test-OwnedRuntime
    if ($Action -eq 'Cleanup') {
        if ($owned) { Clear-PortableRuntime } else { Write-Host '本机没有此便携包的运行目录。' }
    } else {
        [void](Get-RequiredFile $classroomExe)
        if ($Action -eq 'Desktop') { [void](Get-RequiredFile $desktopExe) }
        if (-not $owned) {
            Initialize-Directory $runRoot
            Write-OwnerMarker
        }
        Start-PortableApplication
    }
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    if ($runRoot) { [Console]::Error.WriteLine("本机运行目录（如仍存在）：$runRoot") }
    $exitCode = 1
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    if ($null -ne $mutex) { $mutex.Dispose() }
}
exit $exitCode
