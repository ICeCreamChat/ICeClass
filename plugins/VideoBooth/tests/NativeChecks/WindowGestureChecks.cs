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

        foreach (var (workArea, dpi, label) in new[]
        {
            (new Rectangle(0, 0, 1920, 1040), 96, "1080p 96 DPI"),
            (new Rectangle(0, 0, 1920, 1020), 120, "1080p 120 DPI (125%)"),
            (new Rectangle(0, 0, 1920, 1020), 144, "1080p 144 DPI (150%)"),
            (new Rectangle(0, 0, 3840, 2080), 192, "4K 192 DPI (200%)"),
            (new Rectangle(0, 0, 1024, 728), 96, "1024×728 96 DPI"),
            (new Rectangle(-1920, 0, 1920, 1040), 96, "left negative monitor"),
            (new Rectangle(0, -1080, 1920, 1040), 144, "top negative monitor 150%"),
        })
        {
            var stage = WorkbenchForm.ReviewStageBounds(workArea, dpi);
            Program.Expect(workArea.Contains(stage) &&
                stage.Width >= Math.Min(workArea.Width - (int)Math.Round(48 * dpi / 96d), (int)Math.Round(960 * dpi / 96d)) &&
                stage.Height >= Math.Min(workArea.Height - (int)Math.Round(48 * dpi / 96d), (int)Math.Round(580 * dpi / 96d)) &&
                Math.Abs((stage.Left + stage.Right) - (workArea.Left + workArea.Right)) <= 2 &&
                Math.Abs((stage.Top + stage.Bottom) - (workArea.Top + workArea.Bottom)) <= 2,
                $"review stage centers within working area on {label}: {stage}");
        }

        // Multi-monitor & mixed-DPI restore checks (negative left/top coords, DPI scaling, unplugged monitor).
        var primary = new WorkbenchForm.MonitorArea(@"\\.\DISPLAY1", new Rectangle(0, 0, 1920, 1080), new Rectangle(0, 0, 1920, 1040));
        var leftMon = new WorkbenchForm.MonitorArea(@"\\.\DISPLAY2", new Rectangle(-1920, 0, 1920, 1080), new Rectangle(-1920, 0, 1920, 1040));
        var topMon = new WorkbenchForm.MonitorArea(@"\\.\DISPLAY3", new Rectangle(0, -1440, 2560, 1440), new Rectangle(0, -1440, 2560, 1380));
        var monitors = new[] { primary, leftMon, topMon };

        var leftBounds = new Rectangle(-1400, 160, 640, 360);
        var leftSaved = new WorkbenchForm.SavedPlacement(leftBounds, leftMon.DeviceName, 96);
        var leftRef = new WorkbenchForm.PicturePlacement(leftBounds, Landscape, 96);
        var resolvedLeft = WorkbenchForm.ResolveMonitor(leftSaved, monitors, primary);
        Program.Expect(resolvedLeft.DeviceName == leftMon.DeviceName, "resolve keeps original left negative monitor");
        var restoredLeft = WorkbenchForm.RestorePlacementBounds(leftSaved, leftRef, Landscape, resolvedLeft, new Size(360, 200), new Size(360, 280), 96);
        Program.Expect(restoredLeft == leftBounds && restoredLeft.X < 0,
            $"left negative monitor restores exact float without clamping X to zero: {restoredLeft}");

        var topBounds = new Rectangle(320, -1100, 960, 540);
        var topSaved = new WorkbenchForm.SavedPlacement(topBounds, topMon.DeviceName, 144);
        var topRef = new WorkbenchForm.PicturePlacement(topBounds, Landscape, 144);
        var resolvedTop = WorkbenchForm.ResolveMonitor(topSaved, monitors, primary);
        Program.Expect(resolvedTop.DeviceName == topMon.DeviceName, "resolve keeps original top negative monitor");
        var restoredTop = WorkbenchForm.RestorePlacementBounds(topSaved, topRef, Landscape, resolvedTop, new Size(540, 300), new Size(540, 420), 144);
        Program.Expect(restoredTop == topBounds && restoredTop.Y < 0,
            $"top negative monitor restores exact float without clamping Y to zero: {restoredTop}");

        // Mixed DPI scaling: 96 DPI saved float restored onto a 144 DPI (150%) monitor scales logical size by 1.5x.
        var scaled150 = WorkbenchForm.RestorePlacementBounds(leftSaved, leftRef, Landscape,
            new WorkbenchForm.MonitorArea(leftMon.DeviceName, leftMon.Bounds, leftMon.WorkingArea),
            new Size(540, 300), new Size(540, 420), 144);
        Program.Expect(Math.Abs(scaled150.Width - 960) <= 2 && Math.Abs(scaled150.Height - 540) <= 2 && leftMon.Bounds.Contains(scaled150),
            $"96->144 DPI scales float proportionally while staying inside negative monitor: {scaled150}");
        var noReference = WorkbenchForm.RestorePlacementBounds(leftSaved, null, Landscape, leftMon,
            new Size(540, 300), new Size(540, 420), 144);
        Program.Expect(noReference == scaled150, "a cleared picture reference preserves the same physical center across DPI changes");

        // Idle restore when aspect became 0 (stop during review stage) enforces idle minimum at saved center.
        var tinyBounds = new Rectangle(-1200, 220, 360, 200);
        var tinySaved = new WorkbenchForm.SavedPlacement(tinyBounds, leftMon.DeviceName, 96);
        var idleRestored = WorkbenchForm.RestorePlacementBounds(tinySaved, null, 0, leftMon, new Size(360, 200), new Size(360, 280), 96);
        Program.Expect(idleRestored.Width == 360 && idleRestored.Height == 280 && idleRestored.X == -1200 && idleRestored.Y == 180 && leftMon.WorkingArea.Contains(idleRestored),
            $"idle restore expands 360x200 live float symmetrically to 360x280 on negative monitor: {idleRestored}");

        // Unplugged secondary monitor falls back cleanly into primary working area.
        var unplugged = WorkbenchForm.ResolveMonitor(leftSaved, [primary], primary);
        Program.Expect(unplugged.DeviceName == primary.DeviceName, "unplugged secondary monitor falls back to primary");
        var fallbackRestored = WorkbenchForm.RestorePlacementBounds(leftSaved, leftRef, Landscape, unplugged, new Size(360, 200), new Size(360, 280), 96);
        Program.Expect(primary.Bounds.Contains(fallbackRestored) && fallbackRestored.Size == leftBounds.Size,
            $"unplugged monitor fallback clamps into primary while preserving float size: {fallbackRestored}");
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
            await Script("document.getElementById('moreButton').click();document.getElementById('sourceButton').click()");
            await ExpectBounds(At(settled.X, settled.Y - (int)(40 * scale), 360, 280), "source panel temporarily raises the minimum");
            await Script("document.getElementById('closeSource').click()");
            await ExpectBounds(settled, "closing source restores the exact picture rectangle");
            await Post(new { action = "review_stage", open = true });
            var stageBounds = WorkbenchForm.ReviewStageBounds(Screen.FromControl(window).WorkingArea, dpi);
            await ExpectBounds(stageBounds, "review stage expands cleanly within the current working area");
            await Post(new { action = "review_stage", open = false });
            await ExpectBounds(settled, "closing review stage restores the exact picture rectangle");

            // P1-2: Dragging and resizing inside review stage, interrupted by exit + late stale end, must never pollute float reference.
            await Post(new { action = "review_stage", open = true });
            await ExpectBounds(stageBounds, "re-entering review stage for drag-interrupt check");
            await Post(new { action = "review_stage", open = true }); // Duplicate open must not overwrite preReviewRestore.
            await Gesture("move", "start");
            await Gesture("move", "move", 48, 36);
            await Post(new { action = "review_stage", open = false });
            await ExpectBounds(settled, "exiting review stage mid-drag immediately restores exact float");
            await Gesture("move", "move", 96, 72);
            await Gesture("move", "end", 96, 72);
            await Task.Delay(80);
            await ExpectBounds(settled, "late stale move/end after stage exit does not move restored float");

            // P1-2: Resizing inside stage then exiting mid-resize must not pollute referencePicture.
            await Post(new { action = "review_stage", open = true });
            await ExpectBounds(stageBounds, "re-entering review stage for resize-interrupt check");
            await Gesture("resize", "start");
            await Gesture("resize", "move", -80, -60);
            await Post(new { action = "review_stage", open = false });
            await ExpectBounds(settled, "exiting review stage mid-resize restores exact float");
            await Gesture("resize", "end", -80, -60);
            await Task.Delay(80);
            await ExpectBounds(settled, "late stale resize/end after stage exit does not alter restored float");

            // P1-2: source_panel open before entering review_stage must not overwrite preReviewRestore.
            await Post(new { action = "source_panel", open = true });
            await ExpectBounds(At(settled.X, settled.Y - (int)(40 * scale), 360, 280), "source panel expands narrow float before stage");
            await Post(new { action = "review_stage", open = true });
            await ExpectBounds(stageBounds, "review stage opens cleanly while source panel is open");
            await Post(new { action = "review_stage", open = false });
            await Post(new { action = "source_panel", open = false });
            await ExpectBounds(settled, "closing stage then source panel restores exact original float");

            await Post(new { action = "review_stage", open = true });
            await ExpectBounds(stageBounds, "review opens before source change");
            await Post(new { action = "source_panel", open = true });
            await Post(new { action = "picture_aspect", ratio = 0 });
            await Post(new { action = "review_stage", open = false });
            await ExpectBounds(At(settled.X, settled.Y - (int)(40 * scale), 360, 280), "source panel retains temporary minimum");
            await Post(new { action = "picture_aspect", ratio = 1.8 });
            await Post(new { action = "source_panel", open = false });
            await ExpectBounds(settled, "source change and stage exit share the original float restore");

            // P1-2: Minimizing while in review stage, exiting stage while minimized, then restoring to Normal executes once cleanly.
            await Post(new { action = "review_stage", open = true });
            await ExpectBounds(stageBounds, "enter stage before minimize");
            window.WindowState = FormWindowState.Minimized;
            await Task.Delay(120);
            await Post(new { action = "review_stage", open = false });
            await Task.Delay(120);
            Program.Expect(window.WindowState == FormWindowState.Minimized, "exiting review stage while minimized stays minimized");
            window.WindowState = FormWindowState.Normal;
            await ExpectBounds(settled, "restoring from minimized applies deferred float restore once");

            // P1-2: stop / picture_aspect=0 arriving BEFORE review_stage=false clears aspect while restoring near original float (not stage size).
            await Post(new { action = "review_stage", open = true });
            await ExpectBounds(stageBounds, "enter stage before aspect=0 stop");
            await Post(new { action = "picture_aspect", ratio = 0 });
            await Post(new { action = "review_stage", open = false });
            var expectedIdle = At(settled.X, settled.Y - (int)(40 * scale), 360, 280);
            await ExpectBounds(expectedIdle, "aspect=0 before stage exit restores idle minimum at original float position");
            // Re-establish live aspect (360x200 at settled) before continuing touch checks.
            await Post(new { action = "picture_aspect", ratio = 1.8 });
            await ExpectBounds(settled, "re-applying 1.8 aspect returns to exact settled float");

            // P1-2: Explicit activate with a new selection wins over pending restore and clears review stage cleanly.
            await Post(new { action = "review_stage", open = true });
            await ExpectBounds(stageBounds, "enter stage before explicit activate");
            window.WindowState = FormWindowState.Minimized;
            await Task.Delay(100);
            await Post(new { action = "review_stage", open = false });
            await Task.Delay(80);
            var explicitSelection = At(area.Left + 140, area.Top + 120, 480, 320);
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                x = explicitSelection.X, y = explicitSelection.Y,
                width = explicitSelection.Width, height = explicitSelection.Height
            })))
            {
                await window.ActivateWindow(doc.RootElement);
            }
            // ActivateWindow fits the active 1.8 picture into the explicit selection rectangle.
            var expectedExplicitBounds = new Rectangle(
                explicitSelection.X + (explicitSelection.Width - At(0, 0, 480, 267).Width) / 2,
                explicitSelection.Y + (explicitSelection.Height - At(0, 0, 480, 267).Height) / 2,
                At(0, 0, 480, 267).Width, At(0, 0, 480, 267).Height);
            Program.Expect(window.WindowState == FormWindowState.Normal &&
                Math.Abs(window.Bounds.X - expectedExplicitBounds.X) <= 2 &&
                Math.Abs(window.Bounds.Y - expectedExplicitBounds.Y) <= 2 &&
                Math.Abs(window.Bounds.Width - expectedExplicitBounds.Width) <= 2 &&
                Math.Abs(window.Bounds.Height - expectedExplicitBounds.Height) <= 2,
                $"explicit activate wins over pending stage restore: actual {window.Bounds}, expected ~{expectedExplicitBounds}");

            // Exercise the HWND boundary itself, including a stale move arriving after activate.
            await Post(new { action = "review_stage", open = true });
            await ExpectBounds(stageBounds, "stage opens before WM_ENTERSIZEMOVE");
            SendMessage(window.Handle, 0x0231, 0, 0);
            try
            {
                using var activation = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    x = explicitSelection.X, y = explicitSelection.Y,
                    width = explicitSelection.Width, height = explicitSelection.Height
                }));
                await window.ActivateWindow(activation.RootElement);
                window.Location = new Point(window.Left + 12, window.Top + 13);
            }
            finally { SendMessage(window.Handle, 0x0232, 0, 0); }
            await ExpectBounds(new Rectangle(explicitSelection.X, explicitSelection.Y +
                (explicitSelection.Height - (int)Math.Round(explicitSelection.Width / 1.8)) / 2,
                explicitSelection.Width, (int)Math.Round(explicitSelection.Width / 1.8)),
                "explicit activate survives a late native movement");

            // Restore settled float bounds for the subsequent Windows touch checks.
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                x = settled.X, y = settled.Y, width = settled.Width, height = settled.Height
            })))
            {
                await window.ActivateWindow(doc.RootElement);
            }
            await ExpectBounds(settled, "explicit activate returns cleanly to settled float before touch checks");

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

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
}
