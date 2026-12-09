using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ICeClass.Receiver;

internal delegate Task ClassroomCaptureApproval(string target, bool includesInput, Func<CancellationToken, Task> approved, CancellationToken token);

/// <summary>One bounded operation at a time. The websocket receive loop remains free to stop it.</summary>
internal sealed class ClassroomAgentService : IDisposable
{
    private readonly Dictionary<string, ObservedFile> _files = new();
    private sealed record ObservedFile(string Path, AgentFileVersion Version, long ObservedAt);
    private readonly ClassroomAgentWorker _windows = new();
    private readonly Func<ClassroomAgentPolicy> _policyLoader;
    private readonly Func<ReceiverConfig, string, JsonElement, CancellationToken, Task<JsonObject>>? _paperOperation;
    private readonly ClassroomCaptureApproval? _captureApproval;
    private readonly Func<string, JsonElement, IReadOnlyList<AgentApplication>, CancellationToken, Task<JsonObject>> _windowOperation;
    private readonly string _stateRoot;
    private readonly object _stopGate = new();
    private CancellationTokenSource? _active;
    private Guid _activeId;
    private bool _disposed;
    private bool _stopping;
    private long _stoppedThrough;
    private Guid _observedConsent;
    internal event Action<string>? StatusChanged;
    internal string Status { get; private set; } = "暂无电脑操作";
    internal bool IsBusy { get { lock (_stopGate) return _active is not null; } }
    internal bool PaperClassroomAvailable => _paperOperation is not null;

    internal ClassroomAgentService(Func<ClassroomAgentPolicy>? policyLoader = null,
        Func<ReceiverConfig, string, JsonElement, CancellationToken, Task<JsonObject>>? paperOperation = null,
        ClassroomCaptureApproval? captureApproval = null, string? stateRoot = null,
        Func<string, JsonElement, IReadOnlyList<AgentApplication>, CancellationToken, Task<JsonObject>>? windowOperation = null)
    {
        _stateRoot = stateRoot ?? ClassroomAgentPolicy.Root;
        _policyLoader = policyLoader ?? (() => ClassroomAgentPolicy.LoadFrom(_stateRoot));
        _paperOperation = paperOperation;
        _captureApproval = captureApproval;
        _windowOperation = windowOperation ?? _windows.OperateAsync;
    }

    internal ClassroomAgentPolicy LoadLocalPolicy() => _policyLoader();
    internal bool HasBoothReviewConsent(ReceiverConfig? binding) => ClassroomAgentPolicy.LoadBoothReview(_stateRoot).CanShareWindows(binding);
    internal void RevokeBoothReview(ReceiverConfig binding) => ClassroomAgentPolicy.RevokeBoothReview(_stateRoot, binding);

    internal void SaveLocalPolicy(ClassroomAgentPolicy policy, ReceiverConfig? binding)
    {
        lock (_stopGate)
        {
            // Synchronize the local save with command admission and cancel any
            // operation or queued reply that still holds the previous grant.
            _active?.Cancel();
            policy.SaveLocal(_stateRoot, binding);
            _observedConsent = Guid.Empty;
        }
    }

    internal void Stop()
    {
        lock (_stopGate)
        {
            _active?.Cancel();
            if (!_stopping) SetStatus(_active is not null ? "正在停止电脑操作…" : "当前没有正在执行的电脑操作");
        }
    }

    internal void BeginTaskStop()
    {
        lock (_stopGate) _stopping = true;
        Stop();
        SetStatus("正在停止本轮任务…");
    }

    internal void CompleteTaskStop(long stoppedThrough, bool hadWork)
    {
        lock (_stopGate) { _stoppedThrough = Math.Max(_stoppedThrough, stoppedThrough); _stopping = false; }
        SetStatus(hadWork ? "本轮任务已停止；已完成的操作不会撤销" : "当前没有待停止的任务");
    }

    internal void TaskStopFailed() => SetStatus("本机操作已暂停，未能确认平台停止结果。请检查连接后重试。");

    private void SetStatus(string value) { Status = value; StatusChanged?.Invoke(value); }
    internal async Task<JsonObject> ExecuteAsync(JsonElement command, ReceiverConfig binding, CancellationToken connection)
    {
        JsonObject? reply = null;
        await ExecuteAndReplyAsync(command, binding, connection, (result, _) => { reply = result; return Task.CompletedTask; });
        return reply!;
    }

    internal async Task ExecuteAndReplyAsync(JsonElement command, ReceiverConfig config, CancellationToken connection,
        Func<JsonObject, CancellationToken, Task> sendReply)
    {
        var id = Text(command, "commandId", 100);
        JsonObject Reply(bool success, JsonObject? result = null, string? error = null, bool cancelled = false) => new()
        {
            ["type"] = "device_command_ack", ["commandId"] = id, ["action"] = "agent_control",
            ["success"] = success, ["cancelled"] = cancelled, ["result"] = result, ["error"] = error,
            ["outputVolume"] = result?["outputVolume"]?.DeepClone()
        };
        var sending = false;
        async Task Send(JsonObject reply, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            sending = true;
            await sendReply(reply, token);
        }
        CancellationTokenSource? lifetime = null;
        try
        {
            if (!Guid.TryParse(id, out var operationId)) throw new InvalidOperationException("操作编号无效。");
            ValidateEnvelope(command, config);
            var args = command.GetProperty("parameters");
            var action = Text(args, "action", 80);
            var readOnly = action is "inspect" or "list_files" or "inspect_controls" or "wait_for_control" or "read_document" or
                "capture_window" or "paper_status" or "paper_result";
            var visualInput = ClassroomAgentWindows.IsVisualInput(action);
            var needsCapture = action == "capture_window" || visualInput;
            if (!readOnly && !visualInput && !IsInteraction(action) && action != "stop")
                throw new InvalidOperationException("此电脑操作不在本机支持范围内。");

            ClassroomAgentPolicy policy;
            lock (_stopGate)
            {
                connection.ThrowIfCancellationRequested();
                if (_disposed) throw new OperationCanceledException();
                if (action != "stop" && (_stopping || command.GetProperty("issuedAt").GetInt64() <= _stoppedThrough))
                    throw new OperationCanceledException();
                policy = _policyLoader();
                if (!policy.HasConsent(config) || !policy.Enabled)
                    throw new InvalidOperationException("本机尚未授权此教室使用班班电脑控制，请在教室端托盘设置中授权。");
                if (!readOnly && action != "stop" && !policy.AllowInteraction)
                    throw new InvalidOperationException("本机当前仅允许查看，请在教室端设置中允许操作。");
                if (needsCapture && (!policy.AllowWindowCapture || _captureApproval is null))
                    throw new InvalidOperationException("本机未允许共享窗口画面。请在教室端设置中启用，并在本机确认本次请求。");
                if (action != "stop")
                {
                    if (_active is not null) throw new InvalidOperationException("本机正在执行另一项操作，请等待结果或停止。");
                    lifetime = CancellationTokenSource.CreateLinkedTokenSource(connection);
                    var remaining = command.GetProperty("expiresAt").GetInt64() - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    lifetime.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(remaining, 0, 18000)));
                    (_active, _activeId) = (lifetime, operationId);
                    if (_observedConsent != policy.ConsentRevision)
                    {
                        _observedConsent = policy.ConsentRevision;
                        _files.Clear();
                        _windows.Reset();
                    }
                }
            }
            if (action == "stop")
            {
                if (args.TryGetProperty("operationId", out var stopId))
                {
                    lock (_stopGate)
                    {
                        if (!Guid.TryParse(stopId.GetString(), out var originalId) || _active is null || originalId != _activeId)
                            throw new InvalidOperationException("目标操作已结束或当前没有执行；已完成的操作不会撤销。");
                        _active.Cancel();
                    }
                }
                else Stop();
                await Send(Reply(true, new() { ["verified"] = true, ["detail"] = "已停止待执行输入；已完成的操作不会撤销。" }), connection);
                return;
            }
            var token = lifetime!.Token;
            token.ThrowIfCancellationRequested();
            void CheckCurrent(CancellationToken operationToken)
            {
                operationToken.ThrowIfCancellationRequested();
                ValidateEnvelope(command, config);
            }
            async Task Perform(CancellationToken operationToken)
            {
                CheckCurrent(operationToken);
                if (!readOnly) ReserveReceipt(config, operationId);
                SetStatus("正在执行：" + action);
                operationToken.ThrowIfCancellationRequested();
                var result = action.StartsWith("paper_", StringComparison.Ordinal)
                    ? await (_paperOperation ?? throw new InvalidOperationException("当前白板未开启纸卡对话操作。"))(config, id, args, operationToken)
                    : await RunActionAsync(action, args, policy, config, operationToken);
                var reply = Reply(true, result);
                try
                {
                    CheckCurrent(operationToken);
                    if (!needsCapture && result.ContainsKey("screenshot")) throw new InvalidOperationException("此操作无权返回窗口画面。");
                    SetStatus(result["detail"]?.GetValue<string>() ?? "电脑操作已完成");
                    await Send(reply, operationToken);
                }
                finally { ReleaseFrame(reply); }
            }

            if (needsCapture)
            {
                var target = await _windowOperation("describe_capture_target", args, policy.AuthorizedApplications(), token);
                CheckCurrent(token);
                var label = target["label"]?.GetValue<string>() ?? throw new InvalidOperationException("无法核对待共享的窗口。");
                await _captureApproval!(label, visualInput, Perform, token);
            }
            else await Perform(token);
        }
        catch (OperationCanceledException) when (!sending)
        {
            bool stopping;
            lock (_stopGate) stopping = _stopping;
            if (!stopping) SetStatus("电脑操作已停止；已完成的操作不会撤销");
            await sendReply(Reply(false, new() { ["verified"] = false }, "操作已停止；已完成的操作不会撤销。", true), connection);
        }
        catch (Exception error) when (!sending)
        {
            if (error is not (InvalidOperationException or JsonException or KeyNotFoundException or FormatException or ArgumentException))
                AppLog.Error("Classroom agent operation failed", error);
            lock (_stopGate)
                if (!_stopping) SetStatus("电脑操作未完成：" + error.Message);
            await sendReply(Reply(false, error: error.Message), connection);
        }
        finally
        {
            if (lifetime is not null)
                lock (_stopGate)
                {
                    _active = null;
                    lifetime.Dispose();
                }
        }
    }

    private static bool IsInteraction(string action) => action is
        "open_file" or "recycle_file" or "open_app" or "open_website" or "set_volume" or "open_reading" or
        "focus_window" or "close_window" or "minimize_window" or "maximize_window" or "restore_window" or
        "presentation_start" or "presentation_next" or "presentation_previous" or "presentation_goto" or "presentation_end" or
        "browser_back" or "browser_forward" or "browser_reload" or "browser_next_tab" or "browser_previous_tab" or "browser_fullscreen" or
        "invoke_control" or "set_control_value" or "type_text" or "focus_control" or "select_control" or "expand_control" or
        "collapse_control" or "scroll_control" or "set_control_toggle" or "set_control_range" or "press_control_key" or
        "save_document" or "replace_document_text" or "create_presentation" or "create_document" or
        "paper_start" or "paper_restore" or "paper_collect" or "paper_pause" or "paper_seal" or "paper_select_option" or
        "paper_add_question" or "paper_edit_question" or "paper_set_answer" or "paper_reveal" or "paper_mark_explained" or
        "paper_set_exempt" or "paper_phone_invite" or "paper_source_board" or "paper_camera_open" or "paper_camera_close" or
        "paper_next" or "paper_finish" or "paper_retry_sync" or "paper_return";

    private static void ReleaseFrame(JsonObject reply)
    {
        if (reply["result"] is JsonObject result && result["screenshot"] is JsonObject screenshot) screenshot.Remove("dataUrl");
    }

    internal static void ValidateEnvelope(JsonElement command, ReceiverConfig config, long? clock = null)
    {
        var now = clock ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (Text(command, "deviceId", 80) != config.DeviceId || Text(command, "classId", 80) != config.ClassId)
            throw new InvalidOperationException("教室绑定已变化，此操作不会执行。");
        var issued = command.GetProperty("issuedAt").GetInt64();
        var expires = command.GetProperty("expiresAt").GetInt64();
        if (issued > now + 5000 || issued < now - 30000 || expires <= now || expires <= issued || expires > issued + 30000)
            throw new InvalidOperationException("操作已过期，请重新提出操作。");
        if (!command.TryGetProperty("parameters", out var args) || args.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("操作参数无效。");
    }

    private async Task<JsonObject> RunActionAsync(string action, JsonElement args, ClassroomAgentPolicy policy, ReceiverConfig config, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (action == "list_files") return ListFiles(policy, args, token);
        var applications = policy.AuthorizedApplications();
        if (action == "inspect")
        {
            var result = await _windows.InspectAsync(applications, token);
            result["applications"] = new JsonArray(applications.Select(a => (JsonNode)new JsonObject { ["id"] = a.Id, ["name"] = a.Name, ["kind"] = a.Kind }).ToArray());
            var fileLocations = policy.FileLocations();
            result["folders"] = new JsonArray(fileLocations.Select(p => (JsonNode)JsonValue.Create(p.Name)).ToArray());
            result["fileAccess"] = policy.AllowAllFolders ? "all_folders" : "selected_folders";
            result["fileLocations"] = new JsonArray(fileLocations.Select(p => (JsonNode)new JsonObject { ["name"] = p.Name, ["path"] = p.Path }).ToArray());
            result["outputVolume"] = ClassroomControlService.ReadVolume();
            result["interactionAllowed"] = policy.AllowInteraction;
            result["detail"] = "已读取当前允许的应用和窗口。";
            return result;
        }
        if (action == "recycle_file")
        {
            var fileId = Text(args, "fileId", 100);
            var file = FindObservedFile(fileId);
            if (policy.ObserveFile(file.Path) != file.Version || !ClassroomAgentFiles.CanRecycle(file.Path, file.Version))
                throw new InvalidOperationException("文件已变化或不能回收，请重新查找。");
            var result = await _windowOperation(action, JsonSerializer.SerializeToElement(new { path = file.Path, observed = file.Version }), applications, token);
            if (result["recycled"]?.GetValue<bool>() == true) _files.Remove(fileId);
            return result;
        }
        if (action == "set_volume")
        {
            var volume = args.GetProperty("volume").GetInt32();
            return new() { ["outputVolume"] = ClassroomControlService.SetVolume(volume), ["verified"] = true, ["detail"] = "已读取并确认系统音量。" };
        }
        if (action == "open_reading")
        {
            await ClassroomControlService.OpenReadingAsync(config, token);
            return new() { ["verified"] = true, ["detail"] = "早读陪伴已打开。" };
        }
        if (action is "open_app" or "open_file" or "open_website")
        {
            var appId = Text(args, "appId", 100, false);
            ObservedFile? file = null;
            if (action == "open_file")
            {
                file = FindObservedFile(Text(args, "fileId", 100));
                if (!ClassroomAgentPolicy.IsDocument(file.Path) || policy.ObserveFile(file.Path) != file.Version)
                    throw new InvalidOperationException("文件已变化、不在允许的文件夹中或不能打开，请重新查找。");
            }
            var app = applications.SingleOrDefault(a => a.Id == appId);
            if (app is null && action == "open_file" && string.IsNullOrEmpty(appId))
            {
                var extension = Path.GetExtension(file!.Path);
                var kinds = extension.ToLowerInvariant() switch
                {
                    ".ppt" or ".pptx" or ".pps" or ".ppsx" or ".dps" or ".dpt" => new[] { "powerpoint", "wps-presentation" },
                    ".doc" or ".docx" or ".wps" => new[] { "word", "wps-writer" },
                    ".xls" or ".xlsx" or ".et" => new[] { "excel", "wps-sheet" },
                    ".enb" or ".enbx" or ".enpx" => new[] { "seewo" }, _ => new[] { "browser" }
                };
                app = kinds.Select(kind => applications.FirstOrDefault(a => a.Kind == kind)).FirstOrDefault(a => a is not null);
            }
            if (app is null && action == "open_website" && string.IsNullOrEmpty(appId)) app = applications.FirstOrDefault(a => a.Kind == "browser");
            if (app is null)
                throw new InvalidOperationException("应用未安装或未在本机允许，请在教室端选择应用。");
            if (action == "open_website" && app.Kind != "browser") throw new InvalidOperationException("请选择允许的浏览器。");
            if (action == "open_app")
            {
                var current = await _windows.InspectAsync(applications, token);
                var existing = current["windows"]!.AsArray().FirstOrDefault(w => w?["appId"]?.GetValue<string>() == app.Id);
                if (existing is not null)
                {
                    var focused = await _windows.OperateAsync("maximize_window", JsonSerializer.SerializeToElement(new { targetId = existing["id"]!.GetValue<string>() }), applications, token);
                    return focused;
                }
            }
            if (!ClassroomAgentPolicy.CanAuthorizeApplication(app.Path)) throw new InvalidOperationException("本机允许的应用已变化，请重新选择。");
            var start = new ProcessStartInfo(app.Path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(app.Path)! };
            if (file is not null) start.ArgumentList.Add(file.Path);
            if (action == "open_website") start.ArgumentList.Add(Website(Text(args, "url", 1000)));
            token.ThrowIfCancellationRequested();
            using var launched = Process.Start(start) ?? throw new InvalidOperationException("应用未启动。");
            var clock = Stopwatch.StartNew();
            JsonObject result;
            do
            {
                await Task.Delay(150, token);
                result = await _windows.InspectAsync(applications, token);
                if (result["windows"]!.AsArray().Any(w => w?["appId"]?.GetValue<string>() == app.Id)) break;
            } while (clock.Elapsed < TimeSpan.FromSeconds(5));
            var visible = result["windows"]!.AsArray().FirstOrDefault(w => w?["appId"]?.GetValue<string>() == app.Id);
            if (visible is not null)
                result = await _windows.OperateAsync("maximize_window", JsonSerializer.SerializeToElement(new { targetId = visible["id"]!.GetValue<string>() }), applications, token);
            // Window presentation is observable; document/network load is not.
            if (action != "open_app" || visible is null)
            {
                result["verified"] = false;
                result["detail"] = action == "open_file" ? "已启动课件打开请求，请核对窗口中的文件。" : action == "open_website" ? "已向浏览器发送地址，请核对网页是否加载。" : "已发出启动请求，暂未看到应用窗口。";
            }
            return result;
        }
        return await _windowOperation(action, args, applications, token);
    }

    private ObservedFile FindObservedFile(string id)
    {
        if (!_files.TryGetValue(id, out var file) || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - file.ObservedAt >= 120000)
            throw new InvalidOperationException("文件信息已过期或已经使用，请重新查找指定文件。");
        return file;
    }

    internal static string Website(string value)
    {
        if (value.Any(char.IsControl) || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo) || uri.IsLoopback || string.IsNullOrWhiteSpace(uri.Host))
            throw new InvalidOperationException("请使用完整的 HTTPS 教学网站地址。");
        return uri.AbsoluteUri;
    }

    private JsonObject ListFiles(ClassroomAgentPolicy policy, JsonElement args, CancellationToken token)
    {
        var query = Text(args, "query", 100, false).Trim();
        if (query is "*" or "*.*") query = "";
        var requested = Text(args, "folderPath", 4096, false);
        var recursive = query.Length > 0;
        if (args.TryGetProperty("recursive", out var recurse))
        {
            if (recurse.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidOperationException("请明确是否搜索子文件夹。");
            recursive = recurse.GetBoolean();
        }
        var offset = 0;
        if (args.TryGetProperty("offset", out var page) && (page.ValueKind != JsonValueKind.Number || !page.TryGetInt32(out offset) || offset is < 0 or > 5000))
            throw new InvalidOperationException("文件列表位置无效，请重新浏览文件夹。");
        string[] roots;
        if (requested.Length == 0) roots = policy.FileLocations().Select(l => l.Path).ToArray();
        else if (policy.TryFolder(policy.ResolveFolder(requested), out var resolved)) roots = [resolved];
        else throw new InvalidOperationException("文件夹不存在、当前 Windows 账号无法访问，或未在本机允许范围内。");
        var files = new JsonArray();
        var directories = new JsonArray();
        var scanned = 0;
        var matched = 0;
        var more = false;
        var incomplete = false;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var old in _files.Where(pair => now - pair.Value.ObservedAt >= 120000).Select(pair => pair.Key).ToArray()) _files.Remove(old);
        var options = new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | (policy.AllowAllFolders ? 0 : FileAttributes.Hidden | FileAttributes.System) };
        foreach (var folder in roots.Where(policy.FolderAllowed))
        {
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (!visited.Add(path)) continue;
                    if (++scanned > 5000) { incomplete = true; break; }
                    if (!Path.GetFileName(path).Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                    var isDirectory = Directory.Exists(path);
                    var file = isDirectory ? null : policy.ObserveFile(path);
                    if (isDirectory ? !policy.FolderAllowed(path) : file is null) continue;
                    if (matched++ < offset) continue;
                    if (files.Count + directories.Count >= 80) { more = true; break; }
                    if (isDirectory)
                    {
                        directories.Add(new JsonObject { ["name"] = Path.GetFileName(path), ["path"] = path });
                        continue;
                    }
                    var id = Guid.NewGuid().ToString("N");
                    _files[id] = new(path, file!, now);
                    files.Add(new JsonObject { ["id"] = id, ["name"] = Path.GetFileName(path), ["folder"] = folder, ["path"] = path,
                        ["relativePath"] = Path.GetRelativePath(folder, path), ["canOpen"] = ClassroomAgentPolicy.IsDocument(path),
                        ["canRecycle"] = ClassroomAgentFiles.CanRecycle(path, file!) });
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (requested.Length > 0) throw new InvalidOperationException("无法读取这个文件夹，请检查 Windows 文件夹权限或磁盘连接。", error);
                incomplete = true;
            }
            if (scanned > 5000 || more) break;
        }
        return new() { ["files"] = files, ["directories"] = directories, ["searchedFolders"] = new JsonArray(roots.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
            ["fileCount"] = files.Count, ["directoryCount"] = directories.Count,
            ["fileAccess"] = policy.AllowAllFolders ? "all_folders" : "selected_folders", ["truncated"] = more || incomplete,
            ["nextOffset"] = more ? offset + files.Count + directories.Count : null, ["searchIncomplete"] = incomplete, ["verified"] = true,
            ["detail"] = roots.Length == 0 ? "尚未设置可访问文件夹。" : incomplete ? "已返回当前查找到的内容；搜索未覆盖全部文件，请指定更具体的文件夹继续。" :
                more ? "还有更多内容，可从 nextOffset 继续浏览。" : files.Count + directories.Count == 0 ? "所查文件夹中没有匹配的内容。" : "已读取所查文件夹中的文件和子文件夹。" };
    }

    internal static string Text(JsonElement source, string name, int max, bool required = true)
    {
        if (!source.TryGetProperty(name, out var node)) return required ? throw new InvalidOperationException("缺少操作参数：" + name) : "";
        if (node.ValueKind != JsonValueKind.String || node.GetString() is not string value || value.Length > max || required && string.IsNullOrWhiteSpace(value) || value.Contains('\0'))
            throw new InvalidOperationException("操作参数格式不正确：" + name);
        return value;
    }

    private void ReserveReceipt(ReceiverConfig config, Guid operationId)
    {
        var folder = Path.Combine(_stateRoot, "receipts", ClassroomAgentPolicy.Identity(config.Endpoint + "|" + config.DeviceId + "|" + config.ClassId));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, operationId.ToString("D") + ".json");
        try { using var record = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException) when (File.Exists(path))
        { throw new InvalidOperationException("此操作编号已处理，未重复执行；请核对先前操作的结果。"); }
        PruneReceipts(folder);
    }
    private static void PruneReceipts(string folder)
    {
        try { foreach (var path in new DirectoryInfo(folder).EnumerateFiles("*.json").Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))) path.Delete(); }
        catch (IOException) { }
    }
    public void Dispose()
    {
        lock (_stopGate)
        {
            _disposed = true;
            _active?.Cancel();
            _windows.Reset();
        }
    }
}
