using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ICeClass.Updates;

internal static class UpdateInstaller
{
    private const int MaxPendingBytes = 512 * 1024;
    private const string ConfirmationFlag = "--incremental-update-started";
    private const string AttemptPrefix = "--update-marker=incremental-";

    internal static string QuoteArguments(IEnumerable<string> arguments) => string.Join(" ", arguments.Select(value =>
    {
        var quoted = new StringBuilder("\""); var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            quoted.Append('\\', character == '"' ? slashes * 2 + 1 : slashes).Append(character); slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }));

    internal static void SavePending(string installDirectory, PreparedUpdate update, string currentVersion, UpdateTrust? trust = null)
    {
        trust ??= UpdateTrust.Pinned;
        ValidateMetadata(update, installDirectory, update.ExecutableName, trust);
        var version = IncrementalUpdates.ParseVersion(update.Version);
        if (version <= IncrementalUpdates.ParseVersion(currentVersion)) throw new UpdateTrustException("更新版本必须高于当前运行版本。");
        var path = IncrementalUpdates.SafePath(installDirectory, ".updates/pending.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var guard = TryLock(installDirectory) ?? throw new IOException("另一个更新正在安装，请稍后重新检查。");
        PreparedUpdate? previous;
        try { previous = ReadPending(installDirectory, update.ExecutableName, currentVersion, trust)?.Plan; }
        catch (UpdateTrustException) { previous = null; } // Invalid pending was already isolated.
        if (previous is not null && previous.SignedManifest != update.SignedManifest && IncrementalUpdates.ParseVersion(previous.Version) >= version)
            throw new UpdateTrustException("已有同版或更新的已验证更新等待安装。");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(update, IncrementalUpdates.Json);
        if (bytes.Length > MaxPendingBytes) throw new InvalidDataException("本机更新计划过大。");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".next";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    internal static PreparedUpdate? LoadPending(string installDirectory, string executableName, string currentVersion, UpdateTrust? trust = null)
    {
        if (!File.Exists(IncrementalUpdates.SafePath(installDirectory, ".updates/pending.json"))) return null;
        using var guard = TryLock(installDirectory);
        return guard is null ? null : ReadPending(installDirectory, executableName, currentVersion, trust ?? UpdateTrust.Pinned)?.Plan;
    }

    private static FileStream? TryLock(string installDirectory)
    {
        var path = IncrementalUpdates.SafePath(installDirectory, ".updates/install.lock");
        try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private static (PreparedUpdate Plan, string Digest)? ReadPending(string installDirectory, string executableName, string currentVersion, UpdateTrust trust)
    {
        var path = IncrementalUpdates.SafePath(installDirectory, ".updates/pending.json");
        if (!File.Exists(path)) return null;
        var current = IncrementalUpdates.ParseVersion(currentVersion);
        try
        {
            byte[] bytes;
            using (var file = File.OpenRead(path))
            {
                if (file.Length is < 1 or > MaxPendingBytes) throw new InvalidDataException("本机更新计划大小无效。");
                bytes = new byte[(int)file.Length];
                file.ReadExactly(bytes);
            }
            var update = JsonSerializer.Deserialize<PreparedUpdate>(bytes, IncrementalUpdates.Json);
            if (update is null || !IncrementalUpdates.TryVersion(update.Version, out var version)) throw new InvalidDataException("本机更新计划无效。");
            if (version <= current) { File.Delete(path); return null; }
            ValidateMetadata(update, installDirectory, executableName, trust);
            return (update, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or UpdateTrustException or ArgumentException or NotSupportedException)
        {
            var message = error is UpdateTrustException ? error.Message : "本机待安装更新无效。请重新检查更新。";
            var rejected = IncrementalUpdates.SafePath(installDirectory, ".updates/rejected-pending.json");
            File.Move(path, rejected, true);
            File.WriteAllText(IncrementalUpdates.SafePath(installDirectory, ".updates/last-error.txt"), message);
            throw new UpdateTrustException(message);
        }
    }

    private static void ValidateMetadata(PreparedUpdate update, string installDirectory, string executableName, UpdateTrust trust)
    {
        var manifest = trust.Verify(update.SignedManifest, update.Signature, executableName);
        if (update.ExecutableName != executableName || update.Version != manifest.Version || update.Files is null || update.Files.Count != manifest.Files.Count)
            throw new UpdateTrustException("本机待安装更新与发布签名不一致。请重新检查更新。");
        var updateRoot = IncrementalUpdates.SafePath(installDirectory, ".updates") + Path.DirectorySeparatorChar;
        foreach (var (file, signed) in update.Files.Zip(manifest.Files))
        {
            if (file is null || file.Path != signed.Path || !IncrementalUpdates.MatchesReleaseFile(file.Size, file.Sha256, signed.Size, signed.Sha256))
                throw new UpdateTrustException("本机待安装文件与发布签名不一致。请重新检查更新。");
            IncrementalUpdates.TargetPath(installDirectory, file.Path);
            if (file.StagedPath is { } stage)
            {
                if (!Path.IsPathFullyQualified(stage) || !Path.GetFullPath(stage).StartsWith(updateRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("暂存更新不在本机更新目录。");
                IncrementalUpdates.SafePath(updateRoot, Path.GetRelativePath(updateRoot, stage));
            }
        }
    }

    internal static async Task ValidateAsync(PreparedUpdate update, string installDirectory, string executableName, CancellationToken token, UpdateTrust? trust = null)
    {
        ValidateMetadata(update, installDirectory, executableName, trust ?? UpdateTrust.Pinned);
        foreach (var file in update.Files)
            if (!await IncrementalUpdates.MatchesAsync(file.StagedPath ?? IncrementalUpdates.TargetPath(installDirectory, file.Path), file.Size, file.Sha256, token))
                throw new InvalidDataException("暂存或复用的更新文件已变化，请重新检查更新。");
    }

    internal static bool IsUpdateLaunch => Environment.GetCommandLineArgs().Contains(ConfirmationFlag);

    internal static bool TryLaunchPending(string installDirectory, string executableName, string restartArguments, string currentVersion, UpdateTrust? trust = null)
    {
        var directory = IncrementalUpdates.SafePath(installDirectory, ".updates");
        if (!Directory.Exists(directory)) return false;
        using var guard = TryLock(installDirectory);
        if (guard is null) return true;
        string? digest;
        try
        {
            digest = File.Exists(IncrementalUpdates.SafePath(installDirectory, ".updates/applying.json")) ? "recovery" :
                ReadPending(installDirectory, executableName, currentVersion, trust ?? UpdateTrust.Pinned)?.Digest;
        }
        catch (UpdateTrustException) { return false; } // ReadPending records the rejection and leaves the application usable.
        if (digest is null) return false;
        // The helper receives the digest of the exact pending bytes authenticated above.
        var script = IncrementalUpdates.SafePath(installDirectory, ".updates/apply-incremental-update.ps1");
        Directory.CreateDirectory(directory);
        File.WriteAllText(script, ApplyScript, new UTF8Encoding(true));
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var process = new ProcessStartInfo(powershell) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        // Windows PowerShell must discover its own modules even if the client inherited a PowerShell 7 environment.
        process.Environment.Remove("PSModulePath");
        var encoded = "b64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(restartArguments));
        foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, Environment.ProcessId.ToString(), Path.GetFullPath(installDirectory), executableName, digest, encoded }) process.ArgumentList.Add(arg);
        using var started = Process.Start(process);
        return started is not null;
    }
    internal static async Task ConfirmLaunchAsync(string installDirectory, Func<Task<bool>> stillReady, CancellationToken token)
    {
        if (!IsUpdateLaunch) return;
        var argument = Environment.GetCommandLineArgs().FirstOrDefault(value => value.StartsWith(AttemptPrefix, StringComparison.Ordinal));
        var attempt = argument?[AttemptPrefix.Length..];
        if (attempt is not null && !Guid.TryParseExact(attempt, "N", out _)) return;
        // Old helpers expect the original marker when they launch the first signed-capable client.
        var marker = attempt is null ? "started" : FormattableString.Invariant($"{attempt}:{Environment.ProcessId}");
        WriteMarker("incremental-started");
        if (attempt is null) return;

        // Let the UI thread and the initialized surface handle work before committing the replacement.
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        if (await stillReady()) WriteMarker("incremental-healthy");

        void WriteMarker(string name)
        {
            var path = IncrementalUpdates.SafePath(installDirectory, $".updates/{name}.ok");
            var temporary = IncrementalUpdates.SafePath(installDirectory, $".updates/{name}.next");
            File.WriteAllText(temporary, marker);
            File.Move(temporary, path, true);
        }
    }

    internal const string ApplyScript = """
param([int]$OldProcessId,[string]$InstallDirectory,[string]$ExecutableName,[string]$ExpectedPendingDigest,[string]$EncodedRestartArguments)
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')+'\'
$updates=Join-Path $root '.updates'
$pending=Join-Path $updates 'pending.json'
$applying=Join-Path $updates 'applying.json'
$journal=Join-Path $updates 'install-journal.json'
$marker=Join-Path $updates 'incremental-started.ok'
$health=Join-Path $updates 'incremental-healthy.ok'
$resume=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($EncodedRestartArguments.Substring(4)))
$attempt=[Guid]::NewGuid().ToString('N')
$changes=@()
$newProcess=$null
$guard=$null
$oldExited=$false
$committed=$false
function Resolve-Safe([string]$relative){
  $resolved=[IO.Path]::GetFullPath((Join-Path $root $relative))
  if(-not $resolved.StartsWith($root,[StringComparison]::OrdinalIgnoreCase)){throw 'Update path escaped installation.'}
  $probe=$resolved
  while($probe -and $probe.Length -ge ($root.Length-1)){
    if((Test-Path -LiteralPath $probe) -and ((Get-Item -LiteralPath $probe -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Update path is a link.'}
    $probe=Split-Path -Parent $probe
  }
  return $resolved
}
$directLaunch=Test-Path -LiteralPath (Join-Path $root 'Resources') -PathType Container
function Resolve-Target([string]$relative){
  if($directLaunch -and $relative.StartsWith('VoiceResources/',[StringComparison]::Ordinal)){
    return Resolve-Safe ('Resources/'+$relative)
  }
  return Resolve-Safe $relative
}
function Assert-Target([string]$relative){
  if($relative -eq $ExecutableName){return}
  if($ExecutableName -ne 'ICeClass.exe' -or $relative -notmatch '^VoiceResources/[A-Za-z0-9_./-]+$'){throw 'Invalid update destination.'}
  foreach($part in $relative.Split('/')){
    if(-not $part -or $part -eq '.' -or $part -eq '..' -or $part.EndsWith('.') -or $part -match '^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)'){throw 'Invalid update destination.'}
  }
}
function Start-App([bool]$confirm){
  $arguments=($resume+$(if($confirm){' --incremental-update-started --update-marker=incremental-'+$attempt}else{''})).Trim()
  $program=Resolve-Safe $ExecutableName
  if($arguments){return Start-Process -FilePath $program -ArgumentList $arguments -WorkingDirectory $root -WindowStyle Hidden -PassThru}
  return Start-Process -FilePath $program -WorkingDirectory $root -WindowStyle Hidden -PassThru
}
function Assert-Content([string]$path,$file){
  if((Get-Item -LiteralPath $path).Length -ne $file.size -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $file.sha256){
    throw 'Prepared update failed verification.'
  }
}
function Restore-Previous {
  if(Test-Path -LiteralPath $journal){
    $parsedEntries=Get-Content -LiteralPath $journal -Raw -Encoding UTF8 | ConvertFrom-Json
    $entries=@($parsedEntries)
    [array]::Reverse($entries)
    foreach($entry in $entries){
      Assert-Target $entry.path
      if($entry.backup -ne ('.updates/previous/'+$entry.path)){throw 'Invalid recovery backup.'}
      $target=Resolve-Target $entry.path
      $backup=Resolve-Safe $entry.backup
      if($entry.existed){
        foreach($delay in @(100,200,400,0)){
          try{Copy-Item -LiteralPath $backup -Destination $target -Force -ErrorAction Stop;break}
          catch [IO.IOException]{
            if($delay -eq 0 -or ($_.Exception.HResult -band 65535) -notin 32,33){throw}
            Start-Sleep -Milliseconds $delay
            $target=Resolve-Target $entry.path
            $backup=Resolve-Safe $entry.backup
          }
        }
      }
      else{Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue}
    }
  }
}
try {
  try{Wait-Process -Id $OldProcessId -Timeout 120 -ErrorAction SilentlyContinue}catch{}
  if(Get-Process -Id $OldProcessId -ErrorAction SilentlyContinue){throw 'Application is still running.'}
  $oldExited=$true
  try{$guard=[IO.File]::Open((Resolve-Safe '.updates/install.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)}
  catch [IO.IOException]{if(($_.Exception.HResult -band 65535) -in 32,33){exit 0};throw}
  # Recover an interrupted previous installation before trying any newer plan.
  if(Test-Path -LiteralPath $applying){
    Restore-Previous
    Remove-Item -LiteralPath $applying,$journal,$marker,$health,$pending -Force -ErrorAction SilentlyContinue
    $guard.Dispose(); $guard=$null
    $null=Start-App $false
    exit 0
  }
  if(-not (Test-Path -LiteralPath $pending)){throw 'No authenticated pending update to install.'}
  if($ExpectedPendingDigest -cnotmatch '^[A-F0-9]{64}$'){throw 'No authenticated pending update.'}
  $pendingStream=[IO.File]::OpenRead((Resolve-Safe '.updates/pending.json'))
  try {
    if($pendingStream.Length -lt 1 -or $pendingStream.Length -gt 524288 -or
        (Get-FileHash -InputStream $pendingStream -Algorithm SHA256).Hash -cne $ExpectedPendingDigest){
      throw 'The authenticated pending update changed before installation.'
    }
    $pendingStream.Position=0
    $reader=[IO.StreamReader]::new($pendingStream,[Text.Encoding]::UTF8)
    try{$plan=$reader.ReadToEnd() | ConvertFrom-Json}finally{$reader.Dispose()}
  } finally {$pendingStream.Dispose()}
  if($plan.executableName -ne $ExecutableName -or @($plan.files).Count -lt 1 -or @($plan.files).Count -gt 128){throw 'Invalid prepared update.'}
  $destinations=@{}
  foreach($file in $plan.files){
    Assert-Target $file.path
    if($destinations.ContainsKey($file.path)){throw 'Duplicate prepared destination.'}
    $destinations[$file.path]=$true
    $target=Resolve-Target $file.path
    if($null -eq $file.stagedPath){Assert-Content $target $file;continue}
    $staged=[IO.Path]::GetFullPath($file.stagedPath)
    if(-not $staged.StartsWith($updates+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Invalid staging directory.'}
    $staged=Resolve-Safe $staged.Substring($root.Length)
    Assert-Content $staged $file
  }
  if(Test-Path -LiteralPath $journal){Remove-Item -LiteralPath $journal -ErrorAction Stop}
  Move-Item -LiteralPath $pending -Destination $applying -Force
  Remove-Item -LiteralPath $marker,$health -Force -ErrorAction SilentlyContinue
  foreach($file in @($plan.files | Sort-Object @{Expression={if($_.path -eq $ExecutableName){1}else{0}}})){
    if($null -eq $file.stagedPath){continue}
    $target=Resolve-Target $file.path
    $staged=Resolve-Safe ([IO.Path]::GetFullPath($file.stagedPath).Substring($root.Length))
    $backupRelative='.updates/previous/'+$file.path
    $backup=Resolve-Safe $backupRelative
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target),(Split-Path -Parent $backup) | Out-Null
    $existed=Test-Path -LiteralPath $target
    if($existed){Copy-Item -LiteralPath $target -Destination $backup -Force}
    $changes+=@{path=$file.path;backup=$backupRelative;existed=[bool]$existed}
    $changes | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ($journal+'.next') -Encoding UTF8
    Move-Item -LiteralPath ($journal+'.next') -Destination $journal -Force
    # ReplaceFile keeps the EXE path present if the machine loses power during replacement.
    if($existed){[IO.File]::Replace($staged,$target,[System.Management.Automation.Language.NullString]::Value)}else{[IO.File]::Move($staged,$target)}
  }
  foreach($file in $plan.files){Assert-Content (Resolve-Target $file.path) $file}
  $newProcess=Start-App $true
  $identity=$attempt+':'+$newProcess.Id
  $ready=$false
  $started=$false
  for($i=0;$i -lt 90;$i++){
    if(-not $started){
      $started=(Test-Path -LiteralPath $marker) -and (Get-Content -LiteralPath $marker -Raw) -ceq $identity
    }
    if($newProcess.HasExited){
      $ready=$started -and $newProcess.ExitCode -eq 0
      break
    }
    if($started -and (Test-Path -LiteralPath $health) -and (Get-Content -LiteralPath $health -Raw) -ceq $identity){
      $ready=(-not $newProcess.WaitForExit(750)) -or $newProcess.ExitCode -eq 0
      break
    }
    Start-Sleep -Milliseconds 500
    $newProcess.Refresh()
  }
  if(-not $ready){throw 'New application did not confirm startup and local health.'}
  Remove-Item -LiteralPath $applying -ErrorAction Stop
  $committed=$true
  Remove-Item -LiteralPath $journal,$marker,$health,(Join-Path $updates 'last-error.txt') -Force -ErrorAction SilentlyContinue
  foreach($entry in $changes){Remove-Item -LiteralPath (Resolve-Safe $entry.backup) -Force -ErrorAction SilentlyContinue}
  foreach($file in $plan.files){
    if($null -eq $file.stagedPath){continue}
    $relative=$file.stagedPath.Substring($updates.Length+1).Split([char]'\')[0]
    if($relative -match '^\d+(\.\d+){1,3}-[a-fA-F0-9]{16}$'){
      $cache=Resolve-Safe ('.updates/'+$relative)
      Remove-Item -LiteralPath $cache -Recurse -Force -ErrorAction SilentlyContinue
    }
  }
}catch{
  if($committed){exit 0}
  $_ | Out-String | Set-Content -LiteralPath (Join-Path $updates 'last-error.txt') -Encoding UTF8
  if(-not $oldExited){exit 1}
  if($newProcess){
    if(-not $newProcess.HasExited){Stop-Process -Id $newProcess.Id -Force -ErrorAction SilentlyContinue}
    if(-not $newProcess.WaitForExit(10000)){throw 'Replacement application did not stop; recovery journal retained.'}
    $newProcess.Dispose()
    $newProcess=$null
  }
  if(Test-Path -LiteralPath $applying){Restore-Previous}
  Remove-Item -LiteralPath $applying,$journal,$marker,$health,$pending -Force -ErrorAction SilentlyContinue
  if($guard){$guard.Dispose();$guard=$null}
  $null=Start-App $false
}finally{if($guard){$guard.Dispose()}}
""";
}
