function Invoke-VideoBoothSigningTool([string[]]$SigningArguments, [string]$Dotnet, [string]$ArtifactsPath) {
    if (!$Dotnet) { $Dotnet = if ($env:ICECLASS_DOTNET) { $env:ICECLASS_DOTNET } else { 'dotnet' } }
    $buildArguments = if ($ArtifactsPath) { @('--artifacts-path', [IO.Path]::GetFullPath($ArtifactsPath)) } else { @() }
    Push-Location (Split-Path -Parent $PSScriptRoot)
    try {
        & $Dotnet run --project (Join-Path $PSScriptRoot 'UpdateSigning/UpdateSigning.csproj') -c Release --no-launch-profile @buildArguments -- @SigningArguments | Out-Host
        if ($LASTEXITCODE -ne 0) { throw '视频展台发布签名或 ZIP 校验失败。' }
    } finally { Pop-Location }
}

function Read-VideoBoothBuildManifest([string]$Archive, [string]$Manifest, [string]$Dotnet,
    [ValidateSet('win-x64', 'win-x86')][string]$Runtime = 'win-x64', [string]$ArtifactsPath) {
    if (!$Archive -or !$Manifest) { throw '请同时提供 -VideoBoothArchive 和 -VideoBoothManifest。' }
    $zip = Get-Item -LiteralPath $Archive -ErrorAction Stop
    $receiptFile = Get-Item -LiteralPath $Manifest -ErrorAction Stop
    $signaturePath = [IO.Path]::ChangeExtension($receiptFile.FullName, '.sig')
    $signature = Get-Item -LiteralPath $signaturePath -ErrorAction Stop
    foreach ($file in @($zip, $receiptFile, $signature)) {
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.LinkType -eq 'HardLink') {
            throw '视频展台发布输入必须是普通 ZIP、JSON 和 SIG 文件。'
        }
    }
    Invoke-VideoBoothSigningTool -Dotnet $Dotnet -ArtifactsPath $ArtifactsPath -SigningArguments @('verify-video-booth', $receiptFile.FullName, $signature.FullName, $Runtime, $zip.FullName)
    $receipt = Get-Content -LiteralPath $receiptFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    return [ordered]@{ version = $receipt.version; size = $receipt.size; sha256 = $receipt.sha256.ToLowerInvariant() }
}
