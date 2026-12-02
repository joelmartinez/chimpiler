using System.CommandLine;
using System.Reflection;
using Chimpiler.Core;
using Chimpiler.Core.Clawcker;
using Chimpiler.Dacpac;

namespace Chimpiler;

class Program
{
    static async Task<int> Main(string[] args)
    {
        // Handle bare --help or -h at root level with custom help
        if (args.Length == 1 && (args[0] == "--help" || args[0] == "-h" || args[0] == "-?"))
        {
            ShowGeneralHelp();
            return 0;
        }

        // Handle "help subcommand" pattern for subcommand --help
        if (args.Length == 2 && (args[1] == "--help" || args[1] == "-h" || args[1] == "-?"))
        {
            ShowSubcommandHelp(args[0]);
            return 0;
        }

        var rootCommand = new RootCommand("Chimpiler - Agent-ready local GraphRAG and .NET CLI tooling");

        // Create the ef-migrate command
        var efMigrateCommand = CreateEfMigrateCommand();
        rootCommand.AddCommand(efMigrateCommand);

        rootCommand.AddCommand(DacpacCommandFactory.Create());

        // Create the clawcker command
        var clawckerCommand = CreateClawckerCommand();
        rootCommand.AddCommand(clawckerCommand);

        // Create the kb command
        var kbCommand = KbCommandFactory.Create();
        rootCommand.AddCommand(kbCommand);

        // Create the klk command
        rootCommand.AddCommand(KlkCommandFactory.Create());

        // Create the ops command (KLK ops runner: fixed menu, no shell)
        rootCommand.AddCommand(OpsCommandFactory.Create());

        // Create the help command
        var helpCommand = CreateHelpCommand(rootCommand);
        rootCommand.AddCommand(helpCommand);

        var invokeResult = await rootCommand.InvokeAsync(args);
        // Handlers across the tool signal failure through
        // Environment.ExitCode (e.g. klk check returns 126 for a
        // denied or rejected command); InvokeAsync's own result only
        // covers parse errors, so honour a handler-set code.
        return invokeResult != 0 ? invokeResult : Environment.ExitCode;
    }

    static Command CreateHelpCommand(RootCommand rootCommand)
    {
        var helpCommand = new Command("help", "Display help information for Chimpiler or a specific subcommand");
        
        var subcommandArg = new Argument<string?>(
            name: "subcommand",
            description: "The subcommand to get help for",
            getDefaultValue: () => null);
        
        helpCommand.AddArgument(subcommandArg);

        helpCommand.SetHandler((string? subcommand) =>
        {
            if (string.IsNullOrEmpty(subcommand))
            {
                // Show general help
                ShowGeneralHelp();
            }
            else
            {
                // Show subcommand-specific help
                ShowSubcommandHelp(subcommand);
            }
        }, subcommandArg);

        return helpCommand;
    }

    static void ShowGeneralHelp()
    {
        Console.WriteLine("Chimpiler - Agent-ready local GraphRAG and .NET CLI tooling");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  chimpiler [command] [options]");
        Console.WriteLine();
        Console.WriteLine("Available Commands:");
        Console.WriteLine("  dacpac        Apply a supported DACPAC schema subset to PostgreSQL");
        Console.WriteLine("  ef-migrate    Generate DACPACs from EF Core DbContext models");
        Console.WriteLine("  clawcker      Manage local OpenClaw instances using Docker");
        Console.WriteLine("  kb            Agent-ready local GraphRAG knowledge base backed by SQLite");
        Console.WriteLine("  klk   KLK client: signed, allowlist-checked commands (no shell)");
        Console.WriteLine("  ops   KLK ops runner: named, fixed server operations (no shell)");
        Console.WriteLine("  help          Display help information for Chimpiler or a specific subcommand");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  -?, -h, --help    Show help and usage information");
        Console.WriteLine("  --version         Show version information");
        Console.WriteLine();
        Console.WriteLine("Use 'chimpiler help [command]' for more information about a command.");
        Console.WriteLine("For agent instructions after installation, run 'chimpiler kb prompt'.");
    }

    static void ShowSubcommandHelp(string subcommand)
    {
        if (subcommand.Equals("dacpac", StringComparison.OrdinalIgnoreCase))
        {
            var helpText = LoadEmbeddedMarkdown("dacpac.md");
            Console.WriteLine(helpText);
        }
        else if (subcommand.Equals("ef-migrate", StringComparison.OrdinalIgnoreCase))
        {
            var helpText = LoadEmbeddedMarkdown("ef-migrate.md");
            Console.WriteLine(helpText);
        }
        else if (subcommand.Equals("clawcker", StringComparison.OrdinalIgnoreCase))
        {
            var helpText = LoadEmbeddedMarkdown("clawcker.md");
            Console.WriteLine(helpText);
        }
        else if (subcommand.Equals("kb", StringComparison.OrdinalIgnoreCase))
        {
            var helpText = LoadEmbeddedMarkdown("kb.md");
            Console.WriteLine(helpText);
        }
        else if (subcommand.Equals("klk", StringComparison.OrdinalIgnoreCase))
        {
            var helpText = LoadEmbeddedMarkdown("klk.md");
            Console.WriteLine(helpText);
        }
        else
        {
            Console.WriteLine($"Unknown subcommand: {subcommand}");
            Console.WriteLine();
            ShowGeneralHelp();
        }
    }

    static string LoadEmbeddedMarkdown(string resourceName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourcePath = $"Chimpiler.Resources.{resourceName}";
        
        using var stream = assembly.GetManifestResourceStream(resourcePath);
        if (stream == null)
        {
            return $"Help documentation not found for {resourceName}";
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    static Command CreateEfMigrateCommand()
    {
        var efMigrateCommand = new Command(
            "ef-migrate",
            $"Generate DACPACs from EF Core DbContext models (EF Core major {EfCoreVersionInfo.RuntimeMajor})");

        // Required options
        var assemblyOption = new Option<string>(
            name: "--assembly",
            description: "Path to a compiled .NET assembly containing one or more EF Core DbContext types")
        {
            IsRequired = true
        };
        assemblyOption.AddAlias("-a");

        // Optional options
        var contextOption = new Option<string?>(
            name: "--context",
            description: "Fully qualified type name of a specific DbContext. If omitted, all DbContexts will be processed")
        {
            IsRequired = false
        };
        contextOption.AddAlias("-c");

        var outputOption = new Option<string>(
            name: "--output",
            description: "Output directory for generated DACPACs",
            getDefaultValue: () => "./output")
        {
            IsRequired = false
        };
        outputOption.AddAlias("-o");

        var verboseOption = new Option<bool>(
            name: "--verbose",
            description: "Enable detailed logging",
            getDefaultValue: () => false)
        {
            IsRequired = false
        };
        verboseOption.AddAlias("-v");

        efMigrateCommand.AddOption(assemblyOption);
        efMigrateCommand.AddOption(contextOption);
        efMigrateCommand.AddOption(outputOption);
        efMigrateCommand.AddOption(verboseOption);

        efMigrateCommand.SetHandler(
            (string assembly, string? context, string output, bool verbose) =>
            {
                try
                {
                    var options = new EfMigrateOptions
                    {
                        AssemblyPath = assembly,
                        ContextTypeName = context,
                        OutputDirectory = output,
                        Verbose = verbose
                    };

                    var service = new EfMigrateService(Console.WriteLine);
                    service.Execute(options);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Error: {ex.Message}");
                    if (verbose)
                    {
                        Console.Error.WriteLine($"Stack trace: {ex.StackTrace}");
                    }
                    Environment.ExitCode = 1;
                }
            },
            assemblyOption,
            contextOption,
            outputOption,
            verboseOption);

        return efMigrateCommand;
    }

    static Command CreateClawckerCommand()
    {
        var clawckerCommand = new Command("clawcker", "Manage local OpenClaw instances using Docker");

        // Create the 'new' subcommand
        var newCommand = new Command("new", "Create a new OpenClaw instance");
        var nameArg = new Argument<string>(
            name: "name",
            description: "Name of the instance to create");
        newCommand.AddArgument(nameArg);
        
        var providerOption = new Option<string?>(
            aliases: new[] { "--provider" },
            description: "AI provider (anthropic, openai, openrouter, gemini, etc.)");
        providerOption.AddAlias("-p");
        newCommand.AddOption(providerOption);
        
        var apiKeyOption = new Option<string?>(
            aliases: new[] { "--api-key" },
            description: "API key for the selected provider");
        apiKeyOption.AddAlias("-k");
        newCommand.AddOption(apiKeyOption);

        newCommand.SetHandler(async (string name, string? provider, string? apiKey) =>
        {
            try
            {
                var service = new ClawckerService(Console.WriteLine);
                await service.CreateInstanceAsync(name, provider, apiKey);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, nameArg, providerOption, apiKeyOption);

        clawckerCommand.AddCommand(newCommand);

        // Create the 'start' subcommand
        var startCommand = new Command("start", "Start an OpenClaw instance");
        var startNameArg = new Argument<string>(
            name: "name",
            description: "Name of the instance to start");
        startCommand.AddArgument(startNameArg);

        startCommand.SetHandler(async (string name) =>
        {
            try
            {
                var service = new ClawckerService(Console.WriteLine);
                service.StartInstance(name);
                
                // Wait for the instance to become healthy
                Console.WriteLine("");
                Console.WriteLine("Waiting for OpenClaw gateway to become ready...");
                var isHealthy = await service.WaitForInstanceHealthy(name, maxWaitSeconds: 30);
                
                if (isHealthy)
                {
                    Console.WriteLine("✓ OpenClaw gateway is ready and responding");
                }
                else
                {
                    Console.WriteLine("⚠ Warning: OpenClaw gateway did not respond within 30 seconds");
                    Console.WriteLine("  The container is running, but the gateway may still be starting up.");
                    Console.WriteLine("  Run 'chimpiler clawcker health {0}' to check status.", name);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, startNameArg);

        clawckerCommand.AddCommand(startCommand);

        // Create the 'talk' subcommand
        var talkCommand = new Command("talk", "Open the web UI for an instance in your browser");
        var talkNameArg = new Argument<string>(
            name: "name",
            description: "Name of the instance to access");
        talkCommand.AddArgument(talkNameArg);

        talkCommand.SetHandler((string name) =>
        {
            try
            {
                var service = new ClawckerService(Console.WriteLine);
                service.OpenWebUI(name);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, talkNameArg);

        clawckerCommand.AddCommand(talkCommand);

        // Create the 'list' subcommand
        var listCommand = new Command("list", "List all Clawcker instances");

        listCommand.SetHandler(() =>
        {
            try
            {
                var service = new ClawckerService(Console.WriteLine);
                var instances = service.ListInstances();
                
                if (instances.Count == 0)
                {
                    Console.WriteLine("No Clawcker instances found.");
                    Console.WriteLine("");
                    Console.WriteLine("Create a new instance with:");
                    Console.WriteLine("  chimpiler clawcker new <name>");
                }
                else
                {
                    Console.WriteLine("Clawcker Instances:");
                    Console.WriteLine("");
                    foreach (var instance in instances)
                    {
                        var status = service.GetInstanceStatus(instance.Name);
                        Console.WriteLine($"  {instance.Name}");
                        Console.WriteLine($"    Status: {status}");
                        Console.WriteLine($"    Port: {instance.Port}");
                        Console.WriteLine($"    Created: {instance.CreatedAt:yyyy-MM-dd HH:mm:ss} UTC");
                        Console.WriteLine("");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        });

        clawckerCommand.AddCommand(listCommand);

        // Create the 'stop' subcommand
        var stopCommand = new Command("stop", "Stop a running OpenClaw instance");
        var stopNameArg = new Argument<string>(
            name: "name",
            description: "Name of the instance to stop");
        stopCommand.AddArgument(stopNameArg);

        stopCommand.SetHandler((string name) =>
        {
            try
            {
                var service = new ClawckerService(Console.WriteLine);
                service.StopInstance(name);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, stopNameArg);

        clawckerCommand.AddCommand(stopCommand);

        // Create the 'health' subcommand
        var healthCommand = new Command("health", "Check if an OpenClaw instance is healthy and responding");
        var healthNameArg = new Argument<string>(
            name: "name",
            description: "Name of the instance to check");
        healthCommand.AddArgument(healthNameArg);

        healthCommand.SetHandler(async (string name) =>
        {
            try
            {
                var service = new ClawckerService(Console.WriteLine);
                var status = service.GetInstanceStatus(name);
                
                Console.WriteLine($"Instance: {name}");
                Console.WriteLine($"Container Status: {status}");
                
                if (status == "running")
                {
                    Console.WriteLine("");
                    Console.WriteLine("Checking OpenClaw gateway health...");
                    var isHealthy = await service.IsInstanceHealthy(name, timeoutSeconds: 5);
                    
                    if (isHealthy)
                    {
                        Console.WriteLine("✓ OpenClaw gateway is healthy and responding");
                        Environment.ExitCode = 0;
                    }
                    else
                    {
                        Console.WriteLine("✗ OpenClaw gateway is not responding");
                        Console.WriteLine("  The container is running, but the gateway is not accessible.");
                        Console.WriteLine("  Check container logs with: docker logs clawcker-{0}", name);
                        Environment.ExitCode = 1;
                    }
                }
                else if (status == "stopped")
                {
                    Console.WriteLine("✗ Instance is not running");
                    Console.WriteLine($"  Start it with: chimpiler clawcker start {name}");
                    Environment.ExitCode = 1;
                }
                else if (status == "created (not started)")
                {
                    Console.WriteLine("✗ Instance has not been started yet");
                    Console.WriteLine($"  Start it with: chimpiler clawcker start {name}");
                    Environment.ExitCode = 1;
                }
                else
                {
                    Console.WriteLine("✗ Instance not found");
                    Environment.ExitCode = 1;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, healthNameArg);

        clawckerCommand.AddCommand(healthCommand);

        // Create the 'configure' subcommand
        var configureCommand = new Command("configure", "Configure or reconfigure an instance with a new provider/model");
        var configureNameArg = new Argument<string>(
            name: "name",
            description: "Name of the instance to configure");
        configureCommand.AddArgument(configureNameArg);
        
        var configureProviderOption = new Option<string?>(
            aliases: new[] { "--provider" },
            description: "AI provider (anthropic, openai, openrouter, gemini)");
        configureProviderOption.AddAlias("-p");
        configureCommand.AddOption(configureProviderOption);
        
        var configureApiKeyOption = new Option<string?>(
            aliases: new[] { "--api-key" },
            description: "API key for the selected provider");
        configureApiKeyOption.AddAlias("-k");
        configureCommand.AddOption(configureApiKeyOption);

        configureCommand.SetHandler(async (string name, string? provider, string? apiKey) =>
        {
            try
            {
                var service = new ClawckerService(Console.WriteLine);
                await service.ConfigureInstanceAsync(name, provider, apiKey);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, configureNameArg, configureProviderOption, configureApiKeyOption);

        clawckerCommand.AddCommand(configureCommand);

        return clawckerCommand;
    }
}
