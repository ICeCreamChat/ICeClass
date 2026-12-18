param(
    [string]$PythonPath = '',
    [int]$Port = 8837,
    [switch]$NoBrowser
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $projectRoot

if ($Port -lt 1024 -or $Port -gt 65535) { throw '本地端口需要在 1024 至 65535 之间。' }
$previewPython = & (Join-Path $PSScriptRoot 'initialize-preview.ps1') -PythonPath $PythonPath
Write-Host 'ICeClass 班伴本地演示：示例数据只存放在 .tools\preview\demo.db，不使用正式数据库。' -ForegroundColor Cyan
Write-Host '管理员：ICe / LocalDemo2026    教师：teacher1 / LocalTeacher2026'
Write-Host '关闭本窗口即可停止演示。'
if (-not $NoBrowser) { Start-Process "http://127.0.0.1:$Port/" }
& $previewPython server\preview.py --port $Port
if ($LASTEXITCODE -ne 0) { throw '本地演示启动失败。请检查端口是否已经被占用。' }
