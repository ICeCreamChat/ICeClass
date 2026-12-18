param([string]$PythonPath = '')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$previewPython = Join-Path $projectRoot '.tools\preview-venv\Scripts\python.exe'
if (!(Test-Path -LiteralPath $previewPython -PathType Leaf)) {
    if (!$PythonPath) {
        foreach ($name in 'py.exe', 'python.exe') {
            $candidate = Get-Command $name -ErrorAction SilentlyContinue
            if ($candidate) {
                & $candidate.Source -c "import sys; sys.exit(sys.version_info < (3, 10))"
                if ($LASTEXITCODE -eq 0) { $PythonPath = $candidate.Source; break }
            }
        }
    }
    if (!$PythonPath) { throw '本地演示需要 Python 3.10 或更新版本，推荐 Python 3.12。' }
    & $PythonPath -m venv (Join-Path $projectRoot '.tools\preview-venv')
    if ($LASTEXITCODE -ne 0) { throw '无法建立本地演示环境。' }
}
$requirements = Join-Path $projectRoot 'server\requirements.txt'
# Check all runtime packages even when reusing an older preview environment.
$stamp = Join-Path $projectRoot '.tools\preview-venv\requirements.sha256'
$hash = (Get-FileHash -LiteralPath $requirements -Algorithm SHA256).Hash
$installed = (Test-Path -LiteralPath $stamp) -and (Get-Content -LiteralPath $stamp -Raw).Trim() -eq $hash
if ($installed) {
    & $previewPython -c "import importlib.util as u, sys; sys.exit(not (u.find_spec('aiohttp') and u.find_spec('PIL')))"
    $installed = $LASTEXITCODE -eq 0
}
if (!$installed) {
    & $previewPython -m pip install --disable-pip-version-check -r $requirements | Out-Host
    if ($LASTEXITCODE -ne 0) { throw '本地演示依赖安装失败，请检查网络和 Python 版本。' }
    Set-Content -LiteralPath $stamp -Value $hash -Encoding ASCII
}
$previewPython
