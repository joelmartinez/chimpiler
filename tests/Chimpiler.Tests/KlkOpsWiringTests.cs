using System.Security.Cryptography;
using System.Text.Json;
using Chimpiler.Bridge;
using Xunit;

namespace Chimpiler.Tests;

/// <summary>
/// Tests for the bridge-side ops wiring (OpsJob): a queued job whose
/// command is an ops job routes to the fixed-menu ops runner instead
/// of the wrapper core, in the klkbridge API handler; ops jobs run
/// only with the job's approved flag set; ordinary jobs are untouched.
/// </summary>
public class KlkOpsWiringTests : IDisposable
{
    private readonly string _dir;
    private readonly string _staging;
    private readonly string[] _allowedDirs;
    private readonly WrapperCore.Config _config;

    public KlkOpsWiringTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "klk-ops-wiring-" + Guid.NewGuid().ToString("N"));
        _staging = Path.Combine(_dir, "staging");
        Directory.CreateDirectory(_staging);
        _allowedDirs = new[] { Path.Combine(_dir, "sbin") };
        Directory.CreateDirectory(_allowedDirs[0]);
        var configJson = $$"""
            {
              "workdir": "{{_dir}}",
              "audit_log": "{{Path.Combine(_dir, "audit.jsonl")}}",
              "timeout_secs": 5,
              "output_cap_bytes": 65536,
              "allowlist": [ { "program": "echo", "mode": "any" } ]
            }
            """;
        _config = WrapperCore.LoadConfigJson(configJson);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class FakeRunner : OpsCore.IStepRunner
    {
        public List<string[]> Ran { get; } = new();

        public OpsCore.StepResult Run(string[] argv)
        {
            Ran.Add(argv);
            return new OpsCore.StepResult { Argv = argv, ExitCode = 0 };
        }
    }

    private string ApiJob(string command, bool approved) => JsonSerializer.Serialize(
        new Dictionary<string, object?>
        {
            ["id"] = "ops-job-1",
            ["command"] = command,
            ["approved"] = approved,
        });

    [Fact]
    public void IsOpsJob_MatchesOnlyTheOpsPrefix()
    {
        Assert.True(OpsJob.IsOpsJob("ops ghcr-login"));
        Assert.True(OpsJob.IsOpsJob("  ops install-file a b c"));
        Assert.False(OpsJob.IsOpsJob("opsicle stand"));
        Assert.False(OpsJob.IsOpsJob("echo ops"));
        Assert.False(OpsJob.IsOpsJob(""));
        Assert.False(OpsJob.IsOpsJob(null));
    }

    [Fact]
    public void ApiJob_OpsUnapproved_Denied126NothingRuns()
    {
        var runner = new FakeRunner();
        var outcome = ApiConsumer.HandleApiJob(
            ApiJob("ops ghcr-login", approved: false), _config, _staging, runner);
        Assert.True(outcome.Evaluated);
        Assert.Equal(126, outcome.ResultBody!["exit_code"]);
        Assert.Empty(runner.Ran);
    }

    [Fact]
    public void ApiJob_OpsApproved_GhcrLoginRunsTheFixedScript()
    {
        var runner = new FakeRunner();
        var outcome = ApiConsumer.HandleApiJob(
            ApiJob("ops ghcr-login", approved: true), _config, _staging, runner);
        Assert.True(outcome.Evaluated);
        Assert.Equal(0, outcome.ResultBody!["exit_code"]);
        var step = Assert.Single(runner.Ran);
        Assert.Equal(new[] { OpsCore.GhcrLoginScript }, step);
        Assert.Contains("ghcr-login", outcome.ResultBody["stdout"] as string);
    }

    [Fact]
    public void ApiJob_OpsUnknownOperation_Rejected126NothingRuns()
    {
        var runner = new FakeRunner();
        var outcome = ApiConsumer.HandleApiJob(
            ApiJob("ops reboot-now", approved: true), _config, _staging, runner);
        Assert.True(outcome.Evaluated);
        Assert.Equal(126, outcome.ResultBody!["exit_code"]);
        Assert.Empty(runner.Ran);
    }

    [Fact]
    public void ApiJob_OpsMetacharacters_Rejected126NothingRuns()
    {
        var runner = new FakeRunner();
        var outcome = ApiConsumer.HandleApiJob(
            ApiJob("ops ghcr-login; rm -rf /", approved: true), _config, _staging, runner);
        Assert.True(outcome.Evaluated);
        Assert.Equal(126, outcome.ResultBody!["exit_code"]);
        Assert.Empty(runner.Ran);
    }

    [Fact]
    public void ApiJob_OpsInstallFile_HashMatchRunsInstallStep()
    {
        var path = Path.Combine(_staging, "tool");
        File.WriteAllText(path, "binary-bytes");
        var sha = Convert.ToHexString(
            SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        var runner = new FakeRunner();
        var outcome = ApiConsumer.HandleApiJob(
            ApiJob($"ops install-file tool {_allowedDirs[0]} {sha}", approved: true),
            _config, _staging, runner, _allowedDirs);
        Assert.True(outcome.Evaluated);
        Assert.Equal(0, outcome.ResultBody!["exit_code"]);
        var step = Assert.Single(runner.Ran);
        Assert.Contains(path, step);
    }

    [Fact]
    public void ApiJob_OpsInstallFile_HashMismatchRunsNothing()
    {
        File.WriteAllText(Path.Combine(_staging, "tool"), "binary-bytes");
        var runner = new FakeRunner();
        var outcome = ApiConsumer.HandleApiJob(
            ApiJob($"ops install-file tool {_allowedDirs[0]} {new string('0', 64)}", approved: true),
            _config, _staging, runner, _allowedDirs);
        Assert.True(outcome.Evaluated);
        Assert.NotEqual(0, outcome.ResultBody!["exit_code"]);
        Assert.Empty(runner.Ran);
    }

    [Fact]
    public void OpsJob_FailedStep_ReportsItsExitCode()
    {
        var outcome = OpsJob.Evaluate(
            "ops ghcr-login", approved: true, _staging,
            new FailingRunner(), null);
        Assert.Equal("error", outcome.Verdict);
        Assert.Equal(3, outcome.ExitCode);
    }

    private sealed class FailingRunner : OpsCore.IStepRunner
    {
        public OpsCore.StepResult Run(string[] argv) =>
            new() { Argv = argv, ExitCode = 3, Stderr = "boom" };
    }

    [Fact]
    public void ApiJob_OrdinaryJob_StillGoesThroughTheWrapper()
    {
        var outcome = ApiConsumer.HandleApiJob(
            ApiJob("echo hello wiring", approved: false), _config, _staging, new FakeRunner());
        Assert.True(outcome.Evaluated);
        Assert.Equal(0, outcome.ResultBody!["exit_code"]);
        Assert.Contains("hello wiring", outcome.ResultBody["stdout"] as string);
    }
}
