param(
    [ValidateSet('Web', 'Classroom', 'Teacher', 'All', 'Stop')][string]$Client = 'Web',
    [switch]$IslandDemo, [switch]$ShoutPreview, [switch]$NoLaunch,
    [string]$PythonPath = ''
)
$ErrorActionPreference = 'Stop'
$reviewRepository = Split-Path -Parent $PSScriptRoot
$reviewFolder = Join-Path $reviewRepository 'dist\local-review-2.3.0'
$reviewUrl = 'http://127.0.0.1:8838'
$reviewId = Join-Path $reviewFolder 'review.id'
if ($Client -eq 'Stop') {
    if (Test-Path -LiteralPath $reviewId) {
        Set-Content -LiteralPath (Join-Path $reviewFolder 'stop.id') -Encoding ASCII -Value (Get-Content -LiteralPath $reviewId -Raw)
        Write-Host '已请求当前目录的演示服务退出。'
    }
    return
}

function Get-ReviewResponse {
    try {
        return Invoke-WebRequest -UseBasicParsing -Uri "$reviewUrl/api/bootstrap" -TimeoutSec 2 -MaximumRedirection 0
    } catch {
        if ($_.Exception.Response) { throw '8838 端口返回异常。请检查端口占用和模拟断网标记。' }
        return $null
    }
}

$reviewResponse = Get-ReviewResponse
if (!$reviewResponse) {
    $reviewPython = & (Join-Path $PSScriptRoot 'initialize-preview.ps1') -PythonPath $PythonPath
    New-Item -ItemType Directory -Force -Path $reviewFolder | Out-Null
    $server = Start-Process -FilePath $reviewPython -ArgumentList @('-B', '-X', 'utf8', 'server\preview.py', '--review') -WorkingDirectory $reviewRepository -WindowStyle Hidden -RedirectStandardOutput (Join-Path $reviewFolder 'server-output.log') -RedirectStandardError (Join-Path $reviewFolder 'server-error.log') -PassThru
    for ($attempt = 0; $attempt -lt 40 -and !$server.HasExited; $attempt++) {
        Start-Sleep -Milliseconds 250
        $reviewResponse = Get-ReviewResponse
        if ($reviewResponse) { break }
    }
}
if (!$reviewResponse -or $reviewResponse.StatusCode -ne 200 -or
    $reviewResponse.Headers['X-ICeClass-Preview'] -ne '1' -or
    !(Test-Path -LiteralPath $reviewId -PathType Leaf) -or
    $reviewResponse.Headers['X-ICeClass-Review'] -ne (Get-Content -LiteralPath $reviewId -Raw)) {
    throw '本目录的三端演示服务未就绪，或 8838 端口被占用。请查看 dist\local-review-2.3.0\server-error.log。'
}
Write-Host "演示工作台 $reviewUrl/"
if ($Client -eq 'Web') { return }

$reviewSdk = Join-Path $reviewRepository '.tools\desktop-sdk\runtime\dotnet.exe'
if ($env:ICECLASS_DOTNET) { $reviewSdk = $env:ICECLASS_DOTNET }
elseif (!(Test-Path -LiteralPath $reviewSdk)) { $reviewSdk = 'dotnet' }
$clients = if ($Client -eq 'All') { 'Classroom', 'Teacher' } else { $Client }
$launches = foreach ($name in $clients) {
    if ($name -eq 'Classroom') {
        $project = 'Receiver\Receiver.csproj'
        $clientFolder = $reviewFolder
        $assembly = 'ICeClass.dll'
        $clientArgs = @()
        $binding = Join-Path $reviewFolder 'AcceptanceProfile\config.json'
        if (!(Test-Path -LiteralPath $binding) -or
            (Get-Content -LiteralPath $binding -Raw -Encoding UTF8 | ConvertFrom-Json).Endpoint.TrimEnd('/') -ne $reviewUrl) {
            throw '未找到指向本机 8838 的演示绑定。请检查演示库和 AcceptanceProfile，原配置已保留。'
        }
        if ($ShoutPreview) { $clientArgs += '--island-shout-preview' }
        elseif ($IslandDemo) { $clientArgs += '--island-demo' }
    } else {
        $project = 'Desktop\ICeClass.Desktop.csproj'
        $clientFolder = Join-Path $reviewRepository 'output\local-review-build\teacher'
        $assembly = 'ICeClass.Desktop.dll'
        $reviewProfile = Join-Path $reviewRepository '.tools\desktop-native-review'
        $clientArgs = @('--server', $reviewUrl, '--data-dir', ('"' + $reviewProfile + '"'))
    }
    Push-Location -LiteralPath $reviewRepository
    try {
        & $reviewSdk build $project -c Release -o $clientFolder -p:EmbedVoiceResources=false --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw '本地演示客户端构建失败。请核对 global.json 和 .NET SDK。' }
    } finally { Pop-Location }
    $clientDll = Join-Path $clientFolder $assembly
    if (!(Test-Path -LiteralPath $clientDll -PathType Leaf)) { throw "找不到 $clientDll" }
    [pscustomobject]@{ Folder = $clientFolder; Arguments = @('"' + $clientDll + '"') + $clientArgs }
}
if ($NoLaunch) { return }

$previousProfile = $env:ICECLASS_ACCEPTANCE_PROFILE
$previousReview = $env:ICECLASS_LOCAL_REVIEW
try {
    $env:ICECLASS_ACCEPTANCE_PROFILE = '1'
    $env:ICECLASS_LOCAL_REVIEW = '1'
    foreach ($launch in $launches) {
        Start-Process -FilePath $reviewSdk -ArgumentList $launch.Arguments -WorkingDirectory $launch.Folder
    }
} finally {
    $env:ICECLASS_LOCAL_REVIEW = $previousReview
    $env:ICECLASS_ACCEPTANCE_PROFILE = $previousProfile
}
