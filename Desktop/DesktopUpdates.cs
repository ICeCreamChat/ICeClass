using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using ICeClass.Updates;

namespace ICeClass.Desktop;

internal sealed record DesktopUpdate(UpdatePlan Plan)
{
    internal string Version => Plan.Version;
}
internal sealed record DesktopUpdateActivity(bool Known, bool InClass, TimeSpan ValidFor)
{
    private readonly long _received = Stopwatch.GetTimestamp();
    internal bool AllowsDownload => Known && !InClass && Stopwatch.GetElapsedTime(_received) < ValidFor;
}
internal sealed class DesktopUpdatePausedException(string message) : OperationCanceledException(message);

public static class DesktopUpdates
{
    private const string ExecutableName = "ICeClass.Desktop.exe";
    private const string LegacyMarker = ".updates/desktop-started.ok";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(12) };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public static string CurrentVersion => typeof(DesktopUpdates).Assembly.GetName().Version?.ToString(3) ?? "2.3.0";
    internal static async Task<DesktopUpdate?> CheckPlanFirstAsync(string endpoint, CancellationToken token, HttpClient? client = null,
        UpdateTrust? trust = null)
    {
        client ??= Client;
        var origin = new Uri(DesktopSettings.NormalizeEndpoint(endpoint) + "/");
        var query = "?currentVersion=" + Uri.EscapeDataString(CurrentVersion);
        var plan = await IncrementalUpdates.FetchPlanAsync(origin, "/api/desktop/update/plan" + query,
            ExecutableName, CurrentVersion, client, null, token, trust);
        if (plan is not null) return new(plan);
        await IncrementalUpdates.CheckLegacyOfferAsync(origin, "/api/desktop/update" + query, CurrentVersion, client, null, token);
        return null;
    }

    internal static Task<PreparedUpdate> PrepareAsync(string endpoint, DesktopUpdate update, IProgress<UpdateProgress>? progress,
        CancellationToken token, string? installDirectory = null, HttpClient? client = null, UpdateTrust? trust = null)
    {
        installDirectory ??= AppContext.BaseDirectory;
        client ??= Client;
        // Shared hashing, file copies and native patch application must never start on the UI thread.
        return Task.Run(() => IncrementalUpdates.PrepareAsync(new Uri(DesktopSettings.NormalizeEndpoint(endpoint) + "/"),
            update.Plan, installDirectory, ExecutableName, CurrentVersion, client, null, null, progress, token, trust), token);
    }

    internal static Task<PreparedUpdate?> PendingAsync(CancellationToken token, string? installDirectory = null, UpdateTrust? trust = null) => Task.Run(async () =>
    {
        installDirectory ??= AppContext.BaseDirectory;
        var pending = UpdateInstaller.LoadPending(installDirectory, ExecutableName, CurrentVersion, trust);
        if (pending is not null)
            await UpdateInstaller.ValidateAsync(pending, installDirectory, ExecutableName, token, trust);
        return pending;
    }, token);

    internal static async Task<DesktopUpdateActivity> ReadActivityAsync(string endpoint, string? session, CancellationToken token, HttpClient? client = null)
    {
        if (string.IsNullOrEmpty(session)) return new(false, true, TimeSpan.Zero);
        var watch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var request = new HttpRequestMessage(HttpMethod.Get, DesktopSettings.NormalizeEndpoint(endpoint) + "/api/desktop/update/activity");
        request.Headers.Add("Cookie", "iceclass_session=" + session);
        using var response = await (client ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            return new(false, true, TimeSpan.Zero);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var body = new MemoryStream(); var buffer = new byte[1024];
        while (true)
        {
            var count = await source.ReadAsync(buffer, timeout.Token); if (count == 0) break;
            if (body.Length + count > 4096) throw new InvalidDataException("课时状态无效。");
            body.Write(buffer, 0, count);
        }
        var state = JsonSerializer.Deserialize<ActivityResponse>(body.ToArray(), JsonOptions);
        if (state is null || response.Headers.Date is not { } serverTime) return new(false, true, TimeSpan.Zero);
        var serverMs = serverTime.ToUnixTimeMilliseconds();
        if (state.ValidUntil <= serverMs || state.ValidUntil > serverMs + 16_000) return new(false, true, TimeSpan.Zero);
        // HTTP Date has second precision. Deduct that uncertainty and request time,
        // then use a monotonic clock so a changed Windows clock cannot extend a break.
        var validFor = TimeSpan.FromMilliseconds(Math.Clamp(state.ValidUntil - serverMs - 1000 - watch.Elapsed.TotalMilliseconds, 0, 15_000));
        return new(state.Known, state.InClass, validFor);
    }

    internal static async Task<T> RunGuardedAsync<T>(Func<CancellationToken, Task<T>> prepare, Func<bool> busy,
        Func<CancellationToken, Task<DesktopUpdateActivity>> readActivity, CancellationToken token,
        TimeProvider? timeProvider = null)
    {
        const string unavailable = "课表状态不可用，桌面更新已暂停；请保持教师账号登录并确认授权班级已配置课表。";
        var clock = timeProvider ?? TimeProvider.System;
        using var download = CancellationTokenSource.CreateLinkedTokenSource(token);
        var activity = await ReadSchool(download.Token);
        if (PauseReason() is { } initial) throw new DesktopUpdatePausedException(initial);
        string? paused = null;
        using var monitor = CancellationTokenSource.CreateLinkedTokenSource(download.Token);
        var local = WatchLocal();
        var school = WatchSchool();
        try { return await prepare(download.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && paused is not null)
        { throw new DesktopUpdatePausedException(paused); }
        finally { monitor.Cancel(); await Task.WhenAll(local, school); }

        string? PauseReason()
        {
            var current = Volatile.Read(ref activity);
            if (!current.Known) return unavailable;
            if (current.InClass) return "正在上课，桌面更新已暂停，课间空闲时可继续。";
            if (!current.AllowsDownload) return unavailable;
            return busy() ? "正在使用工作台功能，桌面更新已暂停，空闲时可继续。" : null;
        }
        void Pause(string reason)
        {
            Interlocked.CompareExchange(ref paused, reason, null);
            download.Cancel();
        }
        async Task<DesktopUpdateActivity> ReadSchool(CancellationToken cancellation)
        {
            try { return await readActivity(cancellation).WaitAsync(cancellation); }
            catch (Exception) when (!cancellation.IsCancellationRequested)
            { return new(false, true, TimeSpan.Zero); }
        }
        async Task WatchLocal()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250), clock);
                do { if (PauseReason() is { } reason) { Pause(reason); return; } }
                while (await timer.WaitForNextTickAsync(monitor.Token));
            }
            catch (OperationCanceledException) { }
        }
        async Task WatchSchool()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10), clock);
                while (await timer.WaitForNextTickAsync(monitor.Token))
                {
                    Volatile.Write(ref activity, await ReadSchool(monitor.Token));
                    if (PauseReason() is { } reason) { Pause(reason); return; }
                }
            }
            catch (OperationCanceledException) { }
        }
    }

    private sealed record ActivityResponse([property: JsonRequired] bool Known,
        [property: JsonRequired] bool InClass, [property: JsonRequired] long ValidUntil);

    internal static bool IsConfirmationLaunch => UpdateInstaller.IsUpdateLaunch || HasLegacyLaunchMarker();

    internal static Task ConfirmLaunchAsync(Func<Task<bool>> stillReady, CancellationToken token)
    {
        if (HasLegacyLaunchMarker())
            File.WriteAllText(IncrementalUpdates.SafePath(AppContext.BaseDirectory, LegacyMarker), "started");
        return UpdateInstaller.ConfirmLaunchAsync(AppContext.BaseDirectory, stillReady, token);
    }

    private static bool HasLegacyLaunchMarker()
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "--update-marker");
        if (index < 0 || index + 1 >= args.Length) return false;
        var expected = Path.GetFullPath(LegacyMarker, AppContext.BaseDirectory);
        try { return Path.GetFullPath(args[index + 1]).Equals(expected, StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }
}
