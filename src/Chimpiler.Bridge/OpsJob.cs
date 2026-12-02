using System.Text;

namespace Chimpiler.Bridge;

/// <summary>
/// Bridge-side wiring for ops jobs: a queued job whose command string
/// is an ops job ("ops &lt;operation&gt; [args...]") is routed to the
/// fixed-menu ops runner (OpsCore) instead of the wrapper core, in
/// both job handlers (the signed spool and the klkbridge HTTPS API).
///
/// Ops operations are privileged by design — they install root files,
/// reload sshd, and refresh the server's registry login — so an ops
/// job runs only when the job itself carries the owner's approval of
/// that named operation (the job's approved flag, set when the owner
/// approves the operation by name in chat). An unapproved ops job is
/// denied and nothing runs; there is no allowlist path for ops, and
/// the wrapper core's rules (ssh blocked, no shell) are untouched —
/// the ops runner has no arbitrary-command channel of its own.
/// </summary>
public static class OpsJob
{
    /// <summary>
    /// Where install-file reads staged files from when the client
    /// config names no staging directory — the same default the
    /// `chimpiler ops run` CLI uses.
    /// </summary>
    public static string DefaultStagingDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "klk-staging");

    /// <summary>
    /// True when a job's command string is an ops job: its first token
    /// is exactly "ops". Anything else belongs to the wrapper core.
    /// </summary>
    public static bool IsOpsJob(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }
        var trimmed = command.TrimStart();
        return trimmed == "ops"
            || trimmed.StartsWith("ops ", StringComparison.Ordinal)
            || trimmed.StartsWith("ops\t", StringComparison.Ordinal);
    }

    /// <summary>The routed outcome, shaped like a wrapper result.</summary>
    public sealed class Outcome
    {
        /// <summary>approved | denied | rejected | error</summary>
        public required string Verdict { get; init; }
        public required string Reason { get; init; }
        public required int ExitCode { get; init; }
        public string Stdout { get; init; } = "";
        public string Stderr { get; init; } = "";
    }

    /// <summary>
    /// Route one ops job: approval gate first, then the ops runner's
    /// own parse and execute. The step runner and the allowed install
    /// directories are injectable for tests; production uses the
    /// direct process runner and OpsCore's compiled-in directory list.
    /// </summary>
    public static Outcome Evaluate(
        string command, bool approved, string stagingDir,
        OpsCore.IStepRunner? runner = null,
        IReadOnlyList<string>? allowedInstallDirs = null)
    {
        if (!approved)
        {
            return new Outcome
            {
                Verdict = "denied",
                Reason = "ops jobs run only with the owner's approval of the named operation; nothing ran",
                ExitCode = 126,
            };
        }
        OpsCore.Plan plan;
        try
        {
            plan = OpsCore.ParseJob(command, allowedInstallDirs);
        }
        catch (OpsCore.OpsError ex)
        {
            return new Outcome
            {
                Verdict = "rejected",
                Reason = ex.Message,
                ExitCode = 126,
            };
        }
        var result = OpsCore.Execute(plan, stagingDir, runner ?? new OpsCore.ProcessStepRunner());
        var stdout = new StringBuilder();
        foreach (var step in result.Steps)
        {
            stdout.AppendLine($"step: {string.Join(" ", step.Argv)} -> exit {step.ExitCode}");
        }
        stdout.AppendLine($"ops {result.Operation}: {result.Reason}");
        var stderr = string.Join("", result.Steps.Select(s => s.Stderr));
        if (result.Ok)
        {
            return new Outcome
            {
                Verdict = "approved",
                Reason = result.Reason,
                ExitCode = 0,
                Stdout = stdout.ToString(),
                Stderr = stderr,
            };
        }
        var lastExit = result.Steps.Count > 0 ? result.Steps[^1].ExitCode : 1;
        return new Outcome
        {
            Verdict = "error",
            Reason = result.Reason,
            ExitCode = lastExit != 0 ? lastExit : 1,
            Stdout = stdout.ToString(),
            Stderr = stderr.Length > 0 ? stderr : result.Reason,
        };
    }
}
