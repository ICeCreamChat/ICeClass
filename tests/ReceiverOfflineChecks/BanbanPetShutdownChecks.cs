using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ICeClass.Receiver;

internal static class BanbanPetShutdownChecks
{
    internal static int Run(string output)
    {
        var directory = Path.GetFullPath(output);
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("ICECLASS_ACCEPTANCE_PROFILE", "1");
        var exitCode = 1;
        var thread = new Thread(() => exitCode = AppBuilder.Configure<IslandCheckHost>().UsePlatformDetect()
            .AfterSetup(_ => Dispatcher.UIThread.Post(() => Check(directory)))
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return exitCode;
    }

    private static void Check(string directory)
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var binding = new ReceiverConfig { Endpoint = "http://127.0.0.1:1", DeviceId = "banban-shutdown-check",
            ClassId = "fixture", ClassName = "隔离验收", DeviceToken = "fixture" };
        var failures = 0;
        try
        {
            foreach (var expanded in new[] { false, true })
            foreach (var closeFirst in new[] { true, false })
            {
                var name = $"{(expanded ? "expanded" : "collapsed")}-{(closeFirst ? "close-first" : "shutdown-first")}";
                try
                {
                    CheckOrder(Path.Combine(directory, name + ".json"), binding, expanded, closeFirst);
                    Console.WriteLine("PASS Banban shutdown " + name);
                }
                catch (Exception error)
                {
                    failures++;
                    Console.Error.WriteLine($"FAIL Banban shutdown {name}: {error}");
                }
            }
        }
        finally
        {
            CardQuizService.Stop();
            desktop.Shutdown(failures == 0 ? 0 : 1);
        }
    }

    private static void CheckOrder(string path, ReceiverConfig binding, bool expanded, bool closeFirst)
    {
        File.WriteAllText(path, """{"Visible":true,"SizePercent":95,"WheelSizePercent":130}""");
        var pet = new BanbanPetWindow(() => { }, () => { }, () => { }, _ => { }, path, binding) { Opacity = 0 };
        var closed = 0;
        pet.Closed += (_, _) => closed++;
        pet.ShowPet(false);
        Require(pet.TryGetPlatformHandle() is not null, "Expected a live HWND before shutdown.");
        var savedPosition = pet.Position;
        var movedPosition = new PixelPoint(savedPosition.X, savedPosition.Y - 42);
        pet.Position = movedPosition;
        pet.SetClassroomExpanded(expanded);
        Require(pet.ClassroomExpanded == expanded, "Expected the requested initial wheel state.");
        var savedContents = File.ReadAllText(path);

        if (closeFirst)
        {
            // Use the lifetime's actual close reason. The public Close() normally hides the pet.
            var close = typeof(Window).GetMethod("CloseCore", BindingFlags.Instance | BindingFlags.NonPublic)!;
            close.Invoke(pet, [WindowCloseReason.ApplicationShutdown, true, false]);
            Require(closed == 1 && pet.TryGetPlatformHandle() is null, "Expected a disposed HWND before Shutdown().");
        }
        pet.Shutdown();
        if (!closeFirst) pet.Close();
        pet.Shutdown();
        Require(closed == 1 && pet.TryGetPlatformHandle() is null, "Expected exactly one native close.");
        Require(pet.ClassroomHost is null && !pet.ClassroomExpanded, "Expected the closed pet to release its classroom host.");

        var contents = File.ReadAllText(path);
        using var preferences = JsonDocument.Parse(contents);
        var saved = preferences.RootElement;
        var expectedPosition = closeFirst ? savedPosition : movedPosition;
        Require(saved.GetProperty("X").GetInt32() == expectedPosition.X && saved.GetProperty("Y").GetInt32() == expectedPosition.Y,
            "Expected the saved companion position, independent of the wheel's placement.");
        Require(saved.GetProperty("Visible").GetBoolean() && saved.GetProperty("SizePercent").GetInt32() == 95 &&
            saved.GetProperty("WheelSizePercent").GetInt32() == 130 && !File.Exists(path + ".tmp"),
            "Expected valid persisted preferences and no temporary write.");
        Require(!closeFirst || contents == savedContents, "Expected shutdown after close to preserve the saved preference file.");
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
