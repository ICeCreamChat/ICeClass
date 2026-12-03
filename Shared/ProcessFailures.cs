namespace ICeClass.Diagnostics;

internal static class ProcessFailures
{
    internal static void Register(Action<string> append)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var detail = args.ExceptionObject as Exception;
            Write(append, $"Unhandled exception (terminating: {args.IsTerminating})", detail);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
            Write(append, "Unobserved background task exception", args.Exception);
    }

    private static void Write(Action<string> append, string message, Exception? error)
    {
        try { append(error is null ? message : $"{message}: {error}"); }
        catch (Exception) { }
    }
}
