using System.Security.Cryptography;
using Chimpiler.Bridge;
using Xunit;

namespace Chimpiler.Tests;

/// <summary>
/// Tests for the KLK ops runner core (OpsCore): the menu is fixed,
/// arguments are constrained, install-file is gated on the approved
/// SHA-256, and a failed step stops the operation (sshd reloads only
/// after a clean config test).
/// </summary>
public class KlkOpsTests : IDisposable
{
    private readonly string _dir;
    private readonly string _staging;
    private readonly string[] _allowedDirs;

    public KlkOpsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "klk-ops-tests-" + Guid.NewGuid().ToString("N"));
        _staging = Path.Combine(_dir, "staging");
        Directory.CreateDirectory(_staging);
        _allowedDirs = new[] { Path.Combine(_dir, "sbin"), Path.Combine(_dir, "sites") };
        Directory.CreateDirectory(_allowedDirs[0]);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class FakeRunner : OpsCore.IStepRunner
    {
        public List<string[]> Ran { get; } = new();
        public int FailAtCall { get; init; } = -1;

        public OpsCore.StepResult Run(string[] argv)
        {
            Ran.Add(argv);
            var exit = Ran.Count - 1 == FailAtCall ? 1 : 0;
            return new OpsCore.StepResult { Argv = argv, ExitCode = exit };
        }
    }

    private string StageFile(string name, string contents)
    {
        var path = Path.Combine(_staging, name);
        File.WriteAllText(path, contents);
        return Convert.ToHexString(
            SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    }

    [Fact]
    public void Menu_IsExactlyTheThreeNamedOperations()
    {
        Assert.Equal(
            new[] { "install-file", "sshd-test-and-reload", "ghcr-login" },
            OpsCore.Menu.Select(op => op.Name).ToArray());
    }

    [Fact]
    public void ParseJob_RequiresOpsPrefix()
    {
        Assert.Throws<OpsCore.OpsError>(() => OpsCore.ParseJob("ghcr-login"));
        Assert.Throws<OpsCore.OpsError>(() => OpsCore.ParseJob(""));
        Assert.Throws<OpsCore.OpsError>(() => OpsCore.ParseJob(null));
    }

    [Fact]
    public void ParseJob_RejectsShellMetacharacters()
    {
        Assert.Throws<OpsCore.OpsError>(() => OpsCore.ParseJob("ops ghcr-login; rm -rf /"));
        Assert.Throws<OpsCore.OpsError>(() => OpsCore.ParseJob("ops install-file a b $(id)"));
    }

    [Fact]
    public void UnknownOperation_Rejected()
    {
        var ex = Assert.Throws<OpsCore.OpsError>(
            () => OpsCore.ParseJob("ops reboot-now"));
        Assert.Contains("not on the ops menu", ex.Message);
    }

    [Fact]
    public void SshdAndGhcr_TakeNoArguments()
    {
        Assert.Throws<OpsCore.OpsError>(() => OpsCore.ParseJob("ops sshd-test-and-reload please"));
        Assert.Throws<OpsCore.OpsError>(() => OpsCore.ParseJob("ops ghcr-login --force"));
    }

    [Fact]
    public void SshdPlan_TestsBeforeReload()
    {
        var plan = OpsCore.ParseJob("ops sshd-test-and-reload");
        Assert.Equal(2, plan.Steps.Count);
        Assert.Equal(new[] { "/usr/sbin/sshd", "-t" }, plan.Steps[0]);
        Assert.Equal(new[] { "/bin/systemctl", "reload", "sshd" }, plan.Steps[1]);
    }

    [Fact]
    public void GhcrPlan_RunsOnlyTheFixedLoginScript()
    {
        var plan = OpsCore.ParseJob("ops ghcr-login");
        Assert.Single(plan.Steps);
        Assert.Equal(new[] { OpsCore.GhcrLoginScript }, plan.Steps[0]);
    }

    [Fact]
    public void InstallFile_RejectsTraversalAndPaths()
    {
        var sha = new string('a', 64);
        Assert.Throws<OpsCore.OpsError>(() =>
            OpsCore.PlanFor("install-file", new[] { "../evil", "/usr/local/sbin", sha }));
        Assert.Throws<OpsCore.OpsError>(() =>
            OpsCore.PlanFor("install-file", new[] { "sub/dir/file", "/usr/local/sbin", sha }));
    }

    [Fact]
    public void InstallFile_RejectsUnlistedDestinationAndBadHash()
    {
        var sha = new string('a', 64);
        Assert.Throws<OpsCore.OpsError>(() =>
            OpsCore.PlanFor("install-file", new[] { "tool", "/etc/passwd.d", sha }));
        Assert.Throws<OpsCore.OpsError>(() =>
            OpsCore.PlanFor("install-file", new[] { "tool", "/usr/local/sbin", "ABC123" }));
        Assert.Throws<OpsCore.OpsError>(() =>
            OpsCore.PlanFor("install-file", new[] { "tool", "/usr/local/sbin", sha.ToUpperInvariant() }));
    }

    [Fact]
    public void InstallFile_PlanCarriesModeByDestination()
    {
        var sha = new string('b', 64);
        var sbin = OpsCore.PlanFor("install-file", new[] { "tool", "/usr/local/sbin", sha });
        Assert.Contains("0755", sbin.Steps[0]);
        Assert.Equal("/usr/local/sbin/tool", sbin.DestinationPath);
        var conf = OpsCore.PlanFor("install-file", new[] { "10-pq.conf", "/etc/ssh/sshd_config.d", sha });
        Assert.Contains("0644", conf.Steps[0]);
    }

    [Fact]
    public void Execute_InstallFile_HashMatchRunsInstallWithResolvedStagedPath()
    {
        var sha = StageFile("tool", "binary-bytes");
        var plan = OpsCore.PlanFor("install-file",
            new[] { "tool", _allowedDirs[0], sha }, _allowedDirs);
        var runner = new FakeRunner();
        var result = OpsCore.Execute(plan, _staging, runner);
        Assert.True(result.Ok);
        Assert.Single(runner.Ran);
        Assert.Contains(Path.Combine(_staging, "tool"), runner.Ran[0]);
        Assert.DoesNotContain("{staged}", runner.Ran[0]);
    }

    [Fact]
    public void Execute_InstallFile_HashMismatchInstallsNothing()
    {
        StageFile("tool", "binary-bytes");
        var plan = OpsCore.PlanFor("install-file",
            new[] { "tool", _allowedDirs[0], new string('0', 64) }, _allowedDirs);
        var runner = new FakeRunner();
        var result = OpsCore.Execute(plan, _staging, runner);
        Assert.False(result.Ok);
        Assert.Contains("hash mismatch", result.Reason);
        Assert.Empty(runner.Ran);
    }

    [Fact]
    public void Execute_InstallFile_MissingStagedFileInstallsNothing()
    {
        var plan = OpsCore.PlanFor("install-file",
            new[] { "ghost", _allowedDirs[0], new string('0', 64) }, _allowedDirs);
        var runner = new FakeRunner();
        var result = OpsCore.Execute(plan, _staging, runner);
        Assert.False(result.Ok);
        Assert.Contains("not found", result.Reason);
        Assert.Empty(runner.Ran);
    }

    [Fact]
    public void Execute_Sshd_FailedTestNeverReloads()
    {
        var plan = OpsCore.ParseJob("ops sshd-test-and-reload");
        var runner = new FakeRunner { FailAtCall = 0 };
        var result = OpsCore.Execute(plan, _staging, runner);
        Assert.False(result.Ok);
        Assert.Single(runner.Ran);
    }

    [Fact]
    public void Execute_Sshd_CleanTestReloads()
    {
        var plan = OpsCore.ParseJob("ops sshd-test-and-reload");
        var runner = new FakeRunner();
        var result = OpsCore.Execute(plan, _staging, runner);
        Assert.True(result.Ok);
        Assert.Equal(2, runner.Ran.Count);
    }
}
