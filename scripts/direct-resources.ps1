# Only the build machine fetches missing components. Nothing here runs on a teacher's computer.
function Copy-FixedWebView([string]$VoiceDirectory, [string]$WebView2Cab) {
    $runtime = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'classroom-webview2.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $runtimeDestination = Join-Path $VoiceDirectory 'WebView2-x64.cab'
    if ($WebView2Cab) {
        Copy-Item -LiteralPath $WebView2Cab -Destination $runtimeDestination -ErrorAction Stop
    } else {
        Invoke-WebRequest -UseBasicParsing -Uri $runtime.url -OutFile $runtimeDestination
    }
    if ((Get-Item -LiteralPath $runtimeDestination).Length -ne $runtime.size -or
        (Get-FileHash -LiteralPath $runtimeDestination -Algorithm SHA256).Hash -ine $runtime.sha256) {
        throw 'WebView2 固定版组件与项目锁定的 Microsoft x64 发布文件不一致。'
    }
    return $runtime
}

function Copy-TeacherResources([string]$desktopFolder, [string]$WebView2Cab) {
    $desktopResources = Join-Path $desktopFolder 'Resources'
    $desktopVoice = Join-Path $desktopResources 'VoiceResources'
    New-Item -ItemType Directory -Path (Join-Path $desktopVoice 'Asr') -Force | Out-Null
    $null = Copy-FixedWebView $desktopVoice $WebView2Cab
    $asrDirectory = Join-Path $PSScriptRoot '..\Receiver\Assets\Voice\Asr'
    $asrManifest = Get-Content -LiteralPath (Join-Path $asrDirectory 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $offlineFiles = @($asrManifest.files | ForEach-Object {
        [ordered]@{ path = ('VoiceResources/Asr/' + $_.name); size = $_.size; sha256 = $_.sha256 }
    })
    foreach ($file in $offlineFiles) {
        if ($file.path -cnotin @('VoiceResources/Asr/model.int8.onnx', 'VoiceResources/Asr/tokens.txt')) {
            throw '教师端语音资源名称无效。'
        }
        Copy-Item -LiteralPath (Join-Path $asrDirectory ([IO.Path]::GetFileName($file.path))) -Destination (Join-Path $desktopResources $file.path)
    }
    [IO.File]::WriteAllText((Join-Path $desktopResources 'voice-resources.json'), (@{ files = $offlineFiles } | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
    . (Join-Path $PSScriptRoot 'install-voice-resources.ps1')
    Install-VoiceResources -PackageDirectory $desktopResources -InstallDirectory $desktopResources -ValidateOnly
}
