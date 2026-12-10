using System.IO.Pipes;
using ICeClass.Desktop;
using DesktopProgram = ICeClass.Desktop.Program;

internal static class PortableDesktopChecks
{
    internal static async Task<int> RunAsync()
    {
        const string endpoint = "http://127.0.0.1:8838";
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ICeClass-USB-" + Guid.NewGuid().ToString("N")));
        var directory = Path.Combine(root, "Desktop");
        var previousRoot = Environment.GetEnvironmentVariable(LaunchOptions.PortableRootVariable);
        var checks = 0;
        void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); checks++; }

        try
        {
            Environment.SetEnvironmentVariable(LaunchOptions.PortableRootVariable, null);
            var review = LaunchOptions.Parse(["--data-dir", directory]);
            Assert(review.Review && !review.Portable, "A custom directory alone selects Review");

            Environment.SetEnvironmentVariable(LaunchOptions.PortableRootVariable, root);
            var normal = LaunchOptions.Parse([]);
            Assert(!normal.Portable && !normal.Review, "An inherited USB root alone leaves a normal launch unchanged");
            var otherDirectory = Path.Combine(root, "Desktop-review");
            Assert(LaunchOptions.Parse(["--data-dir", otherDirectory]).InstanceName == review.InstanceName,
                "A different explicit directory keeps the existing Review scope");

            var portable = LaunchOptions.Parse(["--data-dir", directory, "--server", endpoint]);
            Assert(portable.Portable && !portable.Review && portable.DataDirectory == directory && portable.Endpoint == endpoint,
                "The launcher directory and root select the isolated USB profile");
            Assert(portable.InstanceName != normal.InstanceName && portable.InstanceName != review.InstanceName,
                "The USB instance scope is separate from installed and Review copies");
            Assert(portable.RestartArguments().Contains(directory) && portable.RestartArguments().Contains(endpoint),
                "Desktop restarts preserve the USB directory and endpoint");
            var sameDirectory = Path.Combine(root.ToUpperInvariant(), ".", "desktop") + Path.DirectorySeparatorChar;
            Assert(LaunchOptions.Parse(["--data-dir", sameDirectory]).InstanceName == portable.InstanceName,
                "Windows path case, dot segments and trailing separators share the same USB instance scope");

            var otherRoot = root + "1";
            Environment.SetEnvironmentVariable(LaunchOptions.PortableRootVariable, otherRoot);
            var other = LaunchOptions.Parse(["--data-dir", Path.Combine(otherRoot, "Desktop")]);
            Assert(other.Portable && other.InstanceName != portable.InstanceName, "Each USB runtime root gets its own scope");
            Environment.SetEnvironmentVariable(LaunchOptions.PortableRootVariable, root);

            Assert(DesktopProgram.Main(["--portable-exit", "--data-dir", otherDirectory]) == 3,
                "The portable exit command refuses a Review directory");
            using (var pipe = new NamedPipeServerStream(portable.InstanceName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                var request = new byte[1];
                async Task<int> ReadRequestAsync()
                {
                    await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
                    return await pipe.ReadAsync(request, timeout.Token).ConfigureAwait(false);
                }

                var reading = ReadRequestAsync();
                Assert(DesktopProgram.Main(["--portable-exit", "--data-dir", sameDirectory, "--server", endpoint]) == 0,
                    "The portable exit command reports a sent request");
                Assert(await reading == 1 && request[0] == DesktopProgram.ExitPortableInstance,
                    "The current-user pipe receives the quit command");
            }
            Assert(DesktopProgram.Main(["--portable-exit", "--data-dir", directory]) == 3 && !Directory.Exists(root),
                "An absent pipe returns 3 without starting Desktop or creating profile files");
        }
        finally { Environment.SetEnvironmentVariable(LaunchOptions.PortableRootVariable, previousRoot); }
        return checks;
    }
}
