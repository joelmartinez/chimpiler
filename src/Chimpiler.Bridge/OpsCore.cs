using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Chimpiler.Bridge;

/// <summary>
/// KLK ops runner core: a fixed menu of named, compiled-in server
/// operations. A job string carries only an operation name plus
/// constrained arguments; there is no channel for an arbitrary
/// command, a shell, or a program outside the compiled-in step
/// templates. This exists because ssh is (correctly) a blocked
/// program in the wrapper core: the route around Joel being the
/// execution layer is a menu he approves by name, not a remote shell.
///
/// Every operation's plan is a list of fixed argv steps executed
/// directly (no shell), in order, stopping at the first failure.
/// install-file additionally gates on a SHA-256 check: the staged
/// file's bytes must match the hash carried in the approved job
/// before anything is installed, so the approval covers exact bytes.
/// </summary>
public static class OpsCore
{
    /// <summary>Directories a staged file may be installed into.</summary>
    public static readonly string[] AllowedInstallDirs =
    {
        "/usr/local/sbin",
        "/etc/ssh/sshd_config.d",
        "/etc/codecube-sites",
    };

    /// <summary>The root-owned script the ghcr-login operation runs.</summary>
    public const string GhcrLoginScript = "/usr/local/sbin/codecube-ghcr-login";

    private static readonly Regex FileNamePattern =
        new("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.Compiled);
    private static readonly Regex Sha256Pattern =
        new("^[0-9a-f]{64}$", RegexOptions.Compiled);

    public sealed class Operation
    {
        public required string Name { get; init; }
        public required string Summary { get; init; }
        public required string Usage { get; init; }
    }

    public static readonly IReadOnlyList<Operation> Menu = new List<Operation>
    {
        new()
        {
            Name = "install-file",
            Summary = "Install a staged file into a root location, only when its SHA-256 matches the approved hash",
            Usage = "install-file <staged-file-name> <destination-directory> <sha256-hex>",
        },
        new()
        {
            Name = "sshd-test-and-reload",
            Summary = "Validate the sshd configuration (sshd -t) and reload sshd only on a clean test",
            Usage = "sshd-test-and-reload",
        },
        new()
        {
            Name = "ghcr-login",
            Summary = "Run the root-owned login script that refreshes the server's GHCR login from its token file",
            Usage = "ghcr-login",
        },
    };

    public static Operation? Find(string name) =>
        Menu.FirstOrDefault(op => op.Name == name);

    public sealed class Plan
    {
        public required string Operation { get; init; }
        /// <summary>Fixed argv steps, run in order, no shell.</summary>
        public required List<string[]> Steps { get; init; }
        /// <summary>install-file only: staged file name (basename).</summary>
        public string? StagedFileName { get; init; }
        /// <summary>install-file only: the approved SHA-256 (lowercase hex).</summary>
        public string? ExpectedSha256 { get; init; }
        /// <summary>install-file only: destination path (directory + file name).</summary>
        public string? DestinationPath { get; init; }
    }

    public sealed class OpsError : Exception
    {
        public OpsError(string message) : base(message) { }
    }

    /// <summary>
    /// Parse and validate a job string of the form
    /// "ops &lt;operation&gt; [args...]". Shell metacharacters are
    /// rejected with the wrapper core's own check, so a job string
    /// can never smuggle shell syntax into an operation.
    /// </summary>
    public static Plan ParseJob(string? raw, IReadOnlyList<string>? allowedInstallDirs = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new OpsError("empty ops job");
        }
        var bad = WrapperCore.FindMetacharacters(raw);
        if (bad.Count > 0)
        {
            throw new OpsError(
                $"shell metacharacters disqualify this ops job: {string.Join(", ", bad)}");
        }
        List<string> tokens;
        try
        {
            tokens = WrapperCore.Tokenize(raw);
        }
        catch (FormatException ex)
        {
            throw new OpsError($"could not parse ops job: {ex.Message}");
        }
        if (tokens.Count < 2 || tokens[0] != "ops")
        {
            throw new OpsError("an ops job starts with 'ops <operation>'");
        }
        return PlanFor(tokens[1], tokens.Skip(2).ToList(), allowedInstallDirs);
    }

    /// <summary>Build the validated plan for one operation and its arguments.</summary>
    public static Plan PlanFor(
        string operation, IReadOnlyList<string> args,
        IReadOnlyList<string>? allowedInstallDirs = null)
    {
        allowedInstallDirs ??= AllowedInstallDirs;
        switch (operation)
        {
            case "install-file":
            {
                if (args.Count != 3)
                {
                    throw new OpsError(
                        "install-file takes exactly: <staged-file-name> <destination-directory> <sha256-hex>");
                }
                var (fileName, destDir, sha) = (args[0], args[1], args[2]);
                if (fileName != Path.GetFileName(fileName) ||
                    !FileNamePattern.IsMatch(fileName))
                {
                    throw new OpsError(
                        $"'{fileName}' is not a plain staged file name (no paths, no traversal)");
                }
                if (!allowedInstallDirs.Contains(destDir))
                {
                    throw new OpsError(
                        $"'{destDir}' is not an allowed install directory " +
                        $"({string.Join(", ", allowedInstallDirs)})");
                }
                if (!Sha256Pattern.IsMatch(sha))
                {
                    throw new OpsError("the approved hash must be 64 lowercase hex characters (SHA-256)");
                }
                var mode = destDir == "/usr/local/sbin" ? "0755" : "0644";
                var destination = destDir.TrimEnd('/') + "/" + fileName;
                return new Plan
                {
                    Operation = operation,
                    StagedFileName = fileName,
                    ExpectedSha256 = sha,
                    DestinationPath = destination,
                    // The staged path is resolved by the executor under
                    // its staging directory; the literal token below is
                    // replaced there, never by a shell.
                    Steps = new List<string[]>
                    {
                        new[] { "/usr/bin/install", "-o", "root", "-g", "root",
                                "-m", mode, "{staged}", destination },
                    },
                };
            }
            case "sshd-test-and-reload":
            {
                if (args.Count != 0)
                {
                    throw new OpsError("sshd-test-and-reload takes no arguments");
                }
                return new Plan
                {
                    Operation = operation,
                    Steps = new List<string[]>
                    {
                        new[] { "/usr/sbin/sshd", "-t" },
                        new[] { "/bin/systemctl", "reload", "sshd" },
                    },
                };
            }
            case "ghcr-login":
            {
                if (args.Count != 0)
                {
                    throw new OpsError("ghcr-login takes no arguments");
                }
                return new Plan
                {
                    Operation = operation,
                    Steps = new List<string[]>
                    {
                        new[] { GhcrLoginScript },
                    },
                };
            }
            default:
                throw new OpsError(
                    $"'{operation}' is not on the ops menu " +
                    $"({string.Join(", ", Menu.Select(op => op.Name))})");
        }
    }

    /// <summary>One step's outcome, as reported back through the job result.</summary>
    public sealed class StepResult
    {
        public required string[] Argv { get; init; }
        public required int ExitCode { get; init; }
        public string Stdout { get; init; } = "";
        public string Stderr { get; init; } = "";
    }

    public sealed class OpsResult
    {
        public required string Operation { get; init; }
        public bool Ok { get; set; }
        public string Reason { get; set; } = "";
        public List<StepResult> Steps { get; init; } = new();
    }

    /// <summary>Runs one fixed argv step. Abstracted so tests can fake execution.</summary>
    public interface IStepRunner
    {
        StepResult Run(string[] argv);
    }

    /// <summary>Direct process execution: no shell, scrubbed environment.</summary>
    public sealed class ProcessStepRunner : IStepRunner
    {
        public StepResult Run(string[] argv)
        {
            var psi = new ProcessStartInfo
            {
                FileName = argv[0],
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            foreach (var arg in argv.Skip(1))
            {
                psi.ArgumentList.Add(arg);
            }
            psi.Environment.Clear();
            psi.Environment["PATH"] = WrapperCore.SafePath;
            psi.Environment["LANG"] = "en_US.UTF-8";
            using var proc = new Process { StartInfo = psi };
            try
            {
                proc.Start();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                           or InvalidOperationException)
            {
                return new StepResult
                {
                    Argv = argv, ExitCode = 127, Stderr = ex.Message,
                };
            }
            proc.StandardInput.Close();
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(60_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                proc.WaitForExit();
                return new StepResult
                {
                    Argv = argv, ExitCode = 124,
                    Stdout = stdout.GetAwaiter().GetResult(),
                    Stderr = "step exceeded 60s timeout",
                };
            }
            return new StepResult
            {
                Argv = argv,
                ExitCode = proc.ExitCode,
                Stdout = stdout.GetAwaiter().GetResult(),
                Stderr = stderr.GetAwaiter().GetResult(),
            };
        }
    }

    public static string Sha256HexOfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// Execute a plan. install-file first resolves the staged file
    /// under <paramref name="stagingDir"/> and verifies its SHA-256
    /// against the approved hash; a mismatch (or a missing file)
    /// aborts before any step runs. Steps then run in order and the
    /// first non-zero step stops the operation — so sshd is reloaded
    /// only after a clean config test.
    /// </summary>
    public static OpsResult Execute(Plan plan, string stagingDir, IStepRunner runner)
    {
        var result = new OpsResult
        {
            Operation = plan.Operation, Ok = false, Reason = "",
        };
        string? stagedPath = null;
        if (plan.Operation == "install-file")
        {
            stagedPath = Path.Combine(stagingDir, plan.StagedFileName!);
            if (!File.Exists(stagedPath))
            {
                result.Reason = $"staged file not found: {plan.StagedFileName}";
                return result;
            }
            var actual = Sha256HexOfFile(stagedPath);
            if (actual != plan.ExpectedSha256)
            {
                result.Reason =
                    $"staged file hash mismatch: expected {plan.ExpectedSha256}, got {actual}; nothing installed";
                return result;
            }
        }
        foreach (var step in plan.Steps)
        {
            var argv = stagedPath is null
                ? step
                : step.Select(a => a == "{staged}" ? stagedPath : a).ToArray();
            var stepResult = runner.Run(argv);
            result.Steps.Add(stepResult);
            if (stepResult.ExitCode != 0)
            {
                result.Reason =
                    $"step failed ({stepResult.ExitCode}): {string.Join(" ", argv)}";
                return result;
            }
        }
        result.Ok = true;
        result.Reason = plan.Operation == "install-file"
            ? $"installed {plan.DestinationPath} (sha256 verified)"
            : "ok";
        return result;
    }
}
