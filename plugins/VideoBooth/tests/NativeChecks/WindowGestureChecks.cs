using System.Runtime.InteropServices;
using System.Text.Json;
using ICeClass.VideoBooth;
using ICeClass.VideoBooth.Transport;

internal static class WindowGestureChecks
{
    private const double Landscape = 16d / 9, Portrait = 9d / 16;
    private const uint TouchDown = 0x00010006, TouchUpdate = 0x00020006, TouchUp = 0x00040000;

    internal static void CheckGeometry()
    {
        var area = new Rectangle(-1920, 0, 1920, 1080);
        foreach (var original in new[] { new Rectangle(-1600, 180, 1280, 720), new Rectangle(-1280, 360, 1280, 720) })
        {
            var reference = new WorkbenchForm.PicturePlacement(original, Landscape, 96);
            for (var turn = 0; turn < 10; turn++)
            {
                var vertical = reference.Fit(area, new Size(360, 200), Portrait, 96);
                if (vertical.Size != new Size(608, 1080) || !area.Contains(vertical) ||
                    reference.Fit(area, new Size(360, 200), Landscape, 96) != original)
                    throw new InvalidOperationException($"Rotation {turn + 1}: {original} → {vertical} → {reference.Fit(area, new Size(360, 200), Landscape, 96)}");
            }
            Program.Expect(true, $"1080p monitor, 10 exact rotations: {original} → 608×1080 → {original}");
        }
        var rounded = new Rectangle(-701, 57, 377, 671);
        var resized = new WorkbenchForm.PicturePlacement(rounded, Portrait, 96);
        Program.Expect(resized.Fit(area, new Size(360, 200), Portrait, 96) == rounded,
            "a manually resized odd-pixel portrait returns to its exact rectangle");

        var smallArea = new Rectangle(0, 0, 1024, 768);
        var smallSelection = new Rectangle(24, 24, 944, 688);
        var landscape = LandscapeWithin(smallSelection);
        var smallReference = new WorkbenchForm.PicturePlacement(landscape, Landscape, 96);
        var minimum = new Size(360, 200);
        Program.Expect(landscape == new Rectangle(24, 102, 944, 531) &&
            smallReference.Fit(smallArea, minimum, Portrait, 96) == new Rectangle(280, 0, 432, 768) &&
            smallReference.Fit(smallArea, minimum, Landscape, 96) == landscape,
            "1024×768 monitor: fit the first 16:9 picture within the selection, rotate, and restore it exactly");
    }

    private static Rectangle LandscapeWithin(Rectangle selection)
    {
        var width = Math.Min(selection.Width, (int)Math.Round(selection.Height * Landscape));
        var height = Math.Min(selection.Height, (int)Math.Round(selection.Width / Landscape));
        return new Rectangle(selection.X + (selection.Width - width) / 2,
            selection.Y + (selection.Height - height) / 2, width, height);
    }

    internal static async Task Run(Form owner)
    {
        var area = Screen.FromControl(owner).Bounds;
        var selection = new Rectangle(area.Left + 92, area.Top + 100, 1280, 720);
        if (!area.Contains(selection))
            selection = new Rectangle(area.Left + 24, area.Top + 24,
                Math.Min(1280, area.Width - 80), Math.Min(720, area.Height - 80));
        var directory = Path.Combine(Path.GetTempPath(), "ICeClass.VideoBooth.Gestures", Guid.NewGuid().ToString("N"));
        await using var server = await Task.Run(() => BoothServer.Start(directory));
        using var window = new WorkbenchForm(server, floatingBounds: selection);
        window.Show(owner);
        window.Activate();
        await window.Initialized.WaitAsync(TimeSpan.FromSeconds(35));
        var core = window.Browser.CoreWebView2;
        var dpi = window.DeviceDpi;
        var scale = dpi / 96d;
        Rectangle At(int x, int y, int width, int height) => new(x, y,
            (int)Math.Round(width * scale), (int)Math.Round(height * scale));
        Task<string> Script(string script) => core.ExecuteScriptAsync(script);
        Task Post(object payload) => Script("chrome.webview.postMessage(" + JsonSerializer.Serialize(new { type = "window", payload }) + ")");
        async Task ExpectBounds(Rectangle expected, string label)
        {
            var until = DateTime.UtcNow.AddSeconds(3);
            while (window.Bounds != expected && DateTime.UtcNow < until) await Task.Delay(20);
            Program.Expect(window.Bounds == expected, $"{label}: expected {expected}, actual {window.Bounds}");
        }
        async Task WaitLayout(Size size, bool live)
        {
            var until = DateTime.UtcNow.AddSeconds(3);
            string result;
            bool matches;
            do
            {
                result = await Script($$"""
                    (() => {
                      const ids = {{(live ? "['pauseVideo','moreButton','requestReview','stopVideo','resizeGrip']" : "['startCamera','chooseCamera','resizeGrip']")}};
                      const boxes = ids.map(id => document.getElementById(id).getBoundingClientRect());
                      return {
                        viewport: [innerWidth, innerHeight], dpr: devicePixelRatio,
                        targets: ids.every((id,i) => {
                          const node = document.getElementById(id), r = boxes[i], minimum = id === 'resizeGrip' ? 48 : 44;
                          return r.width >= minimum && r.height >= minimum && r.left >= 0 && r.right <= innerWidth &&
                            r.top >= 0 && r.bottom <= innerHeight &&
                            [[r.left+1, r.y+r.height/2], [r.right-1,r.y+r.height/2], [r.x+r.width/2,r.bottom-1]]
                              .every(([x,y]) => node.contains(document.elementFromPoint(x,y)));
                        }),
                        disjoint: boxes.slice(0,-1).every(r => r.right <= boxes.at(-1).left || r.bottom <= boxes.at(-1).top)
                      };
                    })()
                    """);
                var value = JsonSerializer.Deserialize<JsonElement>(result);
                matches = value.GetProperty("dpr").GetDouble() == scale &&
                    value.GetProperty("viewport").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual([size.Width, size.Height]) &&
                    value.GetProperty("targets").GetBoolean() && value.GetProperty("disjoint").GetBoolean();
                if (!matches) await Task.Delay(30);
            } while (!matches && DateTime.UtcNow < until);
            Program.Expect(matches, $"WinForms/WebView2 {dpi} DPI, {size.Width}×{size.Height} DIP hit targets: {result}");
        }
        async Task Aspect(double ratio, Rectangle expected, string label)
        {
            await Post(new { action = "picture_aspect", ratio });
            await ExpectBounds(expected, label);
        }
        async Task Gesture(string action, string phase, double dx = 0, double dy = 0) =>
            await Post(new { action, phase, dx, dy });
        var savedCursor = Cursor.Position;
        try
        {
            await Gesture("move", "move", 50, 50);
            await ExpectBounds(selection, "move without start is ignored");
            await Gesture("move", "start");
            foreach (var invalid in new[] { "1e999", "16385", "\"10\"" })
                await Script($$"""chrome.webview.postMessage({type:"window",payload:{action:"move",phase:"move",dx:{{invalid}},dy:20} })""");
            await Gesture("move", "end");
            await ExpectBounds(selection, "invalid move deltas leave the window in place");

            var original = LandscapeWithin(selection);
            await Aspect(Landscape, original, "first 16:9 picture within the selection");
            var reference = new WorkbenchForm.PicturePlacement(original, Landscape, dpi);
            var minimum = At(0, 0, 360, 200).Size;
            var vertical = reference.Fit(area, minimum, Portrait, dpi);
            for (var turn = 0; turn < 10; turn++)
            {
                await Aspect(Portrait, vertical, $"portrait {turn + 1}");
                await Aspect(Landscape, original, $"exact landscape restore {turn + 1}");
            }

            await Gesture("move", "start");
            await Gesture("move", "move", 32, 24);
            var moved = original;
            moved.Offset((int)(32 * scale), (int)(24 * scale));
            await ExpectBounds(moved, $"CSS deltas × {scale} move the physical window");
            await Post(new { action = "picture_aspect", ratio = Portrait });
            await ExpectBounds(moved, "portrait waits for the active drag to end");
            await Gesture("move", "end", 32, 24);
            reference = new WorkbenchForm.PicturePlacement(moved, Landscape, dpi);
            vertical = reference.Fit(area, minimum, Portrait, dpi);
            await ExpectBounds(vertical, "deferred portrait uses the new center and original area");
            await Gesture("resize", "start");
            await Gesture("resize", "move", -48, -80);
            await Gesture("resize", "end", -48, -80);
            var proposed = vertical;
            proposed.Size -= At(0, 0, 48, 80).Size;
            var resized = WorkbenchForm.ConstrainPictureResize(proposed, area, minimum, 8, Portrait);
            await ExpectBounds(resized, "a touch resize actively changes the reference size");
            reference = new WorkbenchForm.PicturePlacement(resized, Portrait, dpi);
            await Aspect(Landscape, reference.Fit(area, minimum, Landscape, dpi), "landscape honors the portrait resize");
            await Aspect(Portrait, resized, "return to the actively resized portrait exactly");
            await Gesture("move", "start");
            await Gesture("move", "end", 16384, -16384);
            var clamped = new Rectangle(area.Right - resized.Width, area.Top, resized.Width, resized.Height);
            await ExpectBounds(clamped, "pointer movement clamps to the current monitor");
            await Aspect(Landscape, new WorkbenchForm.PicturePlacement(clamped, Portrait, dpi).Fit(area, minimum, Landscape, dpi),
                "portrait movement preserves the active reference area");

            await Post(new { action = "picture_aspect", ratio = 0 });
            await Task.Delay(100);
            var narrow = At(selection.Left, selection.Top, 360, 200);
            await Script("""
                window.__canvas = document.createElement('canvas');
                window.__canvas.width = 360; window.__canvas.height = 200;
                navigator.mediaDevices.getUserMedia = async () => {
                  const canvas = window.__canvas, context = canvas.getContext('2d');
                  const paint = () => { context.fillStyle = '#abc'; context.fillRect(0, 0, canvas.width, canvas.height); };
                  paint(); const stream = canvas.captureStream(30);
                  setInterval(paint, 33);
                  return stream;
                };
                """);
            window.Bounds = At(narrow.X, narrow.Y, 360, 280);
            await Task.Delay(180);
            await WaitLayout(new Size(360, 280), live: false);
            await Script("document.getElementById('startCamera').click()");
            await ExpectBounds(new Rectangle(narrow.X, narrow.Y + (int)(40 * scale), narrow.Width, narrow.Height), "first narrow frame stays inside the selection");
            var settled = window.Bounds;
            await Script("document.getElementById('toggleControls').click(); document.activeElement?.blur()");
            await WaitLayout(new Size(360, 200), live: true);
            await Script("document.getElementById('sourceButton').click()");
            await ExpectBounds(At(settled.X, settled.Y - (int)(40 * scale), 360, 280), "source panel temporarily raises the minimum");
            await Script("document.getElementById('closeSource').click()");
            await ExpectBounds(settled, "closing source restores the exact picture rectangle");
            await Script("document.activeElement?.blur()");
            await CheckTouch(window, ExpectBounds);
            var afterTouch = window.Bounds;
            await Script("window.__canvas.width = 200; window.__canvas.height = 360;");
            await ExpectBounds(new WorkbenchForm.PicturePlacement(afterTouch, 1.8, dpi).Fit(area, minimum, 1 / 1.8, dpi),
                "real WebView2 video resize follows the last touch position");
            await Script("window.__canvas.width = 360; window.__canvas.height = 200;");
            await ExpectBounds(afterTouch, "returning video frames restore original size and touch position");
        }
        finally
        {
            Cursor.Position = savedCursor;
            window.Close();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!window.IsDisposed && DateTime.UtcNow < deadline) await Task.Delay(40);
        }
    }

    private static async Task CheckTouch(WorkbenchForm window, Func<Rectangle, string, Task> expectBounds)
    {
        var core = window.Browser.CoreWebView2;
        if (!InitializeTouchInjection(1, 3)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        foreach (var handle in new[] { false, true })
        {
            var start = window.Bounds;
            var scale = window.DeviceDpi / 96d;
            var cssX = handle ? 27 : 125;
            var cssY = handle ? 27 : 98;
            await core.ExecuteScriptAsync(handle
                ? "if (document.body.classList.contains('controls-collapsed')) document.getElementById('toggleControls').click()"
                : "if (!document.body.classList.contains('controls-collapsed')) document.getElementById('toggleControls').click()");
            await core.ExecuteScriptAsync("document.activeElement?.blur()");
            await Task.Delay(175);
            window.Activate();
            var point = new Point(start.X + (int)Math.Round(cssX * scale), start.Y + (int)Math.Round(cssY * scale));
            Inject(point, TouchDown);
            var contact = point;
            try
            {
                for (var i = 1; i <= 3; i++)
                {
                    var dx = (int)(i * (16 + i * 4) * scale);
                    var dy = (int)(i * (13 + i * 3) * scale);
                    await Task.Delay(85);
                    var next = new Point(point.X + dx, point.Y + dy);
                    Inject(next, TouchUpdate);
                    contact = next;
                    var expected = start;
                    expected.Offset(dx, dy);
                    await expectBounds(expected, $"{window.DeviceDpi} DPI Windows touch {(handle ? "handle" : "canvas")} sample {i}");
                }
            }
            finally
            {
                await Task.Delay(45);
                try { Inject(contact, TouchUp); }
                catch (System.ComponentModel.Win32Exception error) { Console.Error.WriteLine(error.Message); }
            }
            await Task.Delay(150);
            Program.Expect(await core.ExecuteScriptAsync("document.body.classList.contains('controls-collapsed')") == (handle ? "false" : "true"),
                "Windows touch drag does not toggle the toolbar on release");
        }
    }

    private static void Inject(Point location, uint flags)
    {
        var contact = new TouchContact
        {
            Pointer = new PointerInfo { Type = 2, Flags = flags, Pixel = location },
            Mask = 1,
            Contact = new NativeRect { Left = location.X - 2, Top = location.Y - 2, Right = location.X + 2, Bottom = location.Y + 2 },
        };
        if (!InjectTouchInput(1, [contact])) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), $"Inject {flags:x}: {location}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        internal uint Type, Id, Frame, Flags;
        internal IntPtr SourceDevice, TargetWindow;
        internal Point Pixel, Himetric, PixelRaw, HimetricRaw;
        internal uint Time, HistoryCount;
        internal int InputData;
        internal uint KeyStates;
        internal ulong PerformanceCount;
        internal uint ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TouchContact
    {
        internal PointerInfo Pointer;
        internal uint Flags, Mask;
        internal NativeRect Contact, ContactRaw;
        internal uint Orientation, Pressure;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InitializeTouchInjection(uint count, uint feedbackMode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InjectTouchInput(uint count, [In] TouchContact[] contacts);
}
