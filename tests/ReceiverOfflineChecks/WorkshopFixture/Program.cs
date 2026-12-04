if (args is ["--iceclass-pipe", _, "--data", _] or ["--iceclass-pipe", _, "--data", _, "--prepare"])
    await WorkshopLifecycleChecks.FakePluginAsync(args[1]);
else
    Environment.ExitCode = 1;
