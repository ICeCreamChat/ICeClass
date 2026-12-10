using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using System.Runtime.InteropServices;

namespace ICeClass.Receiver;

/// <summary>Isolate potentially hung COM/UI Automation calls from the receiver.
/// Stopping an operation terminates only this adapter, never the teaching app.</summary>
internal sealed class ClassroomAgentWorker
{
    private static readonly JsonSerializerOptions ProtocolJson = new(JsonSerializerOptions.Default) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const string MathAuthorized = "math-window-authorized";
    private Process? _process;
    private Process? _inFlight;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _exchanges = new(1, 1);

    internal Task<JsonObject> InspectAsync(IReadOnlyList<AgentApplication> apps, CancellationToken token) => Exchange("inspect", null, apps, token);
    internal Task<JsonObject> OperateAsync(string action, JsonElement args, IReadOnlyList<AgentApplication> apps, CancellationToken token) => Exchange(action, args, apps, token);
    internal Task<JsonObject> MathWindowsAsync(IReadOnlyList<AgentApplication> apps, string consentBinding, Guid consentRevision, CancellationToken token)
        => Exchange("math_windows", JsonSerializer.SerializeToElement(new { consentBinding, consentRevision }), apps, token);
    internal Task<JsonObject> MathCaptureAsync(string targetId, IReadOnlyList<AgentApplication> apps, CancellationToken token, Action? onAuthorized = null)
        => Exchange("math_capture", JsonSerializer.SerializeToElement(new { targetId }), apps, token, onAuthorized);

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "An empty assembly location intentionally selects the current executable in a single-file build.")]
    private async Task<JsonObject> Exchange(string action, JsonElement? args, IReadOnlyList<AgentApplication> apps, CancellationToken token,
        Action? onAuthorized = null)
    {
        await _exchanges.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Process worker;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_process is null || _process.HasExited)
                {
                    _process?.Dispose();
                    _process = null;
                    _process = Start();
                }
                worker = _inFlight = _process;
            }
            try
            {
                using var cancelled = token.Register(() => Terminate(worker));
                token.ThrowIfCancellationRequested();
                var payload = JsonSerializer.Serialize(new { action, args, applications = apps }, ProtocolJson);
                await worker.StandardInput.WriteLineAsync(payload.AsMemory(), token).ConfigureAwait(false);
                await worker.StandardInput.FlushAsync(token).ConfigureAwait(false);
                var line = await worker.StandardOutput.ReadLineAsync(token).ConfigureAwait(false);
                var ready = action == "math_capture" && line == MathAuthorized;
                if (ready)
                {
                    token.ThrowIfCancellationRequested();
                    onAuthorized?.Invoke();
                    line = await worker.StandardOutput.ReadLineAsync(token).ConfigureAwait(false);
                }
                if (line is null || line.Length > (action == "math_capture" ? 3 * 1024 * 1024 : 768 * 1024))
                    throw new InvalidDataException("应用适配器连接中断，请重新查看窗口。");
                var reply = JsonNode.Parse(line) as JsonObject ?? throw new InvalidDataException("应用适配器结果无效。");
                if (reply["error"] is JsonValue error && error.TryGetValue<string>(out var message))
                    throw new AdapterRejectedException(message);
                if (action == "math_capture" && !ready) throw new InvalidDataException("应用适配器未确认取图权限。");
                if (reply["result"] is not JsonObject result) throw new InvalidDataException("应用适配器没有返回结果。");
                reply.Remove("result"); // The caller puts this node into its own reply.
                return result;
            }
            catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            catch (Exception error) when (error is not AdapterRejectedException and not OutOfMemoryException)
            {
                Terminate(worker);
                throw new InvalidOperationException("应用适配器连接中断，请重新查看窗口。", error);
            }
            finally
            {
                lock (_gate)
                {
                    _inFlight = null;
                    if (!ReferenceEquals(_process, worker)) worker.Dispose();
                }
            }
        }
        finally { _exchanges.Release(); }
    }

    private sealed class AdapterRejectedException(string message) : InvalidOperationException(message);

    private static Process Start()
    {
        var assembly = typeof(Program).Assembly.Location;
        var executable = string.IsNullOrEmpty(assembly) ? Environment.ProcessPath! : Path.ChangeExtension(assembly, ".exe");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = AppContext.BaseDirectory };
        if (!File.Exists(executable))
        {
            start.FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Environment.ProcessPath!;
            start.ArgumentList.Add(assembly);
        }
        start.ArgumentList.Add("--banban-computer-worker");
        var runtimeRoot = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        if (File.Exists(Path.Combine(runtimeRoot, "dotnet.exe")))
        {
            start.Environment["DOTNET_ROOT"] = runtimeRoot;
            start.Environment["DOTNET_ROOT_X64"] = runtimeRoot;
        }
        var process = Process.Start(start) ?? throw new InvalidOperationException("应用适配器未能启动。");
        _ = process.StandardError.ReadToEndAsync();
        return process;
    }

    private void Terminate(Process process)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_process, process)) return;
            _process = null;
            try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            if (!ReferenceEquals(_inFlight, process)) process.Dispose();
        }
    }
    internal void Reset()
    {
        lock (_gate) if (_process is { } process) Terminate(process);
    }

    internal static void Run()
    {
        // This is a hidden WinExe with redirected pipes, not an attached console.
        // Setting Console.InputEncoding calls SetConsoleCP and fails without one.
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var adapter = new ClassroomAgentWindows();
        string? line;
        while ((line = input.ReadLine()) is not null)
        {
            JsonObject reply;
            try
            {
                if (line.Length > 60000) throw new InvalidOperationException("操作参数过长。");
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var action = ClassroomAgentService.Text(root, "action", 80);
                var apps = root.GetProperty("applications").Deserialize<List<AgentApplication>>() ?? [];
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(19));
                var result = action == "describe_capture_target" ? adapter.DescribeCaptureTarget(root.GetProperty("args"), apps) :
                    action == "math_windows" ? adapter.MathWindowsAsync(apps, root.GetProperty("args").GetProperty("consentBinding").GetString()!,
                        root.GetProperty("args").GetProperty("consentRevision").GetGuid(), limit.Token).GetAwaiter().GetResult() :
                    action == "math_capture" ? adapter.MathCaptureAsync(root.GetProperty("args").GetProperty("targetId").GetString()!, apps,
                        limit.Token, () => output.WriteLine(MathAuthorized)).GetAwaiter().GetResult() :
                    action == "recycle_file" ? ClassroomAgentFiles.Recycle(root.GetProperty("args"), apps, limit.Token) :
                    action == "inspect" ? adapter.InspectAsync(apps, limit.Token).GetAwaiter().GetResult() :
                    adapter.OperateAsync(action, root.GetProperty("args"), apps, limit.Token).GetAwaiter().GetResult();
                reply = new() { ["result"] = result };
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) { reply = new() { ["error"] = error.Message }; }
            output.WriteLine(reply.ToJsonString(ProtocolJson));
        }
    }
}
