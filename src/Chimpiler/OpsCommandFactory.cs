using System.CommandLine;
using System.Text.Json;
using Chimpiler.Bridge;

namespace Chimpiler;

/// <summary>
/// Builds the `chimpiler ops` command tree: the KLK ops runner's
/// fixed menu of named server operations (see OpsCore). `plan`
/// prints the validated steps without executing; `run` executes
/// them on this host. There is no arbitrary-command path.
/// </summary>
internal static class OpsCommandFactory
{
    public static Command Create()
    {
        var command = new Command("ops",
            "KLK ops runner: named, fixed server operations from a compiled-in menu (no shell, no arbitrary commands)");

        command.AddCommand(CreateList());
        command.AddCommand(CreatePlan());
        command.AddCommand(CreateRun());

        return command;
    }

    private static string[] MenuJson() =>
        OpsCore.Menu.Select(op => op.Name).ToArray();

    private static Command CreateList()
    {
        var command = new Command("list", "List the operations on the menu");
        command.SetHandler(() =>
        {
            foreach (var op in OpsCore.Menu)
            {
                Console.WriteLine($"{op.Name} — {op.Summary}");
                Console.WriteLine($"  usage: ops {op.Usage}");
            }
        });
        return command;
    }

    private static (Argument<string>, Argument<string[]>) OpArgs() =>
        (new Argument<string>("operation", "Operation name (see: chimpiler ops list)"),
         new Argument<string[]>("args", "The operation's constrained arguments") { Arity = ArgumentArity.ZeroOrMore });

    private static Command CreatePlan()
    {
        var command = new Command("plan",
            "Validate an operation and print its fixed steps as JSON, without executing anything");
        var (opArg, argsArg) = OpArgs();
        command.AddArgument(opArg);
        command.AddArgument(argsArg);
        command.SetHandler((string operation, string[] args) =>
        {
            try
            {
                var plan = OpsCore.PlanFor(operation, args);
                Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["operation"] = plan.Operation,
                    ["steps"] = plan.Steps,
                    ["destination"] = plan.DestinationPath,
                    ["expected_sha256"] = plan.ExpectedSha256,
                }));
            }
            catch (OpsCore.OpsError ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 126;
            }
        }, opArg, argsArg);
        return command;
    }

    private static Command CreateRun()
    {
        var command = new Command("run",
            "Execute one operation from the menu on this host and print the result as JSON");
        var (opArg, argsArg) = OpArgs();
        var stagingOption = new Option<string>(
            name: "--staging-dir",
            description: "Directory staged files are read from (install-file); defaults to ~/klk-staging",
            getDefaultValue: () => Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "klk-staging"));
        command.AddArgument(opArg);
        command.AddArgument(argsArg);
        command.AddOption(stagingOption);
        command.SetHandler((string operation, string[] args, string stagingDir) =>
        {
            try
            {
                var plan = OpsCore.PlanFor(operation, args);
                var result = OpsCore.Execute(plan, stagingDir, new OpsCore.ProcessStepRunner());
                Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["operation"] = result.Operation,
                    ["ok"] = result.Ok,
                    ["reason"] = result.Reason,
                    ["steps"] = result.Steps.Select(s => new Dictionary<string, object?>
                    {
                        ["argv"] = s.Argv,
                        ["exit_code"] = s.ExitCode,
                        ["stderr"] = s.Stderr,
                    }).ToList(),
                }));
                Environment.ExitCode = result.Ok ? 0 : 1;
            }
            catch (OpsCore.OpsError ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 126;
            }
        }, opArg, argsArg, stagingOption);
        return command;
    }
}
