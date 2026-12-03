param(
    [string]$Endpoint = 'https://iceclass.icecreamchat.top',
    [switch]$Unconfigured,
    [string]$OutputDirectory = '',
    [string]$DistributionDirectory = '',
    [string]$WebView2Cab = '',
    [string]$VideoBoothArchive = '',
    [string]$VideoBoothManifest = ''
)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)

function Read-Endpoint {
    $savedPath = Join-Path (Get-Location) 'dist\delivery\cloud-url.txt'
    if (Test-Path -LiteralPath $savedPath) {
        $saved = (Get-Content -LiteralPath $savedPath -Raw).Trim()
        if ($saved) { return $saved.TrimEnd('/') }
    }

    $entered = Read-Host '请输入部署完成后的 ICeClass 班伴 HTTPS 网址'
    $entered = $entered.Trim().TrimEnd('/')
    $parsed = $null
    if (-not [Uri]::TryCreate($entered, [UriKind]::Absolute, [ref]$parsed) -or $parsed.Scheme -ne [Uri]::UriSchemeHttps) {
        throw '网址无效。请使用部署完成后显示的 https:// 正式地址。'
    }
    return $entered
}

$distributionRoot = if ($DistributionDirectory) { [IO.Path]::GetFullPath($DistributionDirectory) } else { Join-Path (Get-Location) 'dist' }
$receiver = Join-Path $distributionRoot 'receiver\ICeClass.exe'
if (-not (Test-Path -LiteralPath $receiver)) {
    throw '找不到 dist\receiver\ICeClass.exe。请先在管理员电脑运行 build.bat。'
}

if ($Unconfigured) { $Endpoint = '' }
elseif (-not $Endpoint) { $Endpoint = Read-Endpoint }
if ($Endpoint) {
    $Endpoint = $Endpoint.Trim().TrimEnd('/')
    $parsedEndpoint = $null
    if (-not [Uri]::TryCreate($Endpoint, [UriKind]::Absolute, [ref]$parsedEndpoint) -or $parsedEndpoint.Scheme -ne [Uri]::UriSchemeHttps) {
        throw '正式交付地址必须是有效的 HTTPS 网址。'
    }
}
$receiverVersion = ''
$receiverVersionMatch = Select-String -LiteralPath (Join-Path (Get-Location) 'Receiver\Receiver.csproj') -Pattern '<Version>([^<]+)</Version>'
if ($receiverVersionMatch) { $receiverVersion = $receiverVersionMatch.Matches[0].Groups[1].Value }
$delivery = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path (Get-Location) 'dist\delivery' }
if (Test-Path -LiteralPath $delivery) {
    $destination = Get-Item -LiteralPath $delivery
    if (-not $destination.PSIsContainer -or ($destination.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "交付路径必须为普通目录：$delivery"
    }
    if (Get-ChildItem -LiteralPath $delivery -Force | Select-Object -First 1) {
        if ($OutputDirectory) { throw "交付目录已有文件，请指定新目录：$delivery" }
        $delivery = Join-Path (Split-Path -Parent $delivery) ('delivery-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
    }
}
$classroom = Join-Path $delivery '教室端'
New-Item -ItemType Directory -Force -Path $classroom | Out-Null
Copy-Item -LiteralPath $receiver -Destination (Join-Path $classroom 'ICeClass.exe') -Force
$printDirectory = Join-Path $delivery '纸卡'
New-Item -ItemType Directory -Path $printDirectory -Force | Out-Null
foreach ($sheet in @('通用纸卡-1-2.pdf', '通用纸卡-1-40.pdf', '通用纸卡-1-60.pdf')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "..\docs\纸卡\$sheet") -Destination $printDirectory -Force
}
# Windows PowerShell 5.1 needs the BOM to display Chinese installer messages.
[IO.File]::WriteAllText((Join-Path $classroom 'install.ps1'), (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'install-classroom.ps1') -Raw -Encoding UTF8), (New-Object Text.UTF8Encoding($true)))
[IO.File]::WriteAllText((Join-Path $classroom '安装或升级.cmd'), "@echo off`r`ncd /d `"%~dp0`"`r`npowershell.exe -NoProfile -ExecutionPolicy Bypass -File `"%~dp0install.ps1`"`r`nif errorlevel 1 pause`r`n", [Text.Encoding]::ASCII)
$runtime = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'classroom-webview2.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$runtimeDestination = Join-Path $classroom 'WebView2-x64.cab'
if ($WebView2Cab) {
    Copy-Item -LiteralPath $WebView2Cab -Destination $runtimeDestination -ErrorAction Stop
} else {
    Invoke-WebRequest -UseBasicParsing -Uri $runtime.url -OutFile $runtimeDestination
}
if ((Get-Item -LiteralPath $runtimeDestination).Length -ne $runtime.size -or
    (Get-FileHash -LiteralPath $runtimeDestination -Algorithm SHA256).Hash -ine $runtime.sha256) {
    throw 'WebView2 固定版组件与项目锁定的 Microsoft x64 发布文件不一致。'
}
$classroomProgram = [ordered]@{
    version = (Get-Item -LiteralPath $receiver).VersionInfo.FileVersion
    size = (Get-Item -LiteralPath $receiver).Length
    sha256 = (Get-FileHash -LiteralPath $receiver -Algorithm SHA256).Hash.ToLowerInvariant()
    webView2 = [ordered]@{ version = $runtime.version; size = $runtime.size; sha256 = $runtime.sha256 }
}
if ($VideoBoothArchive -or $VideoBoothManifest) {
    . (Join-Path $PSScriptRoot 'video-booth-release.ps1')
    $resources = Join-Path $classroom 'VoiceResources'
    New-Item -ItemType Directory -Path $resources | Out-Null
    $boothDestination = Join-Path $resources 'VideoBooth.zip'
    $classroomProgram.videoBooth = Read-VideoBoothBuildManifest $VideoBoothArchive $VideoBoothManifest
    Copy-Item -LiteralPath $VideoBoothArchive -Destination $boothDestination
    if ((Get-Item -LiteralPath $boothDestination).Length -ne $classroomProgram.videoBooth.size -or
        (Get-FileHash -LiteralPath $boothDestination -Algorithm SHA256).Hash -ine $classroomProgram.videoBooth.sha256) {
        throw '复制视频展台后摘要校验失败。'
    }
}
[IO.File]::WriteAllText((Join-Path $classroom 'program-manifest.json'), ($classroomProgram | ConvertTo-Json -Depth 3), (New-Object Text.UTF8Encoding($false)))
$desktopExecutable = Join-Path $distributionRoot 'desktop\ICeClass.Desktop.exe'
if (Test-Path -LiteralPath $desktopExecutable) {
    $desktopFolder = Join-Path $delivery 'Windows教师端'
    New-Item -ItemType Directory -Force -Path $desktopFolder | Out-Null
    Copy-Item -LiteralPath $desktopExecutable -Destination $desktopFolder -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install-desktop.ps1') -Destination (Join-Path $desktopFolder 'install.ps1') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install-voice-resources.ps1') -Destination $desktopFolder -Force
    $asrDirectory = Join-Path (Get-Location) 'Receiver\Assets\Voice\Asr'
    $asrManifest = Get-Content -LiteralPath (Join-Path $asrDirectory 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $offlineFiles = @($asrManifest.files | ForEach-Object {
        [ordered]@{ path = ('VoiceResources/Asr/' + $_.name); size = $_.size; sha256 = $_.sha256 }
    })
    $asrTarget = Join-Path $desktopFolder 'VoiceResources\Asr'
    New-Item -ItemType Directory -Path $asrTarget -Force | Out-Null
    foreach ($asrFile in $asrManifest.files) {
        if ($asrFile.name -cnotin @('model.int8.onnx', 'tokens.txt')) { throw '教师端离线识别资源名称无效。' }
        Copy-Item -LiteralPath (Join-Path $asrDirectory $asrFile.name) -Destination $asrTarget -Force
    }
    [IO.File]::WriteAllText((Join-Path $desktopFolder 'voice-resources.json'), (@{ files = $offlineFiles } | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
    . (Join-Path $PSScriptRoot 'install-voice-resources.ps1')
    Install-VoiceResources -PackageDirectory $desktopFolder -InstallDirectory $desktopFolder -ValidateOnly
    [IO.File]::WriteAllText((Join-Path $desktopFolder '安装到本机.cmd'), "@echo off`r`ncd /d `"%~dp0`"`r`npowershell.exe -NoProfile -ExecutionPolicy Bypass -File `"%~dp0install.ps1`"`r`nif errorlevel 1 pause`r`n", [Text.Encoding]::ASCII)
}
if ($Endpoint -and $Endpoint -ne 'https://iceclass.icecreamchat.top') {
    Set-Content -LiteralPath (Join-Path $classroom 'cloud-url.txt') -Value $Endpoint -Encoding utf8
}
if ($Endpoint) {

$shortcut = @"
[InternetShortcut]
URL=$Endpoint
IconFile=$Endpoint/favicon.ico?v=5
IconIndex=0
"@
Set-Content -LiteralPath (Join-Path $delivery '网页端.url') -Value $shortcut -Encoding ascii
}

$classroomReadme = @'
教室电脑一步使用

1. 完整解压安装包。已有教室端时，先从托盘菜单“退出”，然后双击“安装或升级.cmd”；程序优先升级桌面图标指向的原目录，保留绑定和设置。首次安装使用当前用户的应用目录。
2. 安装器会把教室端专用的 WebView2 网页组件放进程序目录，再打开教室端。旧白板也用同一个安装入口。
3. 若未预置网址，先输入管理员提供的 ICeClass 班伴 HTTPS 网址。
4. 输入管理员提供的当前全校绑定码，点击“读取班级”，依次下拉选择年级、本教室班级。无需管理员逐班生成绑定码。
5. 点击“绑定此教室”。以后电脑开机后会自动在后台连接平台。
6. 首次运行自动创建“ICeClass 班伴 教室端”桌面快捷图标，同时显示系统托盘图标。点窗口“×”只收起到托盘，仍然接收通知；再点桌面图标可打开已有窗口。托盘菜单“退出”才真正退出。

班班语音助手

教室绑定班级后，班班自动使用该班班主任账号，无需再次登录。教室首页点击“班班”，或使用托盘“班班语音助手”；开启输入框左侧麦克风，看到“等候‘你好班班’”后即可关闭窗口，后台仍可唤醒。学校服务器与教室端需使用本次配套版本，并给班级分配唯一可用的班主任；班班沿用该账号的学校或个人模型连接。唤醒、SenseVoice 整句识别与中英神经语音模型随应用携带；没听清时要求重说。班班对话不依赖 Windows 中文声音包。需要可用的麦克风、扬声器和 Windows 桌面应用麦克风权限。
说“你好班班”开始安排，连续对话不必重复唤醒；说“班班停一下”打断播报，“班班取消操作”请求停止当前任务，“再见班班”恢复待机。回声消除和语音活动检测可用时，也能在播报中直接说出新的完整安排；若现场效果不佳，先用停止口令。明确的语音安排直接执行，普通文字任务保留原确认规则；缺少目标、正文或密码时仍需补充，密码在窗口填写。已完成的操作不会被取消回滚。锁屏暂停语音，实际教室噪声和麦克风效果需在现场确认。详细说明见项目文档“班班语音助手”。

班班桌宠平时小尺寸贴在屏幕边缘，按已同步课表在上课时间隐藏，喊“你好班班”仍可跳出办事。单击桌宠开始对话，双击查看完整聊天；右键可停止、暂停语音或隐藏。拖动后自动贴边，闲置后收回，遵循 Windows 减少动态效果设置。

班班电脑控制默认关闭。在教室端托盘打开“班班电脑控制设置”，按实际需要授权电脑操作、指定课件文件夹或允许截屏。开启截屏能力后，每次截屏还须由教室端确认。

早读陪伴

点击教室首页或托盘菜单“打开早读陪伴”，内容直接在 ICeClass 班伴内铺满屏幕，全屏时隐藏两层顶栏。选择模式并点击开始，首次使用时允许麦克风。没有键盘时，在屏幕空白处长按 2 秒退出全屏，按住显示圆环进度，松手取消；滑动、双指、按钮和滑块不会触发退出。退出全屏后早读继续，点窗口里的“全屏”可恢复；点“返回”才会结束采音并返回教室首页，通知接收继续。键盘 Esc 仍可退出全屏。
Windows 10/11 64 位电脑使用 WebView2 显示早读和教室页面。完整包的“安装或升级.cmd”会准备随包组件，供缺少合适系统组件的白板使用。四种早读活动、视频、图片与字体已内置，绑定后可离线打开。首次绑定和首次同步学校规则需要联网。
ICe 可在后台启用到点提醒。晨读时段内，新版教室端弹出“开始晨读 / 暂不开始”；同一时段只提醒一次，关闭提醒不会退出程序。开始后仍需选择模式并允许麦克风，提醒本身不计成绩。
ICe 在后台设置统计时段和统计声量门槛。目标、时长、速度等玩法设置仍由原本地操作面板保存，后台不会覆盖。只有指定时段内、页面可见且正在运行的活动计入统计。统计先写入本机，重启后仍保留，联网后自动补传；最终成绩由服务器按活动发生时生效的规则计算。请不要清理本机 ICeClass 用户数据目录。

全校码可在管理员设定的有效期内供多间教室使用；单班一次性码是备选，有效 15 分钟。不要把 config.json 或绑定码发到公开群聊。ICe 可在后台核实电脑名称、设备编号和实际位置，并远程改绑班级。

以后更新

2.5.0 及更早教室端限制自动更新文件为 250 MiB，不能直接接收包含完整语音模型的大程序。这些版本本次须先使用“安装或升级.cmd”完成一次安装升级；不能只更新学校服务器后等旧程序自动升级。安装包会校验程序并在新版不能确认启动时恢复原程序，始终保留配置。2.5.2 起支持增量更新，复用未变化的语音资源，弱网中断后继续下载。

学校初始预设：高一 16 班、高二 14 班、高三 14 班。班级名单来自后台，增减或更名后在绑定页点击“刷新班级”，不需要重装 EXE。

管理员更新服务器后，教室端在课间空闲时检查和下载新版，上课、早读、录音和班班对话时暂停。下载完成后等待下次真正启动安装；关闭到托盘不会安装。也可以在托盘或设置窗口选择“立即更新”，主动重启安装。实时通知和语音留言仍需要联网，过期通知不会补播。
班级绑定保存到本机用户数据目录，更新和替换 EXE 会保留。旧版 config.json 首次迁移成功后自动移走；不要手动先删旧配置。2.5.1 及以前版本需先升级一次，后续才能使用增量和等待安装机制。

通知声音

通知统一显示在顶部教室岛。普通通知静音显示；重要通知先响柔和叮咚，紧急通知先响双音，停顿 0.2 秒后播报。文字使用班班对话的自然音色，教师录音保持原声。每条通知只响一次，关闭或插播时提示音与正文一起停止；班班日常对话和课表语音提醒不加提示音。较长内容可点击岛查看全文；点击“已知晓”向教师确认，Esc 仅收起。紧急通知优先展示，结束后恢复被打断的通知。

学生向老师留言

教室端启动后打开教室首页；从首页点击“开始留言”，录音后点击“结束并发送”，学生语音不会在教室端外放，教师在网页“教室来音”中点击“播放语音”。每段最多 30 秒。收起后可从桌面图标或托盘重新打开。
'@
Set-Content -LiteralPath (Join-Path $classroom '一步使用说明.txt') -Value $classroomReadme -Encoding utf8

$teacherReadme = @'
网页端一步使用

正式地址配置后，双击同目录的“网页端.url”，或打开管理员提供的网址，输入账号和密码。
Windows 教师端请打开“Windows教师端”文件夹，双击“安装到本机.cmd”，安装后从桌面“ICeClass 班伴 教师端”进入。两个入口使用同一平台账号和数据。
手机可在浏览器中打开同一网址，再选择“添加到主屏幕”。

登录后可在“早读统计”查看授权班级的每天使用次数、有效发声时长和各模式完成量。
比赛按 ICe 统计时段内的有效发声时长排序。后台统计规则只供 ICe 查看和调整；教师继续在早读陪伴原本地操作面板中设置玩法目标、时长、速度等参数。

普通通知只显示静音弹窗；重要和紧急通知会播放声音。语音喊话只能使用重要或紧急。
禁言上课时间内，网页会在发送前提醒；取消后教室端什么都不会出现，确认“仍然发送”后才会正常送达。
教师可以在“教室来音”中播放学生从教室端发送的语音留言；录音最多保留 30 分钟或至授权教师听过。
'@
Set-Content -LiteralPath (Join-Path $delivery '网页端使用说明.txt') -Value $teacherReadme -Encoding utf8

$adminReadme = @'
ICeClass 班伴 交付包

教室端：把完整的“教室端”文件夹复制到教室电脑，双击“安装或升级.cmd”。首次安装时输入全校绑定码并选择本班。升级沿用已有绑定。首次运行创建桌面快捷图标，关闭窗口后常驻托盘接收通知。
网页端：打开管理员提供的网址或“网页端.url”，在浏览器中登录。
Windows 教师端：安装“Windows教师端”文件夹中的应用，从桌面进入完整网页工作台，关闭后收起到托盘。沿用网页账号与权限，不需要教室绑定码。
早读：从已绑定的教室端打开，四种模式共用管理员统计规则。
远程控制：ICe 可设置白板播放音量 30%/50%，或远程打开在线教室的早读页面。
客户端已内置 ICeClass 班伴正式网址；其他平台可在连接设置中修改。

管理员保留本文件夹，不要公开发送部署初始化密钥、账号密码或教室端 config.json。
最高管理员 ICe 可在网页“禁言时间”中维护全校公共时间表，教师只能查看。
ICe 可创建、停用和删除账号；维护班级年度升班、更名、删除；核实电脑、改绑班级、停用和删除设备；按日期清理班级记录。升班保留原编号及历史，换教室时单独改绑电脑。
'@
Set-Content -LiteralPath (Join-Path $delivery '交付说明.txt') -Value $adminReadme -Encoding utf8
$documentationSource = Join-Path (Get-Location) 'docs'
$deliveryDocumentation = Join-Path $delivery 'docs'
New-Item -ItemType Directory -Path $deliveryDocumentation -Force | Out-Null
$publicDocuments = Get-ChildItem -LiteralPath $documentationSource |
    Where-Object { $_.Name -notin @('superpowers', '腾讯云API运维.md') }
foreach ($document in $publicDocuments) {
    Copy-Item -LiteralPath $document.FullName -Destination $deliveryDocumentation -Recurse -Force
}
# Operating guides can link to design records. Implementation plans stay local.
$deliverySpecsParent = Join-Path $deliveryDocumentation 'superpowers'
New-Item -ItemType Directory -Path $deliverySpecsParent -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $documentationSource 'superpowers\specs') -Destination $deliverySpecsParent -Recurse -Force
# Application and dependency notices are embedded in the EXE and available from “关于 ICeClass 班伴”.

Write-Host ''
Write-Host '交付包已生成：' -ForegroundColor Green
Write-Host "  $delivery"
if ($receiverVersion) { Write-Host "已包含教室端版本：$receiverVersion" }
Write-Host '将完整的“教室端”文件夹复制到教室电脑，双击“安装或升级.cmd”。'
if ($Endpoint) { Write-Host '网页端：双击“网页端.url”；Windows 教师端：打开“Windows教师端”文件夹安装。' }
else { Write-Host '客户端内置 ICeClass 班伴正式网址，也可在连接设置中修改。' }
