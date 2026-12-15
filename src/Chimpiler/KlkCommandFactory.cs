using System.CommandLine;
using System.Text.Json;
using Chimpiler.Bridge;

namespace Chimpiler;

/// <summary>
/// Builds the `chimpiler klk` command tree: the Klk
/// client (signed jobs from a queue, checked by
/// the wrapper core, never a shell), plus `klk setup`, the
/// one-command on-machine setup the owner runs after installing the
/// tool. These commands only run where they are invoked.
/// </summary>
internal static class KlkCommandFactory
{
    public static Command Create()
    {
        var command = new Command("klk",
            "KLK client: run signed, allowlist-checked commands from a job queue (no shell)");

        command.AddCommand(CreateCheck());
        command.AddCommand(CreateRunOnce());
        command.AddCommand(CreateDaemon());
        command.AddCommand(CreateSetup());

        return command;
    }

    private static Option<string> ConfigOption(string description) =>
        new(name: "--config", description: description) { IsRequired = true };

    private static Command CreateCheck()
    {
        var command = new Command("check",
            "Evaluate one command through the wrapper core locally (allowlist, no shell) and print the result as JSON");
        var configOption = ConfigOption("Path to the wrapper config JSON (allowlist, workdir, audit log)");
        var approvedOption = new Option<bool>(
            name: "--approved",
            description: "Assert the owner's chat approval for this exact command (the audit log records the claim)",
            getDefaultValue: () => false);
        var commandArg = new Argument<string>("command", "The raw command string to evaluate");
        command.AddOption(configOption);
        command.AddOption(approvedOption);
        command.AddArgument(commandArg);

        command.SetHandler((string configPath, bool approved, string raw) =>
        {
            try
            {
                var config = WrapperCore.LoadConfig(configPath);
                var result = WrapperCore.Evaluate(config, raw, approved, source: "cli");
                Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["verdict"] = result.Verdict,
                    ["reason"] = result.Reason,
                    ["argv"] = result.Argv,
                    ["exit_code"] = result.ExitCode,
                    ["stdout"] = result.Stdout,
                    ["stderr"] = result.Stderr,
                    ["stdout_truncated"] = result.StdoutTruncated,
                    ["stderr_truncated"] = result.StderrTruncated,
                    ["duration_ms"] = result.DurationMs,
                }));
                Environment.ExitCode = result.Verdict switch
                {
                    "denied" or "rejected" => 126,
                    "error" or "timeout" => 1,
                    _ => result.ExitCode ?? 0,
                };
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, configOption, approvedOption, commandArg);

        return command;
    }

    private static Command CreateRunOnce()
    {
        var command = new Command("run-once",
            "Drain the job queue once: take each job, run it through the wrapper core, post results back (HTTPS API when the config carries api fields, otherwise the local signed-job spool)");
        var configOption = ConfigOption("Path to the bridge client config JSON (api fields or spool fields, plus wrapper config)");
        command.AddOption(configOption);

        command.SetHandler(async (string configPath) =>
        {
            try
            {
                var client = BridgeClientConfig.Load(configPath);
                int handled;
                if (client.UseApi)
                {
                    handled = await client.RunApiOnceAsync(log: Console.Out);
                }
                else
                {
                    var transport = new FileTransport(client.SpoolDir!);
                    var seen = new SeenStore(client.SeenStorePath!);
                    var config = WrapperCore.LoadConfig(client.WrapperConfigPath);
                    handled = Consumer.Drain(transport, client.PublicKey, seen, config,
                        client.OpsStagingDir);
                }
                Console.WriteLine($"Handled {handled} job(s).");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, configOption);

        return command;
    }

    private static Command CreateDaemon()
    {
        var command = new Command("daemon",
            "Poll the job queue continuously (this is the command launchd runs on the Mac)");
        var configOption = ConfigOption("Path to the bridge client config JSON (api fields or spool fields, plus wrapper config)");
        command.AddOption(configOption);

        command.SetHandler(async (string configPath) =>
        {
            try
            {
                var client = BridgeClientConfig.Load(configPath);
                using var cts = new CancellationTokenSource();
                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;
                    cts.Cancel();
                };
                await client.RunDaemonAsync(cts.Token, log: Console.Out);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, configOption);

        return command;
    }

    private static Command CreateSetup()
    {
        var command = new Command("setup",
            "Set up the KLK client on this machine: write the configs in ~/.klk, take the client token once at a hidden prompt, and register the daemon as a per-user service (launchd on macOS, a systemd user unit on Linux, a Task Scheduler logon task on Windows). Re-running repairs in place; --remove unregisters");
        var endpointArg = new Argument<string?>("endpoint",
            "The klkbridge endpoint (for example https://bridge.example.internal). Optional when a bridge config already exists; asked for interactively otherwise")
        { Arity = ArgumentArity.ZeroOrOne };
        var removeOption = new Option<bool>(
            name: "--remove",
            description: "Stop and unregister the daemon service and delete its generated artifact. Configs are kept unless --purge-configs is also given",
            getDefaultValue: () => false);
        var purgeOption = new Option<bool>(
            name: "--purge-configs",
            description: "When removing, also delete the config directory (~/.klk), including the client token, after confirmation",
            getDefaultValue: () => false);
        var yesOption = new Option<bool>(
            name: "--yes",
            description: "Skip confirmation prompts",
            getDefaultValue: () => false);
        command.AddArgument(endpointArg);
        command.AddOption(removeOption);
        command.AddOption(purgeOption);
        command.AddOption(yesOption);

        command.SetHandler((string? endpoint, bool remove, bool purgeConfigs, bool yes) =>
        {
            try
            {
                Environment.ExitCode = RunSetup(endpoint, remove, purgeConfigs, yes);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, endpointArg, removeOption, purgeOption, yesOption);

        return command;
    }

    private static int RunSetup(string? endpointArg, bool remove, bool purgeConfigs, bool yes)
    {
        var platform = SetupCore.DetectPlatform();
        var paths = SetupCore.GetPaths(SetupCore.DefaultHome());
        var runner = new OpsCore.ProcessStepRunner();
        var (toolProgram, toolPrefixArgs) = SetupCore.ResolveToolCommand();

        string identity;
        switch (platform)
        {
            case KlkPlatform.MacOS:
            {
                var id = runner.Run(new[] { "id", "-u" });
                identity = id.ExitCode == 0 ? id.Stdout.Trim() : "";
                if (identity.Length == 0)
                {
                    Console.Error.WriteLine(
                        "Error: could not determine the numeric user id (id -u failed)");
                    return 1;
                }
                break;
            }
            case KlkPlatform.Windows:
                identity = $"{Environment.UserDomainName}\\{Environment.UserName}";
                break;
            default:
                identity = Environment.UserName;
                break;
        }
        var manager = SetupCore.ServiceManagerFor(
            platform, paths, toolProgram, toolPrefixArgs, identity);

        return remove
            ? RunRemove(manager, paths, runner, purgeConfigs, yes)
            : RunInstall(manager, paths, runner, platform, endpointArg);
    }

    private static int RunInstall(
        IKlkServiceManager manager, KlkPaths paths, OpsCore.IStepRunner runner,
        KlkPlatform platform, string? endpointArg)
    {
        Directory.CreateDirectory(paths.ConfigDir);
        SetupCore.RestrictToOwner(paths.ConfigDir, isDirectory: true);

        var existingBridge = ReadIfExists(paths.BridgeConfigPath);
        var existingWrapper = ReadIfExists(paths.WrapperConfigPath);

        // Endpoint: the argument wins, then the existing config,
        // then an interactive prompt.
        string? endpointOverride = null;
        if (!string.IsNullOrWhiteSpace(endpointArg))
        {
            endpointOverride = endpointArg.Trim();
        }
        else if (TryReadEndpoint(existingBridge) is null)
        {
            if (Console.IsInputRedirected)
            {
                Console.Error.WriteLine(
                    "Error: no bridge endpoint was given and no existing bridge " +
                    "config provides one. Pass the endpoint as an argument.");
                return 1;
            }
            Console.Write("Bridge endpoint (for example https://bridge.example.internal): ");
            var entered = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(entered))
            {
                Console.Error.WriteLine("Error: no endpoint given");
                return 1;
            }
            endpointOverride = entered;
        }
        var effectiveEndpoint = endpointOverride ?? TryReadEndpoint(existingBridge)!;
        if (!Uri.TryCreate(effectiveEndpoint, UriKind.Absolute, out var endpointUri)
            || (endpointUri.Scheme != "https" && endpointUri.Scheme != "http"))
        {
            Console.Error.WriteLine(
                $"Error: '{effectiveEndpoint}' is not an http(s) endpoint URL");
            return 1;
        }
        if (endpointUri.Scheme == "http")
        {
            Console.WriteLine(
                "Note: the endpoint is plain http; the bridge is normally served over https.");
        }

        var bridgeMerge = SetupCore.MergeBridgeConfig(existingBridge, paths, endpointOverride);
        WriteConfig(paths.BridgeConfigPath, bridgeMerge, "bridge.json");
        var wrapperMerge = SetupCore.MergeWrapperConfig(existingWrapper, paths);
        WriteConfig(paths.WrapperConfigPath, wrapperMerge, "wrapper.json");

        // The client token: entered once, never echoed, never logged.
        if (SetupCore.TokenFileHasContent(paths.TokenFilePath))
        {
            Console.WriteLine("Client token: the existing token file was kept (its contents were not read).");
        }
        else
        {
            var token = ReadHiddenLine(
                "Client token (input hidden; the value is written to the token file and never shown): ");
            if (string.IsNullOrWhiteSpace(token))
            {
                Console.Error.WriteLine(
                    "Error: no client token. Re-run setup in a terminal to enter it, " +
                    $"or place the token in {paths.TokenFilePath} yourself.");
                return 1;
            }
            SetupCore.WriteTokenFile(paths.TokenFilePath, token);
            Console.WriteLine($"Client token: written to {paths.TokenFilePath} (owner-only).");
        }

        // Prove the daemon accepts what setup wrote, with its own loaders.
        _ = BridgeClientConfig.Load(paths.BridgeConfigPath);
        _ = WrapperCore.LoadConfig(paths.WrapperConfigPath);
        Console.WriteLine("Configs verified: the daemon's own loaders accept both files.");

        var artifactDir = Path.GetDirectoryName(manager.ArtifactPath)!;
        Directory.CreateDirectory(artifactDir);
        File.WriteAllBytes(manager.ArtifactPath, manager.BuildArtifactBytes());
        Console.WriteLine($"Service definition written: {manager.ArtifactPath}");

        foreach (var step in manager.RegisterCommands())
        {
            var result = runner.Run(step.Argv);
            if (result.ExitCode != 0 && !step.IgnoreFailure)
            {
                Console.Error.WriteLine(
                    $"Error: service registration failed ({result.ExitCode}): " +
                    $"{string.Join(" ", step.Argv)}\n{result.Stderr.Trim()}");
                return 1;
            }
        }

        if (platform == KlkPlatform.Linux)
        {
            var linger = runner.Run(new[]
                { "loginctl", "show-user", Environment.UserName, "--property=Linger" });
            if (linger.ExitCode == 0
                && SetupCore.ParseLinger(linger.Stdout) == false)
            {
                Console.WriteLine(
                    "Note: systemd linger is off for this account, so the daemon " +
                    "stops when your last session ends. To keep it running across " +
                    "logouts, an administrator can run: loginctl enable-linger " +
                    Environment.UserName);
            }
        }

        // Verify the daemon is actually up; say what was checked if not.
        var statusArgv = manager.StatusCommand();
        var up = false;
        string lastStatus = "";
        for (var attempt = 0; attempt < 3 && !up; attempt++)
        {
            if (attempt > 0)
            {
                Thread.Sleep(1500);
            }
            var status = runner.Run(statusArgv);
            lastStatus = $"exit {status.ExitCode}" +
                (status.Stdout.Trim().Length > 0 ? $", output: {status.Stdout.Trim()}" : "");
            up = manager.StatusMeansUp(status.ExitCode, status.Stdout);
            if (up && platform == KlkPlatform.Windows)
            {
                // The task existing is not the daemon running; check
                // for the daemon process itself.
                var processName = Path.GetFileNameWithoutExtension(
                    SetupCore.ResolveToolCommand().Program);
                up = System.Diagnostics.Process
                    .GetProcessesByName(processName).Length > 0;
                lastStatus += up ? ", daemon process found" : ", no daemon process found";
            }
        }
        if (!up)
        {
            Console.Error.WriteLine(
                "Error: the service was registered but the daemon did not come up. " +
                $"Checked '{string.Join(" ", statusArgv)}' ({lastStatus}). " +
                $"Daemon logs: {paths.DaemonErrorLogPath}");
            return 1;
        }

        Console.WriteLine($"KLK daemon is running ({DescribeService(platform)}).");
        Console.WriteLine($"Configs: {paths.ConfigDir}");
        Console.WriteLine($"Daemon log: {paths.DaemonLogPath}");
        Console.WriteLine("To remove: chimpiler klk setup --remove");
        return 0;
    }

    private static int RunRemove(
        IKlkServiceManager manager, KlkPaths paths, OpsCore.IStepRunner runner,
        bool purgeConfigs, bool yes)
    {
        foreach (var step in manager.UnregisterCommands())
        {
            var result = runner.Run(step.Argv);
            if (result.ExitCode != 0 && !step.IgnoreFailure)
            {
                Console.Error.WriteLine(
                    $"Error: service removal failed ({result.ExitCode}): " +
                    $"{string.Join(" ", step.Argv)}\n{result.Stderr.Trim()}");
                return 1;
            }
        }
        if (File.Exists(manager.ArtifactPath))
        {
            File.Delete(manager.ArtifactPath);
            Console.WriteLine($"Service definition removed: {manager.ArtifactPath}");
        }
        foreach (var step in manager.AfterRemovalCommands())
        {
            runner.Run(step.Argv);
        }

        if (purgeConfigs)
        {
            if (Directory.Exists(paths.ConfigDir))
            {
                if (!yes && !Confirm(
                        $"Delete {paths.ConfigDir} and everything in it, " +
                        "including the client token?"))
                {
                    Console.WriteLine("Configs kept (removal of the service is done).");
                    return 0;
                }
                Directory.Delete(paths.ConfigDir, recursive: true);
                Console.WriteLine($"Config directory deleted: {paths.ConfigDir}");
            }
        }
        else
        {
            Console.WriteLine(
                $"Configs kept in {paths.ConfigDir} " +
                "(add --purge-configs to delete them).");
        }
        return 0;
    }

    private static void WriteConfig(string path, KlkMergeResult merge, string label)
    {
        if (merge.ExistingWasUnparseable)
        {
            var backup = path + ".bak";
            File.Copy(path, backup, overwrite: true);
            Console.WriteLine(
                $"{label}: the existing file could not be parsed; it was backed up " +
                $"to {backup} and a fresh config was written.");
        }
        File.WriteAllText(path, merge.Json);
        Console.WriteLine($"{label}: written to {path}");
        foreach (var note in merge.Notes)
        {
            Console.WriteLine($"{label}: {note}");
        }
    }

    private static string DescribeService(KlkPlatform platform) => platform switch
    {
        KlkPlatform.MacOS => $"launchd job {SetupCore.MacLabel}",
        KlkPlatform.Linux => $"systemd user unit {SetupCore.LinuxUnitName}",
        KlkPlatform.Windows => $"scheduled task '{SetupCore.WindowsTaskName}'",
        _ => "service",
    };

    private static string? ReadIfExists(string path) =>
        File.Exists(path) ? File.ReadAllText(path) : null;

    private static string? TryReadEndpoint(string? bridgeJson)
    {
        if (string.IsNullOrWhiteSpace(bridgeJson))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(bridgeJson);
            return doc.RootElement.TryGetProperty("api_endpoint", out var value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Confirm(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine(
                "Error: confirmation is required but no terminal is attached; " +
                "re-run with --yes to confirm.");
            return false;
        }
        Console.Write($"{prompt} [y/N] ");
        var answer = Console.ReadLine()?.Trim();
        return answer is not null
            && (answer.Equals("y", StringComparison.OrdinalIgnoreCase)
                || answer.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Reads a line without echoing it (for the client token).
    /// Returns null when no interactive terminal is attached.
    /// </summary>
    private static string? ReadHiddenLine(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            return null;
        }
        Console.Write(prompt);
        var builder = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return builder.ToString();
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (builder.Length > 0)
                {
                    builder.Length--;
                }
                continue;
            }
            if (key.KeyChar == '\0' || char.IsControl(key.KeyChar))
            {
                continue;
            }
            builder.Append(key.KeyChar);
        }
    }
}
