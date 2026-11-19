using System.CommandLine;
using System.Text.Json;
using Chimpiler.Bridge;

namespace Chimpiler;

/// <summary>
/// Builds the `chimpiler macbridge` command tree: the Mac-side client
/// for the Mac command bridge (signed jobs from a queue, checked by
/// the wrapper core, never a shell). The install on a Mac is a
/// separate, owner-approved step; these commands only run where they
/// are invoked.
/// </summary>
internal static class MacBridgeCommandFactory
{
    public static Command Create()
    {
        var command = new Command("macbridge",
            "Mac command bridge client: run signed, allowlist-checked commands from a job queue (no shell)");

        command.AddCommand(CreateCheck());
        command.AddCommand(CreateRunOnce());
        command.AddCommand(CreateDaemon());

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
            "Drain the job spool once: verify each signed job, run it through the wrapper core, post results back");
        var configOption = ConfigOption("Path to the bridge client config JSON (spool, pinned public key, wrapper config, seen store)");
        command.AddOption(configOption);

        command.SetHandler((string configPath) =>
        {
            try
            {
                var client = BridgeClientConfig.Load(configPath);
                var transport = new FileTransport(client.SpoolDir);
                var seen = new SeenStore(client.SeenStorePath);
                var config = WrapperCore.LoadConfig(client.WrapperConfigPath);
                var handled = Consumer.Drain(transport, client.PublicKey, seen, config);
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
            "Poll the job spool continuously (this is the command launchd runs on the Mac)");
        var configOption = ConfigOption("Path to the bridge client config JSON (spool, pinned public key, wrapper config, seen store)");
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
}
