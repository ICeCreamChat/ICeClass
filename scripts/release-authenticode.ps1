[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Check', 'Sign', 'Verify')][string]$Operation,
    [Parameter(Position = 0, ValueFromRemainingArguments)][string[]]$Executable
)
$ErrorActionPreference = 'Stop'

$publisher = $env:ICECLASS_AUTHENTICODE_PUBLISHER
if ([string]::IsNullOrWhiteSpace($publisher)) {
    throw 'Configure ICECLASS_AUTHENTICODE_PUBLISHER with the approved full certificate subject.'
}
$sdk = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe'
if (-not (Test-Path -LiteralPath $sdk -PathType Leaf)) {
    throw 'Install the x64 SignTool from Windows SDK 10.0.26100.0 in its standard Windows Kits directory.'
}

function Invoke-SdkSignTool([string[]]$ToolArguments, [string]$Failure) {
    # Keep SDK/provider diagnostics out of logs and handle warnings (exit 2) as failures.
    $ErrorActionPreference = 'Continue'
    $PSNativeCommandUseErrorActionPreference = $false
    $output = & $sdk @ToolArguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$Failure (SignTool exit $LASTEXITCODE)." }
    return $output
}

function Assert-ProgramSignature([string]$Path) {
    $output = Invoke-SdkSignTool @('verify', '/pa', '/all', '/tw', $Path) "Windows could not verify the signature and timestamp of $Path"
    # The locked SDK's /all table reports the file digest and the timestamp protocol.
    $rows = @($output | Where-Object { $_ -match '^\s*\d+\s+\S+' })
    if ($rows.Count -ne 1 -or $rows[0] -cnotmatch '^\s*0\s+sha256\s+RFC3161\s*$') {
        throw "Expected one embedded SHA256 signature with a verified RFC 3161 timestamp: $Path"
    }
    $signature = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        -not $signature.TimeStamperCertificate -or $signature.SignerCertificate.Subject -cne $publisher) {
        throw "The embedded signature, timestamp, or approved publisher did not match: $Path"
    }
}

if ($Operation -ne 'Check' -and -not $Executable) { throw 'Supply at least one executable.' }
$programs = foreach ($path in $Executable) {
    $file = Get-Item -LiteralPath $path
    if ($file -isnot [IO.FileInfo] -or $file.Extension -ine '.exe') { throw "Expected an EXE: $path" }
    $file.FullName
}
if ($Operation -eq 'Verify') {
    foreach ($path in $programs) { Assert-ProgramSignature $path }
    return
}

$thumbprint = $env:ICECLASS_AUTHENTICODE_THUMBPRINT
$endpoint = $env:ICECLASS_AUTHENTICODE_ENDPOINT
$account = $env:ICECLASS_AUTHENTICODE_ACCOUNT
$profile = $env:ICECLASS_AUTHENTICODE_PROFILE
if ($thumbprint) {
    if ($endpoint -or $account -or $profile) { throw 'Choose either the certificate store or Azure Artifact Signing.' }
    if ($thumbprint -cnotmatch '^[0-9A-Fa-f]{40}$') {
        throw 'ICECLASS_AUTHENTICODE_THUMBPRINT must be the 40-digit thumbprint of the CurrentUser\My certificate.'
    }
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumbprint" -ErrorAction SilentlyContinue
    if (-not $certificate -or -not $certificate.HasPrivateKey -or $certificate.Subject -cne $publisher) {
        throw 'The configured CurrentUser\My certificate must match the approved publisher and have a signing key available.'
    }
    $timestamp = $env:ICECLASS_AUTHENTICODE_TIMESTAMP_URL
    $uri = $null
    if (-not [Uri]::TryCreate($timestamp, [UriKind]::Absolute, [ref]$uri) -or
        $uri.Scheme -ne 'https' -or -not $uri.Host -or $uri.UserInfo -or $uri.Query -or $uri.Fragment) {
        throw 'Configure ICECLASS_AUTHENTICODE_TIMESTAMP_URL with an HTTPS RFC 3161 endpoint.'
    }
    $timestamp = $uri.AbsoluteUri
} else {
    if ($endpoint -cnotmatch '^https://[a-z0-9]+\.codesigning\.azure\.net/?$' -or
        [string]::IsNullOrWhiteSpace($account) -or [string]::IsNullOrWhiteSpace($profile)) {
        throw 'Configure ICECLASS_AUTHENTICODE_ENDPOINT, ICECLASS_AUTHENTICODE_ACCOUNT and ICECLASS_AUTHENTICODE_PROFILE for Azure, or ICECLASS_AUTHENTICODE_THUMBPRINT for the certificate store.'
    }
    $timestamp = 'http://timestamp.acs.microsoft.com'
}
if ($Operation -eq 'Check') { return }

$temporary = $null
try {
    if ($thumbprint) {
        $providerArguments = @('/s', 'My', '/sha1', $thumbprint)
    } else {
        $temporaryRoot = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName
        $temporary = (New-Item -ItemType Directory -Path (Join-Path $temporaryRoot ('iceclass-authenticode-' + [Guid]::NewGuid().ToString('N')))).FullName
        # This client targets the same .NET 8 runtime already installed for the release build.
        $package = Join-Path $temporary 'artifact-signing.zip'
        Invoke-WebRequest -UseBasicParsing -Uri 'https://api.nuget.org/v3-flatcontainer/microsoft.artifactsigning.client/1.0.146/microsoft.artifactsigning.client.1.0.146.nupkg' -OutFile $package
        if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ine '7761e5d8f31e54b764da21d33cd8b0a2940e1b05526c7dfcb5e94b0431426f70') {
            throw 'Microsoft.ArtifactSigning.Client failed the locked SHA256 check.'
        }
        Expand-Archive -LiteralPath $package -DestinationPath $temporary
        $metadata = Join-Path $temporary 'metadata.json'
        @{
            Endpoint = $endpoint
            CodeSigningAccountName = $account
            CertificateProfileName = $profile
            ExcludeCredentials = @(
                'EnvironmentCredential', 'WorkloadIdentityCredential', 'ManagedIdentityCredential',
                'SharedTokenCacheCredential', 'VisualStudioCredential', 'VisualStudioCodeCredential',
                'AzurePowerShellCredential', 'AzureDeveloperCliCredential', 'InteractiveBrowserCredential', 'BrokerCredential'
            )
        } | ConvertTo-Json | Set-Content -LiteralPath $metadata -Encoding Ascii
        $providerArguments = @('/dlib', (Join-Path $temporary 'bin\x64\Azure.CodeSigning.Dlib.dll'), '/dmdf', $metadata)
    }
    foreach ($path in $programs) {
        $arguments = @('sign', '/fd', 'SHA256', '/tr', $timestamp, '/td', 'SHA256') + $providerArguments + @($path)
        Invoke-SdkSignTool $arguments "Signing failed for $path; check signing credential access and the timestamp service" | Out-Null
        Assert-ProgramSignature $path
        Write-Host "Verified Authenticode: $path"
    }
} finally {
    if ($temporary) {
        $directory = Get-Item -LiteralPath $temporary
        if ($directory.Parent.FullName -ine $temporaryRoot -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The Authenticode temporary directory changed. Cleanup stopped.'
        }
        Remove-Item -LiteralPath $directory.FullName -Recurse
    }
}
