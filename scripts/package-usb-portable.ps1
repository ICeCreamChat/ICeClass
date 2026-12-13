#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$ReleaseAssets,
    [Parameter(Mandatory)][string]$DistributionDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$SigningKeyDpapi,
    [Parameter(Mandatory)][string]$Dotnet
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Receiver/Receiver.csproj') -Raw)).Project.PropertyGroup.Version
$release = "ICeClass-$version"
$source = [IO.Path]::GetFullPath($ReleaseAssets)
$dist = [IO.Path]::GetFullPath($DistributionDirectory)
$output = [IO.Path]::GetFullPath($OutputDirectory)
$officialManifest = Join-Path $source "$release-archives.json"
$officialSig = Join-Path $source "$release-archives.sig"
$classroomZip = Join-Path $source "$release-classroom-offline.zip"
$publicKey = Join-Path $repo 'docs/iceclass-release-public.pem'
$utf8 = [Text.UTF8Encoding]::new($false)

function Copy-ZipFile($entry, [string]$target) {
    if (!$entry -or $entry.Length -lt 1 -or $entry.Length -ge 4GB) { throw '离线资源缺失或超过 FAT32 单文件大小上限。' }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target)
}

function Get-FileRecord([string]$path, [string]$name) {
    $file = Get-Item -LiteralPath $path
    [ordered]@{
        name = $name
        size = $file.Length
        sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant()
    }
}

function Copy-PreparedVoice([string]$source, [string]$destination) {
    foreach ($group in 'Tts', '', 'Vad', 'Asr', 'Speaker') {
        $inputDirectory = Join-Path $source $group
        $outputDirectory = Join-Path $destination $group
        $manifestPath = Join-Path $inputDirectory 'manifest.json'
        $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $entries = if ($group -eq 'Tts') { $manifest.parts } else { $manifest.files }
        if (!$entries) { throw "语音资源清单缺少文件：$group" }
        [void][IO.Directory]::CreateDirectory($outputDirectory)
        foreach ($entry in $entries) {
            if ($entry.name -cnotmatch '\A[a-z0-9_-][a-z0-9_.-]*\.(?:onnx|txt|pack)\z' -or
                $entry.size -lt 1 -or $entry.size -ge 4GB -or $entry.sha256 -cnotmatch '\A[0-9a-f]{64}\z') {
                throw "语音资源清单无效：$group"
            }
            $inputFile = Get-Item -LiteralPath (Join-Path $inputDirectory $entry.name)
            if ($inputFile.PSIsContainer -or ($inputFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                $inputFile.Length -ne $entry.size -or (Get-FileHash -LiteralPath $inputFile.FullName).Hash -ine $entry.sha256) {
                throw "语音资源与构建清单不符：$group/$($entry.name)"
            }
            Copy-Item -LiteralPath $inputFile.FullName -Destination $outputDirectory
        }
        Copy-Item -LiteralPath $manifestPath -Destination $outputDirectory
    }
}

function Write-Receipt([string]$path, $value) {
    $bytes = $utf8.GetBytes(($value | ConvertTo-Json -Depth 8) + [char]10)
    $plaintext = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($SigningKeyDpapi),
        $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    try {
        $signature = [ICeClassUsbReceipt]::Sign($plaintext, [IO.File]::ReadAllText($publicKey), $bytes)
        [IO.File]::WriteAllBytes($path, $bytes)
        [IO.File]::WriteAllText([IO.Path]::ChangeExtension($path, '.sig'), [Convert]::ToBase64String($signature) + [char]10)
    } finally { [Array]::Clear($plaintext, 0, $plaintext.Length) }
}

if (Test-Path -LiteralPath $output) { throw '请指定尚不存在的便携包输出目录。' }
foreach ($parent in @($source, $dist, [IO.Path]::GetDirectoryName($output))) {
    for ($directory = $parent; $directory; $directory = Split-Path -Parent $directory) {
        if ((Test-Path -LiteralPath $directory) -and ((Get-Item -LiteralPath $directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw '便携包输入与输出目录不得经过链接。'
        }
    }
}
$env:ICECLASS_UPDATE_PUBLIC_KEY_FILE = $publicKey
. (Join-Path $PSScriptRoot 'video-booth-release.ps1')
Invoke-VideoBoothSigningTool -Dotnet $Dotnet -SigningArguments @('verify-archive', $officialManifest, $officialSig, $version, $classroomZip)
$receiverExe = Join-Path $dist 'receiver/ICeClass.exe'
$teacherExe = Join-Path $dist 'desktop/ICeClass.Desktop.exe'
foreach ($exe in @($receiverExe, $teacherExe)) {
    if (([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion -split '\.')[0..2] -join '.' -ne $version) {
        throw "客户端版本与离线资产不一致：$([IO.Path]::GetFileName($exe))"
    }
}
$boothArchive = Join-Path $dist 'receiver/VoiceResources/VideoBooth.zip'
$boothReceipt = Join-Path $dist 'receiver/VideoBooth.json'
$booth = Read-VideoBoothBuildManifest $boothArchive $boothReceipt $Dotnet
$boothVersion = ([xml](Get-Content -LiteralPath (Join-Path $repo 'plugins/VideoBooth/ICeClass.VideoBooth.csproj') -Raw)).Project.PropertyGroup.Version
if (!$boothVersion -or $booth.version -ne $boothVersion) { throw "便携包要求 VideoBooth $boothVersion。" }
$plugin = [IO.Compression.ZipFile]::OpenRead($boothArchive)
try {
    $settings = [IO.StreamReader]::new($plugin.GetEntry('online-service.json').Open())
    try {
        if (($settings.ReadToEnd() | ConvertFrom-Json).url -cne 'https://iceclass.icecreamchat.top/videobooth-connect') {
            throw '展台在线服务地址不符。'
        }
    } finally { $settings.Dispose() }
} finally { $plugin.Dispose() }

Add-Type -TypeDefinition @'
using System.Security.Cryptography;
public static class ICeClassUsbReceipt {
    public static byte[] Sign(byte[] key, string pem, byte[] document) {
        using var signer = RSA.Create();
        signer.ImportPkcs8PrivateKey(key, out var consumed);
        if (consumed != key.Length) throw new CryptographicException("Invalid release signing key length.");
        using var verifier = RSA.Create();
        verifier.ImportFromPem(pem);
        var signature = signer.SignData(document, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (!verifier.VerifyData(document, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new CryptographicException("The signing key does not match the project release key.");
        return signature;
    }
}
'@

$name = 'ICeClass-公开课U盘便携版'
$package = Join-Path $output $name
$app = Join-Path $package 'App'
$classroom = Join-Path $app 'Classroom'
$desktop = Join-Path $app 'Desktop'
$paper = Join-Path $package '备用纸卡PDF'
$portableData = Join-Path $package 'PortableData'
foreach ($directory in @($classroom, $desktop, $paper, $portableData)) { [void][IO.Directory]::CreateDirectory($directory) }
$zip = [IO.Compression.ZipFile]::OpenRead($classroomZip)
try {
    Copy-ZipFile ($zip.GetEntry('ICeClass/教室端/WebView2-x64.cab')) (Join-Path $classroom 'WebView2-x64.cab')
    foreach ($count in 2,40,60) {
        $pdf = "通用纸卡-1-$count.pdf"
        Copy-ZipFile ($zip.GetEntry("ICeClass/纸卡/$pdf")) (Join-Path $paper $pdf)
    }
} finally { $zip.Dispose() }
# build-classroom.ps1 embeds these manifests. The official archive's TTS compression can differ.
Copy-PreparedVoice (Join-Path $repo 'Receiver/Assets/Voice') (Join-Path $classroom 'VoiceResources')
Copy-Item -LiteralPath $receiverExe,$boothReceipt,([IO.Path]::ChangeExtension($boothReceipt, '.sig')) -Destination $classroom
Copy-Item -LiteralPath $boothArchive -Destination (Join-Path $classroom 'VoiceResources/VideoBooth.zip')
Copy-Item -LiteralPath $teacherExe -Destination $desktop
foreach ($directory in @($classroom,$desktop)) {
    [IO.File]::WriteAllText((Join-Path $directory 'portable-only.txt'), '请从便携包根目录的 CMD 入口启动。' + [Environment]::NewLine)
}
[IO.File]::WriteAllText((Join-Path $classroom 'cloud-url.txt'), "https://iceclass.icecreamchat.top`n", $utf8)
$templates = Join-Path $PSScriptRoot 'usb-portable'
foreach ($entry in '启动公开课教室端.cmd','结束并清理本机痕迹.cmd','启动教师工作台（可选）.cmd','公开课现场速查卡.txt') {
    Copy-Item -LiteralPath (Join-Path $templates $entry) -Destination $package
}
Copy-Item -LiteralPath (Join-Path $templates 'portable.ps1') -Destination $app
[IO.File]::WriteAllText((Join-Path $portableData '说明.txt'),
    "下课运行清理入口后，便携日志和需要保留的纸卡课堂记录会存到此处。导出只供授课人妥善保管。`r`n")

$files = @(Get-ChildItem -LiteralPath $package -Recurse -Force -File | Sort-Object FullName | ForEach-Object {
    if ($_.Length -ge 4GB -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $_.LinkType -eq 'HardLink' -or
        $_.Name -in @('config.json','.env') -or $_.Extension -in @('.log','.dpapi','.pem','.pfx','.key','.db','.sqlite')) {
        throw "便携包发现不允许的文件：$($_.Name)"
    }
    Get-FileRecord $_.FullName ([IO.Path]::GetRelativePath($package, $_.FullName).Replace('\','/'))
})
$fileManifest = Join-Path $package 'portable-files.json'
Write-Receipt $fileManifest ([ordered]@{ schema = 1; purpose = 'iceclass-usb-portable-files'; version = $version; files = $files })
Invoke-VideoBoothSigningTool -Dotnet $Dotnet -SigningArguments @('verify-manifest', $fileManifest, [IO.Path]::ChangeExtension($fileManifest, '.sig'))
$archive = Join-Path $output "$release-USB-Portable.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($package, $archive, [IO.Compression.CompressionLevel]::Optimal, $true)
$signedArchive = Get-FileRecord $archive ([IO.Path]::GetFileName($archive))
if ($signedArchive.size -ge 4GB) { throw 'ZIP 超过 FAT32 单文件大小上限。' }
$archiveReceipt = Join-Path $output "$release-USB-Portable-archives.json"
Write-Receipt $archiveReceipt ([ordered]@{ schema = 1; purpose = 'iceclass-install-archives'; version = $version; files = @($signedArchive) })
Invoke-VideoBoothSigningTool -Dotnet $Dotnet -SigningArguments @('verify-archive', $archiveReceipt, [IO.Path]::ChangeExtension($archiveReceipt, '.sig'), $version, $archive)
$lines = @("$($signedArchive.sha256)  $($signedArchive.name)") + @($files | ForEach-Object { "$($_.sha256)  $name/$($_.name)" })
[IO.File]::WriteAllLines((Join-Path $output 'SHA256SUMS.txt'), [string[]]$lines, $utf8)
Write-Host "U 盘便携包：$package"
