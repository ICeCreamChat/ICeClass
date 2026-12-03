$ErrorActionPreference = 'Stop'
if ($PSScriptRoot) { Set-Location (Split-Path -Parent $PSScriptRoot) }

function Read-WithDefault([string]$Prompt, [string]$Default) {
    $value = Read-Host "$Prompt（直接回车使用 $Default）"
    if ([string]::IsNullOrWhiteSpace($value)) { return $Default }
    return $value.Trim()
}

function ConvertTo-PlainText([Security.SecureString]$SecureValue) {
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($SecureValue)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}

function Read-AdminPassword {
    while ($true) {
        $first = ConvertTo-PlainText (Read-Host '请设置 ICe 管理员密码（至少10位，包含字母和数字）' -AsSecureString)
        $second = ConvertTo-PlainText (Read-Host '请再次输入相同密码' -AsSecureString)
        if ($first -ne $second) {
            Write-Host '两次输入不一致，请重新输入。' -ForegroundColor Yellow
            continue
        }
        if ($first.Length -lt 10 -or $first.Length -gt 128 -or $first -notmatch '[A-Za-z]' -or $first -notmatch '\d') {
            Write-Host '密码不符合要求：至少10位，并同时包含字母和数字。' -ForegroundColor Yellow
            continue
        }
        return $first
    }
}

function New-RandomToken([int]$Bytes = 32) {
    $buffer = New-Object byte[] $Bytes
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($buffer)
    return [Convert]::ToBase64String($buffer).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

foreach ($command in @('ssh.exe', 'scp.exe')) {
    if (-not (Get-Command $command -ErrorAction SilentlyContinue)) {
        throw "Windows 缺少 $command。请在 Windows 设置的可选功能中安装 OpenSSH 客户端。"
    }
}

if (-not $env:ICECLASS_VIDEO_BOOTH_ARCHIVE) { throw '请将 ICECLASS_VIDEO_BOOTH_ARCHIVE 指向正式构建的 x64 视频展台 ZIP。' }
$videoBoothZip = (Resolve-Path -LiteralPath $env:ICECLASS_VIDEO_BOOTH_ARCHIVE).Path
$videoBoothManifest = [IO.Path]::ChangeExtension($videoBoothZip, '.json')
if (-not (Test-Path -LiteralPath $videoBoothManifest -PathType Leaf)) { throw '视频展台 ZIP 旁缺少构建生成的 JSON 清单。' }

$domain = (Read-Host '请输入 ICeClass 班伴平台的新域名（需要已解析到服务器）').Trim()
if ($domain -notmatch '^([A-Za-z0-9-]+\.)+[A-Za-z]{2,}$') { throw '域名格式不正确。' }
$serverIp = (Read-Host '请输入腾讯云服务器公网 IP').Trim()
if ($serverIp -notmatch '^\d{1,3}(\.\d{1,3}){3}$') { throw '公网 IP 格式不正确。' }
$sshUser = Read-WithDefault '请输入服务器登录用户名' 'ubuntu'
if ($sshUser -notmatch '^[A-Za-z_][A-Za-z0-9_-]*$') { throw '服务器登录用户名格式不正确。' }

$addresses = @(Resolve-DnsName $domain -Type A -ErrorAction SilentlyContinue | Where-Object IPAddress | Select-Object -ExpandProperty IPAddress)
if ($addresses -notcontains $serverIp) {
    throw "$domain 当前没有解析到 $serverIp。请先在腾讯云 DNS 添加或修改 A 记录。"
}

$bootstrapStatus = $null
try {
    $bootstrapStatus = Invoke-RestMethod -Method Get -Uri "https://$domain/api/bootstrap" -TimeoutSec 15
} catch {
    Write-Host '暂时无法读取服务器初始化状态，将按首次部署流程继续。' -ForegroundColor Yellow
}
if ($null -ne $bootstrapStatus) {
    if ($bootstrapStatus.platform -eq 'ICeClass') {
        throw '检测到已有班伴服务。请完成网页初始化，或用 scripts/update-ubuntu.sh 升级已有服务。'
    }
    throw '该域名已指向其他平台。请为 ICeClass 班伴使用独立域名。'
}
$adminPassword = Read-AdminPassword

Write-Host ''
Write-Host '正在构建学校服务发布包及两端安装包...' -ForegroundColor Cyan
$env:ICECLASS_NO_PAUSE = '1'
& (Join-Path $PSScriptRoot 'package-release.ps1') -RequireSignedUpdates -VideoBoothArchive $videoBoothZip -VideoBoothManifest $videoBoothManifest

$receiverProject = [xml](Get-Content -LiteralPath (Join-Path (Get-Location) 'Receiver\Receiver.csproj') -Raw -Encoding UTF8)
$receiverVersion = [string]$receiverProject.Project.PropertyGroup.Version
if ($receiverVersion -notmatch '^\d+(\.\d+){1,3}$') { throw 'Receiver.csproj 中的版本号格式不正确。' }
$archive = Join-Path (Get-Location) "dist\release\ICeClass-$receiverVersion-server.zip"
if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) { throw '找不到学校服务发布包。' }

$bootstrapToken = New-RandomToken
$remoteStage = '/tmp/iceclass-' + [Guid]::NewGuid().ToString('N')
$sshTarget = "${sshUser}@${serverIp}"
$remoteStageCreated = $false

try {
    Write-Host ''
    Write-Host "将通过 SSH 上传并安装。若未配置 SSH 密钥，服务器可能多次要求输入 $sshUser 的登录密码。" -ForegroundColor Yellow
    & ssh.exe -T -o StrictHostKeyChecking=accept-new $sshTarget "mkdir -m 0700 -- '$remoteStage'"
    if ($LASTEXITCODE -ne 0) { throw '无法创建服务器私有暂存目录。' }
    $remoteStageCreated = $true
    & scp.exe -o StrictHostKeyChecking=accept-new $archive "${sshTarget}:$remoteStage/server.zip"
    if ($LASTEXITCODE -ne 0) { throw "安装包上传失败。请确认 $sshUser 登录密码和腾讯云防火墙的 SSH（22端口）。" }

    # Use a non-PTY channel to transfer the secret. Keep a PTY for sudo's own
    # password prompt, passing the unlinked file to Bash only as standard input.
    $remote = "set -eu; umask 077; python3 -m zipfile -e '$remoteStage/server.zip' '$remoteStage'; rm -- '$remoteStage/server.zip'; cat > '$remoteStage/.bootstrap-token'"
    $bootstrapToken | & ssh.exe -T -o StrictHostKeyChecking=accept-new $sshTarget $remote
    if ($LASTEXITCODE -ne 0) { throw '服务器安装包解压或初始化密钥传输失败。' }
    $remote = "set -eu; trap 'rm -rf -- $remoteStage' EXIT; exec 3<'$remoteStage/.bootstrap-token'; rm -- '$remoteStage/.bootstrap-token'; sudo bash '$remoteStage/ICeClass-server/server/install-ubuntu.sh' '$domain' <&3 3<&-"
    & ssh.exe -t -o StrictHostKeyChecking=accept-new $sshTarget $remote
    if ($LASTEXITCODE -ne 0) { throw '服务器安装没有完成。请查看上方最后一条错误。' }
    $remoteStageCreated = $false

    Write-Host ''
    Write-Host '正在初始化最高管理员 ICe...' -ForegroundColor Cyan
    $body = @{ bootstrapToken = $bootstrapToken; password = $adminPassword } | ConvertTo-Json
    Invoke-RestMethod -Method Post -Uri "https://$domain/api/bootstrap" -ContentType 'application/json; charset=utf-8' -Body $body | Out-Null

    $delivery = Join-Path (Get-Location) 'dist\delivery'
    if (Test-Path -LiteralPath $delivery) {
        $delivery = Join-Path (Split-Path -Parent $delivery) ('delivery-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
    }

    Write-Host ''
    Write-Host '正在生成教室端和教师端交付包...' -ForegroundColor Cyan
    $booth = Join-Path (Get-Location) 'dist\receiver\VoiceResources\VideoBooth.zip'
    $approved = Join-Path (Get-Location) 'dist\receiver\VideoBooth.json'
    & (Join-Path $PSScriptRoot 'prepare-delivery.ps1') -Endpoint "https://$domain" -OutputDirectory $delivery `
        -VideoBoothArchive $booth -VideoBoothManifest $approved

    Write-Host ''
    Write-Host '全部完成。' -ForegroundColor Green
    Write-Host "正式网址：https://$domain"
    Write-Host '管理员账号：ICe'
    Write-Host "已发布教室端版本：$receiverVersion"
    Write-Host "交付包：$delivery"
    Start-Process explorer.exe $delivery
}
finally {
    $adminPassword = $null
    $bootstrapToken = $null
    $body = $null
    if ($remoteStageCreated) {
        & ssh.exe -T -o StrictHostKeyChecking=accept-new $sshTarget "rm -rf -- '$remoteStage'"
        if ($LASTEXITCODE -ne 0) { Write-Warning "未能清理服务器暂存目录 $remoteStage。" }
    }
}
