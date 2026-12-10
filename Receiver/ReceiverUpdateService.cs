using System.Net;
using Avalonia.Threading;
using ICeClass.Updates;

namespace ICeClass.Receiver;

public sealed class ReceiverUpdateService
{
    private const string ExecutableName = "ICeClass.exe";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromMinutes(10) };
    private readonly string _installDirectory;
    private readonly UpdateTrust _trust;

    public ReceiverUpdateService() : this(AppContext.BaseDirectory, UpdateTrust.Pinned) { }

    internal ReceiverUpdateService(string installDirectory, UpdateTrust trust)
    {
        _installDirectory = installDirectory;
        _trust = trust;
    }

    public static Version CurrentVersion => typeof(ReceiverUpdateService).Assembly.GetName().Version ?? new Version(1, 0, 0);
    public static string CurrentVersionText => $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    public async Task<ReceiverUpdateResult> CheckAndDownloadAsync(ReceiverConfig config, IProgress<UpdateProgress>? progress,
        CancellationToken token)
    {
        if (ReceiverConfig.UsesPortableMode) return ReceiverUpdateResult.Latest(CurrentVersionText);
        progress?.Report(new(UpdateStage.Checking));
        var origin = new Uri(config.Endpoint.TrimEnd('/') + "/", UriKind.Absolute);
        var query = $"?deviceId={Uri.EscapeDataString(config.DeviceId)}&currentVersion={Uri.EscapeDataString(CurrentVersionText)}";
        try
        {
            var plan = await IncrementalUpdates.FetchPlanAsync(origin, "/api/receiver/update/plan" + query,
                ExecutableName, CurrentVersionText, Client, config.DeviceToken, token, _trust);
            if (plan is null)
            {
                // Older schools can still advertise a release. Their EXE endpoint is no longer used by this client.
                await IncrementalUpdates.CheckLegacyOfferAsync(origin, "/api/receiver/update" + query,
                    CurrentVersionText, Client, config.DeviceToken, token);
                return ReceiverUpdateResult.Latest(CurrentVersionText);
            }
            var prepared = await IncrementalUpdates.PrepareAsync(origin, plan, _installDirectory, ExecutableName,
                CurrentVersionText, Client, config.DeviceToken, VoiceResourceFiles.OpenUpdateResource, progress, token, _trust);
            return new(true, prepared.Version, prepared.Files.Single(file => file.Path == ExecutableName).StagedPath);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException("教室身份验证失败，请联系管理员检查绑定。", error);
        }
    }

    internal static string? PendingVersion() => ReceiverConfig.UsesPortableMode ? null :
        UpdateInstaller.LoadPending(AppContext.BaseDirectory, ExecutableName, CurrentVersionText)?.Version;

    public bool TryLaunchInstaller(ReceiverUpdateResult update, out string error)
    {
        if (ReceiverConfig.UsesPortableMode)
        {
            error = "请更换 U 盘上的便携包以更新。";
            return false;
        }
        if (!update.UpdateAvailable)
        {
            error = "没有可安装的更新。";
            return false;
        }

        try
        {
            error = "";
            if (UpdateInstaller.LoadPending(_installDirectory, ExecutableName, CurrentVersionText, _trust)?.Version != update.Version ||
                !UpdateInstaller.TryLaunchPending(_installDirectory, ExecutableName, RestartArguments(), CurrentVersionText, _trust))
            {
                error = "待安装更新已失效，请重新检查更新。";
                return false;
            }
            AppLog.Info($"Receiver update installer launched: {CurrentVersionText} -> {update.Version}");
            return true;
        }
        catch (UpdateTrustException exception)
        {
            error = exception.Message;
            AppLog.Error("Receiver update installer rejected pending update", exception);
            return false;
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not start receiver updater", exception);
            error = "无法启动更新程序，请重新检查更新。";
            return false;
        }
    }

    internal static string RestartArguments() => UpdateInstaller.QuoteArguments(Environment.GetCommandLineArgs().Skip(1)
        .Where(value => value != "--incremental-update-started" && !value.StartsWith("--update-marker=", StringComparison.Ordinal)));

    public static void ConfirmUpdatedLaunch()
    {
        // The interactive standalone installer supplies its own marker.
        if (ReceiverConfig.UsesPortableMode || UpdateInstaller.IsUpdateLaunch) return;
        const string prefix = "--update-marker=";
        var argument = Environment.GetCommandLineArgs().FirstOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
        if (argument is null) return;
        var requested = argument[prefix.Length..].Trim('"');
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                var directory = IncrementalUpdates.SafePath(AppContext.BaseDirectory, ".updates");
                var marker = Path.GetFullPath(requested);
                if (!marker.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
                marker = IncrementalUpdates.SafePath(directory, Path.GetRelativePath(directory, marker));
                Directory.CreateDirectory(directory);
                File.WriteAllText(marker, DateTimeOffset.UtcNow.ToString("O"));
            }
            catch (Exception exception)
            {
                AppLog.Error("Could not confirm updated launch", exception);
            }
        }, DispatcherPriority.Background);
    }
}

public sealed record ReceiverUpdateResult(bool UpdateAvailable, string Version, string? DownloadedPath)
{
    public static ReceiverUpdateResult Latest(string version) => new(false, version, null);
}
