#Requires -Version 7.0
param([string]$Dotnet = '')

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../../Receiver/Receiver.csproj' -Resolve
if (!$Dotnet) {
    $Dotnet = Join-Path $PSScriptRoot '../../.tools/desktop-sdk/runtime/dotnet.exe'
    if (!(Test-Path -LiteralPath $Dotnet -PathType Leaf)) { $Dotnet = (Get-Command dotnet).Source }
}
$Dotnet = (Get-Command $Dotnet).Source
$root = Join-Path ([IO.Path]::GetTempPath()) ('ICeClass-receiver-startup-' + [guid]::NewGuid().ToString('N'))
$install = Join-Path $root 'install'
$updates = Join-Path $install '.updates'
New-Item -ItemType Directory -Path $updates | Out-Null
Write-Host "Isolated Receiver fixture: $root"

# Build the real entry point with separate Windows folder paths, mutex and activation pipe.
@'
<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)' == 'Receiver'">
    <Compile Include="$(MSBuildThisFileDirectory)StartupIsolation.cs" />
  </ItemGroup>
</Project>
'@ | Set-Content -LiteralPath (Join-Path $root 'StartupIsolation.targets') -Encoding utf8
@'
global using Environment = StartupEnvironment;
global using Mutex = StartupMutex;
using SystemEnvironment = System.Environment;
using Folder = System.Environment.SpecialFolder;

internal static class StartupEnvironment
{
    private static readonly string Root = Path.GetFullPath(SystemEnvironment.GetEnvironmentVariable("ICECLASS_RECEIVER_TEST_ROOT")!);
    internal static class SpecialFolder
    {
        internal const Folder DesktopDirectory = Folder.DesktopDirectory, LocalApplicationData = Folder.LocalApplicationData,
            MyDocuments = Folder.MyDocuments, MyMusic = Folder.MyMusic, MyPictures = Folder.MyPictures, MyVideos = Folder.MyVideos,
            ProgramFiles = Folder.ProgramFiles, ProgramFilesX86 = Folder.ProgramFilesX86, System = Folder.System,
            UserProfile = Folder.UserProfile, Windows = Folder.Windows;
    }
    internal static string GetFolderPath(Folder folder) => folder switch
    {
        Folder.LocalApplicationData => Path.Combine(Root, "local"),
        Folder.DesktopDirectory => Path.Combine(Root, "desktop"),
        Folder.UserProfile => Root,
        _ => SystemEnvironment.GetFolderPath(folder)
    };
    internal static string UserName => Path.GetFileName(Root);
    internal static string MachineName => SystemEnvironment.MachineName;
    internal static int ExitCode { get => SystemEnvironment.ExitCode; set => SystemEnvironment.ExitCode = value; }
    internal static int ProcessId => SystemEnvironment.ProcessId;
    internal static string? ProcessPath => SystemEnvironment.ProcessPath;
    internal static int ProcessorCount => SystemEnvironment.ProcessorCount;
    internal static string NewLine => SystemEnvironment.NewLine;
    internal static string SystemDirectory => SystemEnvironment.SystemDirectory;
    internal static long TickCount64 => SystemEnvironment.TickCount64;
    internal static long WorkingSet => SystemEnvironment.WorkingSet;
    internal static Version Version => SystemEnvironment.Version;
    internal static string[] GetCommandLineArgs() => SystemEnvironment.GetCommandLineArgs();
    internal static string? GetEnvironmentVariable(string key) => SystemEnvironment.GetEnvironmentVariable(key);
    internal static void SetEnvironmentVariable(string key, string? value) => SystemEnvironment.SetEnvironmentVariable(key, value);
    internal static string ExpandEnvironmentVariables(string value) => SystemEnvironment.ExpandEnvironmentVariables(value);
}

internal sealed class StartupMutex(bool owned, string name) : IDisposable
{
    private readonly System.Threading.Mutex _inner = new(owned, name + "." + StartupEnvironment.UserName);
    internal bool WaitOne(int milliseconds) => _inner.WaitOne(milliseconds);
    internal void ReleaseMutex() => _inner.ReleaseMutex();
    public void Dispose() => _inner.Dispose();
}
'@ | Set-Content -LiteralPath (Join-Path $root 'StartupIsolation.cs') -Encoding utf8

& $Dotnet build $project -c Release -p:EmbedVoiceResources=false --artifacts-path (Join-Path $root 'build') `
    -o $install "-p:CustomAfterMicrosoftCommonTargets=$(Join-Path $root 'StartupIsolation.targets')" --nologo
if ($LASTEXITCODE -ne 0) { throw 'Isolated Receiver fixture did not build.' }

function Start-Receiver([string[]]$Launch, [switch]$WithoutRuntime) {
    $start = [Diagnostics.ProcessStartInfo]::new($Dotnet)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $install
    $start.Environment['ICECLASS_RECEIVER_TEST_ROOT'] = $root
    $null = $start.Environment.Remove('ICECLASS_PORTABLE_ROOT')
    $null = $start.Environment.Remove('ICECLASS_ACCEPTANCE_PROFILE')
    if ($WithoutRuntime) { $start.Environment['WEBVIEW2_BROWSER_EXECUTABLE_FOLDER'] = Join-Path $root 'missing-webview2' }
    $start.ArgumentList.Add((Join-Path $install 'ICeClass.dll'))
    foreach ($argument in $Launch) { $start.ArgumentList.Add($argument) }
    [Diagnostics.Process]::Start($start)
}

function Stop-Receiver([Diagnostics.Process]$Process) {
    try {
        if (!$Process.HasExited) {
            $Process.Kill($true)
            if (!$Process.WaitForExit(5000)) { throw 'The isolated Receiver fixture did not stop.' }
        }
    } finally { $Process.Dispose() }
}

function Wait-For([Diagnostics.Process]$Process, [string]$Description, [scriptblock]$Condition) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($Process.HasExited) { throw "$Description (client exited $($Process.ExitCode)). Inspect $root." }
        if (& $Condition) { return }
        Start-Sleep -Milliseconds 100
    } while ($elapsed.Elapsed.TotalSeconds -lt 35)
    throw "$Description (timed out). Inspect $root."
}

$port = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$port.Start()
$endpoint = 'http://127.0.0.1:' + $port.LocalEndpoint.Port
$port.Stop()
$binding = @{ Endpoint = $endpoint; DeviceId = 'fixture'; DeviceToken = 'fixture-token'; ClassId = 'fixture'; ClassName = 'Fixture'; StartWithWindows = $false }
$config = Join-Path $install 'config.json'
$originalBinding = $binding | ConvertTo-Json
$originalBinding | Set-Content -LiteralPath $config -NoNewline -Encoding utf8
$endpoint | Set-Content -LiteralPath (Join-Path $install 'cloud-url.txt') -Encoding utf8
$log = Join-Path $root 'local/ICeClass/logs/receiver.log'
$legacy = Join-Path $updates 'installed-fixture.ok'
$incremental = Join-Path $updates 'incremental-started.ok'
$healthy = Join-Path $updates 'incremental-healthy.ok'

$client = Start-Receiver @("--update-marker=$legacy")
try {
    Wait-For $client 'Standalone confirmation with school offline' { Test-Path -LiteralPath $legacy }
    $school = [Net.HttpListener]::new()
    try {
        $school.Prefixes.Add($endpoint + '/')
        $school.Start()
        $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(20))
        try {
            do {
                $request = $school.GetContextAsync().WaitAsync($deadline.Token).GetAwaiter().GetResult()
                if (!$request.Request.IsWebSocketRequest) { $request.Response.StatusCode = 503; $request.Response.Close() }
            } until ($request.Request.IsWebSocketRequest)
            if ($request.Request.Url.AbsolutePath -ne '/ws/device' -or $request.Request.QueryString['deviceId'] -ne 'fixture' -or
                $request.Request.Headers['Authorization'] -ne 'Bearer fixture-token') { throw 'Reconnect lost the original binding.' }
            $socket = $request.AcceptWebSocketAsync([NullString]::Value).GetAwaiter().GetResult().WebSocket
            $socket.Dispose()
        } finally { $deadline.Dispose() }
    } finally { $school.Close() }
    if ((Get-Content -LiteralPath $config -Raw) -cne $originalBinding) { throw 'The original binding changed.' }
    Write-Host 'PASS bound home confirms offline with the standalone marker and reconnects with the old binding'
} finally { Stop-Receiver $client }

$client = Start-Receiver @('--background', '--incremental-update-started')
try {
    Wait-For $client 'Legacy incremental marker from background startup' {
        (Test-Path -LiteralPath $incremental) -and ([IO.File]::ReadAllText($incremental) -ceq 'started')
    }
    Write-Host 'PASS background startup writes the legacy incremental marker'
} finally { Stop-Receiver $client }

$portable = Join-Path $root ('local/Temp/ICeClass-USB-' + [guid]::NewGuid().ToString('N'))
$portableConfig = Join-Path $portable 'Receiver/config.json'
New-Item -ItemType Directory -Path (Split-Path -Parent $portableConfig) | Out-Null
$portableBinding = $originalBinding | ConvertFrom-Json
$portableBinding.DeviceId = 'portable-fixture'
$portableBinding | ConvertTo-Json | Set-Content -LiteralPath $portableConfig -Encoding utf8
$portableKey = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
    [Text.Encoding]::UTF8.GetBytes("${endpoint}`nportable-fixture`nfixture"))).Substring(0, 24)
$client = Start-Receiver @('--portable', $portable, '--background')
try {
    Wait-For $client 'Portable classroom creates its own data store' {
        Test-Path -LiteralPath (Join-Path $portable "CardQuiz/$portableKey/sessions") -PathType Container
    }
    if (Test-Path -LiteralPath (Join-Path $root "local/ICeClass/CardQuiz/$portableKey")) {
        throw 'Portable classroom wrote to the normal user data root.'
    }
    if ((Get-Content -LiteralPath $config -Raw) -cne $originalBinding) { throw 'Portable classroom changed the original binding.' }
    $exitRequest = Start-Receiver @('--portable', $portable, '--portable-exit')
    try {
        if (!$exitRequest.WaitForExit(5000) -or $exitRequest.ExitCode -ne 0) { throw 'Portable exit request failed.' }
    } finally { Stop-Receiver $exitRequest }
    if (!$client.WaitForExit(10000) -or $client.ExitCode -ne 0) { throw 'Portable classroom did not exit cleanly.' }
    Write-Host 'PASS portable startup redirects classroom data and exits through its isolated activation pipe'
} finally { Stop-Receiver $client }

$binding.DeviceId = 'alternate'
$paperBinding = Join-Path $root 'alternate binding.json'
$binding | ConvertTo-Json | Set-Content -LiteralPath $paperBinding -Encoding utf8
$assetRoot = Get-ChildItem -LiteralPath (Join-Path $root 'local/ICeClass/ReadingAssets') -Directory | Where-Object {
    Test-Path -LiteralPath (Join-Path $_.FullName '.complete')
} | Select-Object -ExpandProperty FullName -First 1
$paperJs = Join-Path $assetRoot 'card-quiz/classroom.js'
$originalPaper = [IO.File]::ReadAllText($paperJs)
[IO.File]::WriteAllText($paperJs, "setTimeout(() => {`n$originalPaper`n}, 5000);")
$attempt = [guid]::NewGuid().ToString('N')
$client = Start-Receiver @('--paper-classroom', $paperBinding, '--incremental-update-started', "--update-marker=incremental-$attempt")
try {
    $key = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("$endpoint`nalternate`nfixture"))).Substring(0, 24)
    $sessions = Join-Path $install "CardQuizData/$key/sessions"
    Wait-For $client 'Isolated paper classroom local store' { Test-Path -LiteralPath $sessions -PathType Container }
    Start-Sleep -Seconds 1
    $current = "${attempt}:$($client.Id)"
    if ([IO.File]::ReadAllText($incremental) -ceq $current) { throw 'The paper classroom confirmed before reading local records.' }
    Wait-For $client 'Isolated paper classroom local bridge' { [IO.File]::ReadAllText($incremental) -ceq $current }
    Wait-For $client 'Isolated paper classroom local health' { (Test-Path -LiteralPath $healthy) -and ([IO.File]::ReadAllText($healthy) -ceq $current) }
    Write-Host 'PASS paper classroom reads local records and confirms startup and health offline'
} finally { Stop-Receiver $client; [IO.File]::WriteAllText($paperJs, $originalPaper) }

$degraded = Join-Path $updates 'started-without-webview.ok'
$client = Start-Receiver @("--update-marker=$degraded") -WithoutRuntime
try {
    Wait-For $client 'Native startup with unavailable WebView2' { Test-Path -LiteralPath $degraded }
    if ((Get-Content -LiteralPath $log -Raw) -notmatch 'Open classroom home failed: .*RuntimeException') { throw 'The WebView2 failure fixture did not take effect.' }
    Write-Host 'PASS missing optional WebView2 retains the native startup path'
} finally { Stop-Receiver $client }

'throw new Error("Broken local bridge fixture");' | Set-Content -LiteralPath (Join-Path $assetRoot 'homework/classroom/home.js') -Encoding utf8
$failed = Join-Path $updates 'failed-fixture.ok'
$client = Start-Receiver @("--update-marker=$failed")
try {
    Wait-For $client 'Startup timeout from broken local bridge' { (Get-Content -LiteralPath $log -Raw).Contains('Could not confirm classroom update startup') }
    if (Test-Path -LiteralPath $failed) { throw 'The broken local bridge was confirmed.' }
    Write-Host 'PASS a local bridge that never becomes ready leaves the rollback marker absent'
} finally { Stop-Receiver $client }

[IO.File]::Move($config, "$config.fixture")
$fresh = Join-Path $updates 'fresh-fixture.ok'
$client = Start-Receiver @("--update-marker=$fresh")
try {
    Wait-For $client 'First installation using native enrollment' { Test-Path -LiteralPath $fresh }
    Write-Host 'PASS a genuinely unbound installation confirms after opening native enrollment'
} finally { Stop-Receiver $client }

'{incomplete' | Set-Content -LiteralPath $config -Encoding utf8 -NoNewline
$client = Start-Receiver @("--update-marker=$failed")
try {
    Wait-For $client 'Unverified binding reaching the local readiness check' { (Get-Content -LiteralPath $log -Raw).Contains('Classroom update did not reach local readiness.') }
    if ((Test-Path -LiteralPath $failed) -or [IO.File]::ReadAllText($config) -cne '{incomplete') { throw 'The unreadable binding was confirmed or changed.' }
    Write-Host 'PASS an unreadable binding is preserved and cannot confirm through enrollment'
} finally { Stop-Receiver $client }
