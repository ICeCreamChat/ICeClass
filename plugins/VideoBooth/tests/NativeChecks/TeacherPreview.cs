using System.IO.Pipes;
using System.Text.Json;
using ICeClass.VideoBooth;
using ICeClass.VideoBooth.Transport;
using Microsoft.Web.WebView2.Core;

// This fixture is built only by NativeChecks. The real workbench receives a
// synthetic camera and a local pipe with deterministic, clearly labelled replies.
internal static class TeacherPreview
{
    public static int Run(string? checkFolder = null)
    {
        Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
            "--use-fake-device-for-media-stream --disable-background-networking");
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        var directory = Path.Combine(Path.GetTempPath(), "ICeClass.TeacherPreview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var settings = new BoothHostSettings(null, LoopbackOnly: true);
        var server = Task.Run(() => BoothServer.Start(directory, true, settings)).GetAwaiter().GetResult();
        try
        {
            var name = "ICeClass.Local.Preview." + Guid.NewGuid().ToString("N");
            using var host = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            // Connect sends the initial hello before it returns. The server must
            // already be reading even when the OS has no pipe buffer available.
            using var lifetime = new CancellationTokenSource();
            var serving = Task.Run(async () =>
            {
                await host.WaitForConnectionAsync(lifetime.Token);
                await Serve(host, lifetime.Token);
            });
            using var client = Task.Run(() => IceClassPipeClient.Connect(name))
                .WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            using var window = new WorkbenchForm(directory, Task.FromResult(server), client, null, hostCamera: false, host: settings)
                { Enabled = false, Text = "视频展台 · 本机演示（预设点评）" };
            window.FormClosed += (_, _) => lifetime.Cancel();
            window.Shown += async (_, _) =>
            {
                try
                {
                    await window.Initialized.WaitAsync(TimeSpan.FromSeconds(40));
                    var core = window.Browser.CoreWebView2;
                    if (await core.ExecuteScriptAsync(Camera) != "true") throw new InvalidOperationException("合成镜头未就绪");
                    window.Enabled = true;
                    window.Activate();
                    Console.WriteLine("READY: local workbench, demonstration camera, offline sample responses.");
                    if (checkFolder != null)
                    {
                        await Check(core, checkFolder);
                        Console.WriteLine("PASS: synthetic live, feedback, fold, sample, resume, compare and stop.");
                        window.Close();
                    }
                    await serving;
                }
                catch (Exception) when (lifetime.IsCancellationRequested) { }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    Environment.ExitCode = 1;
                    window.Close();
                }
            };
            Application.Run(window);
            return Environment.ExitCode;
        }
        finally { Task.Run(async () => await server.DisposeAsync()).GetAwaiter().GetResult(); }
    }

    private static async Task Check(CoreWebView2 core, string output)
    {
        Directory.CreateDirectory(output);
        async Task Until(string predicate)
        {
            for (int i = 0; i < 120; i++)
            {
                if (await core.ExecuteScriptAsync(predicate) == "true") return;
                await Task.Delay(100);
            }
            throw new TimeoutException(predicate);
        }
        async Task Click(params string[] ids)
        {
            foreach (var id in ids)
            {
                await Until($"!document.getElementById('{id}').disabled && document.getElementById('{id}').checkVisibility()");
                await core.ExecuteScriptAsync($"document.getElementById('{id}').click()");
            }
        }
        async Task Snapshot(string file)
        {
            await Task.Delay(320);
            await using var image = new FileStream(Path.Combine(output, file + ".png"), FileMode.CreateNew);
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
        }
        await Until("!document.getElementById('video').srcObject");
        await Snapshot("start");
        await Click("startCamera");
        await Until("document.getElementById('video').videoWidth === 960 && !document.getElementById('requestReview').disabled");
        await Snapshot("live");
        await Click("requestReview");
        await Until("document.getElementById('reviewMessage').innerText.includes('拼写')");
        await Until("document.getElementById('reviewQuestion').hidden");
        await Snapshot("feedback");
        await Click("toggleReview");
        await Until("!document.getElementById('reviewDetails').checkVisibility()");
        await Click("toggleReview", "moreButton", "comparisonTools", "sampleSave");
        await Until("document.getElementById('sampleSave').disabled && !document.getElementById('sampleClear').disabled");
        await Click("resumeReview");
        await Until("document.getElementById('frozenFrame').hidden");
        await Click("pauseVideo", "moreButton", "comparisonTools", "sampleCompare");
        await Until("document.getElementById('reviewMessage').innerText.includes('交换')");
        await Snapshot("comparison");
        await Click("resumeReview", "moreButton", "selectFocus", "requestReview");
        await Until("document.getElementById('reviewMessage').innerText.includes('框里')");
        await Snapshot("focus");
        await Click("stopVideo");
        await Until("!document.getElementById('video').srcObject && document.getElementById('reviewPanel').hidden");
    }

    private static async Task Serve(Stream host, CancellationToken token)
    {
        async Task Send(string type, object body)
        {
            await host.WriteAsync(IceClassProtocol.Encode(type, body, Guid.NewGuid().ToString("N")), token);
            await host.FlushAsync(token);
        }
        while (await IceClassProtocol.ReadAsync(host, token) is { } item)
        {
            var body = item.GetProperty("payload");
            switch (item.GetProperty("type").GetString())
            {
                case "camera_requested":
                    await Send("camera_access", new { id = body.GetProperty("id").GetString(), released = false });
                    break;
                case "review_requested":
                    await Send("freeze_frame", new { generation = body.GetProperty("generation"),
                        acceptHeldFrame = true, supportsReviewContext = true });
                    break;
                case "frame":
                    var generation = body.GetProperty("generation").GetInt64();
                    var compare = body.TryGetProperty("comparisons", out _);
                    var focused = body.TryGetProperty("focus", out _);
                    await Task.Delay(550, token);
                    await Send("review_state", new {
                        generation, state = "complete", verdict = "correct", hasQuestion = false,
                        strength = compare ? "示例中两种写法的结果都是 5。" : focused
                            ? "示例作业保留了整页，也标出了你想讲的位置。"
                            : "把 3 和 2 相加，结果 5 正确。good 和 morning 的拼写也正确。",
                        nextStep = compare ? "交换两个加数的位置，和为什么没有变？" : focused
                            ? "这是预设演示。试着说说框里哪一处最值得讲。" : "把问候语单独写成一句话，开头和结尾各要注意什么？",
                        knowledgePoints = compare ? new[] { "加法交换律" } : focused ? new[] { "圈选示例" }
                            : new[] { "整数加法", "英语问候语", "大小写与标点" }
                    });
                    break;
            }
        }
    }

    private const string Camera = """
        (() => {
          const byId = id => document.getElementById(id);
          const name = '课堂演示 · 合成作业';
          for (const id of ['phoneSource', 'choosePhone', 'openWorkshop', 'openWorkshopEmpty', 'pptReview', 'listenLesson']) {
            const button = byId(id);
            if (!button) continue;
            button.title = '演示仅使用合成作业，不连接外部设备';
            button.disabled = true;
            button.addEventListener('click', event => { event.preventDefault(); event.stopImmediatePropagation(); }, true);
          }
          const note = document.createElement('div');
          note.textContent = '本机演示 · 合成作业与预设点评';
          note.style.cssText = 'position:fixed;top:16%;left:50%;transform:translateX(-50%);white-space:nowrap;color:#365b78;font-size:14px';
          byId('empty').append(note);
          Object.defineProperty(navigator.mediaDevices, 'enumerateDevices', {value:async () =>
            [{kind:'videoinput',label:name,deviceId:'demo'}]});
          Object.defineProperty(navigator.mediaDevices, 'getUserMedia', {value:async constraints => {
            if (!constraints?.video || constraints.audio) throw new DOMException('演示不收音', 'NotAllowedError');
            const canvas = document.createElement('canvas');
            canvas.width = 960; canvas.height = 720;
            const ctx = canvas.getContext('2d');
            let next = false, last = null;
            const draw = () => {
              const frozen = byId('frozenFrame');
              if (frozen.hidden) last = null;
              else if (last === null) { next = !next; last = true; }
              ctx.fillStyle = '#fffefa'; ctx.fillRect(0, 0, 960, 720);
              ctx.fillStyle = '#58748b'; ctx.font = '22px "Microsoft YaHei UI"';
              ctx.fillText('本机演示  ·  合成作业  ·  预设点评', 70, 132);
              ctx.strokeStyle = '#d3e4ee';
              for (let y = 190; y < 640; y += 104) { ctx.beginPath(); ctx.moveTo(68,y); ctx.lineTo(892,y); ctx.stroke(); }
              ctx.fillStyle = '#284868'; ctx.font = 'italic 60px "Segoe Print",cursive';
              ctx.fillText('good morning', 156, 282);
              ctx.font = '68px "Segoe Print",cursive';
              ctx.fillText(next ? '2 + 3 = 5' : '3 + 2 = 5', 156, 482);
            };
            draw();
            const stream = canvas.captureStream(12), timer = setInterval(draw, 90);
            const track = stream.getVideoTracks()[0], stop = track.stop.bind(track);
            track.stop = () => { clearInterval(timer); stop(); };
            Object.defineProperty(track, 'label', {value:name});
            return stream;
          }});
          return true;
        })()
        """;
}
