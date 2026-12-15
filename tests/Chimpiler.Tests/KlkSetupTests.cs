using System.Text.Json;
using System.Xml.Linq;
using Chimpiler.Bridge;
using Xunit;

namespace Chimpiler.Tests;

/// <summary>
/// Tests for `chimpiler klk setup` (SetupCore): the generated
/// config templates load through the daemon's own parsers, the
/// per-OS service artifacts carry the right daemon invocation, and
/// the idempotent merge preserves owner edits. Artifact builders
/// are pure text, so every platform's output is tested on any OS.
/// </summary>
public class KlkSetupTests : IDisposable
{
    private readonly string _dir;
    private readonly KlkPaths _paths;
    private const string ToolPath = "/Users/bridge/.dotnet/tools/chimpiler";
    private const string Endpoint = "https://bridge.example.internal";

    public KlkSetupTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "klk-setup-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _paths = SetupCore.GetPaths(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ---------------------------------------------------------------
    // Paths and templates
    // ---------------------------------------------------------------

    [Fact]
    public void Paths_ConfigDirIsDotKlkUnderHome()
    {
        Assert.Equal(Path.Combine(_dir, ".klk"), _paths.ConfigDir);
        Assert.Equal(Path.Combine(_dir, ".klk", "bridge.json"), _paths.BridgeConfigPath);
        Assert.Equal(Path.Combine(_dir, ".klk", "wrapper.json"), _paths.WrapperConfigPath);
        Assert.Equal(Path.Combine(_dir, ".klk", "mac_token"), _paths.TokenFilePath);
    }

    [Fact]
    public void BridgeTemplate_LoadsThroughBridgeClientConfig()
    {
        Directory.CreateDirectory(_paths.ConfigDir);
        File.WriteAllText(_paths.BridgeConfigPath,
            SetupCore.BridgeConfigTemplate(_paths, Endpoint));
        File.WriteAllText(_paths.WrapperConfigPath,
            SetupCore.WrapperConfigTemplate(_paths));
        SetupCore.WriteTokenFile(_paths.TokenFilePath, "test-token-value");

        var config = BridgeClientConfig.Load(_paths.BridgeConfigPath);
        Assert.True(config.UseApi);
        Assert.Equal(Endpoint, config.ApiEndpoint);
        Assert.Equal(_paths.TokenFilePath, config.MacTokenFile);
        Assert.Equal(_paths.WrapperConfigPath, config.WrapperConfigPath);
        Assert.Equal(5, config.PollIntervalSecs);
    }

    [Fact]
    public void WrapperTemplate_LoadsThroughWrapperCore_WithDefaultAllowlist()
    {
        var config = WrapperCore.LoadConfigJson(
            SetupCore.WrapperConfigTemplate(_paths));

        Assert.Equal(_paths.ConfigDir, config.Workdir);
        Assert.Equal(_paths.AuditLogPath, config.AuditLog);
        Assert.Equal(5, config.Entries.Count);
        Assert.Equal("any", config.Entries["echo"].Mode);
        Assert.Equal("none", config.Entries["pwd"].Mode);
        Assert.Equal("none", config.Entries["hostname"].Mode);
        Assert.Equal("none", config.Entries["whoami"].Mode);
        Assert.Equal("any", config.Entries["date"].Mode);
        Assert.Empty(config.ApprovedPrograms);
    }

    [Fact]
    public void DaemonArgv_RunsTheToolWithTheBridgeConfig()
    {
        var argv = SetupCore.DaemonArgv(ToolPath, Array.Empty<string>(), _paths);
        Assert.Equal(
            new[] { ToolPath, "klk", "daemon", "--config", _paths.BridgeConfigPath },
            argv);
    }

    // ---------------------------------------------------------------
    // Merge / idempotency
    // ---------------------------------------------------------------

    [Fact]
    public void MergeWrapper_PreservesOwnerAllowlistAndApprovedPrograms()
    {
        var existing = $$"""
            {
              "workdir": "{{_paths.ConfigDir}}",
              "audit_log": "{{_paths.AuditLogPath}}",
              "allowlist": [
                { "program": "echo", "mode": "any" },
                { "program": "git", "mode": "any" }
              ],
              "approved_programs": ["git", "curl"]
            }
            """;
        // Note: git in an allowlist would be refused by the loader;
        // the merge test uses it only to prove owner content is
        // carried verbatim, so swap in a legal second entry instead.
        existing = existing.Replace(
            """{ "program": "git", "mode": "any" }""",
            """{ "program": "ls", "mode": "constrained", "max_args": 2 }""");

        var merge = SetupCore.MergeWrapperConfig(existing, _paths);

        Assert.False(merge.ExistingWasUnparseable);
        var config = WrapperCore.LoadConfigJson(merge.Json);
        Assert.Equal(2, config.Entries.Count);
        Assert.True(config.Entries.ContainsKey("ls"));
        Assert.Contains("git", config.ApprovedPrograms);
        Assert.Contains("curl", config.ApprovedPrograms);
        // Missing keys were filled from the template.
        Assert.Equal(30.0, config.TimeoutSecs);
        Assert.Equal(65536, config.OutputCapBytes);
        Assert.Contains(merge.Notes, n => n.Contains("allowlist kept"));
    }

    [Fact]
    public void MergeWrapper_FillsAllowlistWhenMissing()
    {
        var existing = $$"""
            { "workdir": "{{_paths.ConfigDir}}", "audit_log": "{{_paths.AuditLogPath}}" }
            """;
        var merge = SetupCore.MergeWrapperConfig(existing, _paths);
        var config = WrapperCore.LoadConfigJson(merge.Json);
        Assert.Equal(5, config.Entries.Count);
    }

    [Fact]
    public void MergeBridge_KeepsExistingEndpoint_UnlessOverridden()
    {
        var existing = SetupCore.BridgeConfigTemplate(_paths, "https://old.example.internal");

        var kept = SetupCore.MergeBridgeConfig(existing, _paths, endpointOverride: null);
        using (var doc = JsonDocument.Parse(kept.Json))
        {
            Assert.Equal("https://old.example.internal",
                doc.RootElement.GetProperty("api_endpoint").GetString());
        }

        var replaced = SetupCore.MergeBridgeConfig(existing, _paths, Endpoint);
        using (var doc = JsonDocument.Parse(replaced.Json))
        {
            Assert.Equal(Endpoint,
                doc.RootElement.GetProperty("api_endpoint").GetString());
            Assert.Equal(_paths.TokenFilePath,
                doc.RootElement.GetProperty("mac_token_file").GetString());
            Assert.Equal(_paths.WrapperConfigPath,
                doc.RootElement.GetProperty("wrapper_config").GetString());
        }
    }

    [Fact]
    public void Merge_UnparseableExisting_ReportsAndProducesFreshTemplate()
    {
        var bridge = SetupCore.MergeBridgeConfig("{ not json", _paths, Endpoint);
        Assert.True(bridge.ExistingWasUnparseable);
        using var doc = JsonDocument.Parse(bridge.Json);
        Assert.Equal(Endpoint, doc.RootElement.GetProperty("api_endpoint").GetString());

        var wrapper = SetupCore.MergeWrapperConfig("[1, 2", _paths);
        Assert.True(wrapper.ExistingWasUnparseable);
        Assert.Equal(5, WrapperCore.LoadConfigJson(wrapper.Json).Entries.Count);
    }

    [Fact]
    public void TokenFile_TrimsAndRestricts()
    {
        var path = Path.Combine(_dir, "mac_token");
        SetupCore.WriteTokenFile(path, "  secret-token\n");
        Assert.Equal("secret-token", File.ReadAllText(path));
        Assert.True(SetupCore.TokenFileHasContent(path));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    // ---------------------------------------------------------------
    // macOS: launchd plist
    // ---------------------------------------------------------------

    private LaunchdServiceManager MacManager() => new(
        _paths, ToolPath, Array.Empty<string>(), uid: "501");

    [Fact]
    public void Plist_CarriesLabelDaemonArgsAndLogs()
    {
        var plist = MacManager().BuildArtifactText();
        Assert.Contains("<string>net.codecube.klkbridge</string>", plist);
        AssertOrdered(plist,
            $"<string>{ToolPath}</string>",
            "<string>klk</string>",
            "<string>daemon</string>",
            "<string>--config</string>",
            $"<string>{_paths.BridgeConfigPath}</string>");
        Assert.Contains("<key>RunAtLoad</key>", plist);
        Assert.Contains("<key>KeepAlive</key>", plist);
        Assert.Contains($"<string>{_paths.DaemonLogPath}</string>", plist);
        Assert.Contains($"<string>{_paths.DaemonErrorLogPath}</string>", plist);
        // The artifact is well-formed XML (past the plist DOCTYPE).
        var xmlStart = plist.IndexOf("<plist", StringComparison.Ordinal);
        Assert.NotNull(XDocument.Parse(plist[xmlStart..]));
    }

    [Fact]
    public void Plist_RegisterCommands_BootoutThenBootstrap()
    {
        var commands = MacManager().RegisterCommands();
        Assert.Equal(2, commands.Count);
        Assert.Equal(
            new[] { "/bin/launchctl", "bootout", "gui/501/net.codecube.klkbridge" },
            commands[0].Argv);
        Assert.True(commands[0].IgnoreFailure);
        Assert.Equal(
            new[] { "/bin/launchctl", "bootstrap", "gui/501", MacManager().ArtifactPath },
            commands[1].Argv);
        Assert.False(commands[1].IgnoreFailure);
        Assert.EndsWith(
            Path.Combine("Library", "LaunchAgents", "net.codecube.klkbridge.plist"),
            MacManager().ArtifactPath);
    }

    [Fact]
    public void LaunchctlPrint_RunningStateParses()
    {
        Assert.True(LaunchdServiceManager.ParseShowsRunning(
            "gui/501/net.codecube.klkbridge = {\n\tstate = running\n}"));
        Assert.False(LaunchdServiceManager.ParseShowsRunning(
            "gui/501/net.codecube.klkbridge = {\n\tstate = not running\n}"));
        var manager = MacManager();
        Assert.True(manager.StatusMeansUp(0, "\tstate = running"));
        Assert.False(manager.StatusMeansUp(113, ""));
    }

    // ---------------------------------------------------------------
    // Linux: systemd user unit
    // ---------------------------------------------------------------

    private SystemdUserServiceManager LinuxManager() => new(
        _paths, "/home/bridge/.dotnet/tools/chimpiler", Array.Empty<string>());

    [Fact]
    public void SystemdUnit_CarriesExecStartAndRestartPolicy()
    {
        var unit = LinuxManager().BuildArtifactText();
        Assert.Contains(
            "ExecStart=/home/bridge/.dotnet/tools/chimpiler klk daemon " +
            $"--config {_paths.BridgeConfigPath}", unit);
        Assert.Contains("Restart=always", unit);
        Assert.Contains("WantedBy=default.target", unit);
        Assert.Contains($"StandardOutput=append:{_paths.DaemonLogPath}", unit);
        Assert.Contains($"StandardError=append:{_paths.DaemonErrorLogPath}", unit);
        Assert.EndsWith(
            Path.Combine(".config", "systemd", "user", "klkbridge.service"),
            LinuxManager().ArtifactPath);
    }

    [Fact]
    public void Systemd_RegisterAndStatusCommands()
    {
        var manager = LinuxManager();
        var commands = manager.RegisterCommands();
        Assert.Equal(
            new[] { "systemctl", "--user", "daemon-reload" }, commands[0].Argv);
        Assert.Equal(
            new[] { "systemctl", "--user", "enable", "--now", "klkbridge.service" },
            commands[1].Argv);
        Assert.Equal(
            new[] { "systemctl", "--user", "disable", "--now", "klkbridge.service" },
            manager.UnregisterCommands()[0].Argv);
        Assert.Single(manager.AfterRemovalCommands());
        Assert.True(manager.StatusMeansUp(0, "active\n"));
        Assert.False(manager.StatusMeansUp(3, "inactive\n"));
    }

    [Fact]
    public void ParseLinger_ReadsTheProperty()
    {
        Assert.Equal((bool?)true, SetupCore.ParseLinger("Linger=yes"));
        Assert.Equal((bool?)false, SetupCore.ParseLinger("Linger=no"));
        Assert.Null(SetupCore.ParseLinger("State=active"));
    }

    // ---------------------------------------------------------------
    // Windows: Task Scheduler XML
    // ---------------------------------------------------------------

    private ScheduledTaskServiceManager WindowsManager() => new(
        _paths, @"C:\Users\bridge\.dotnet\tools\chimpiler.exe",
        Array.Empty<string>(), @"BRIDGE-PC\bridge");

    [Fact]
    public void WindowsTask_NamesTheDaemonActionAndLogonTrigger()
    {
        var text = WindowsManager().BuildArtifactText();
        var doc = XDocument.Parse(text);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var root = doc.Root!;
        Assert.Equal("1.2", root.Attribute("version")!.Value);

        var exec = root.Element(ns + "Actions")!.Element(ns + "Exec")!;
        Assert.Equal(@"C:\Users\bridge\.dotnet\tools\chimpiler.exe",
            exec.Element(ns + "Command")!.Value);
        var arguments = exec.Element(ns + "Arguments")!.Value;
        Assert.Contains("klk daemon --config", arguments);
        Assert.Contains(_paths.BridgeConfigPath, arguments);

        var trigger = root.Element(ns + "Triggers")!.Element(ns + "LogonTrigger")!;
        Assert.Equal(@"BRIDGE-PC\bridge",
            trigger.Element(ns + "UserId")!.Value);

        var principal = root.Element(ns + "Principals")!.Element(ns + "Principal")!;
        Assert.Equal("LeastPrivilege",
            principal.Element(ns + "RunLevel")!.Value);
        Assert.Equal("InteractiveToken",
            principal.Element(ns + "LogonType")!.Value);

        var settings = root.Element(ns + "Settings")!;
        Assert.Equal("true", settings.Element(ns + "Hidden")!.Value);
        Assert.Equal("PT0S", settings.Element(ns + "ExecutionTimeLimit")!.Value);
    }

    [Fact]
    public void WindowsTask_BytesAreUtf16WithBom_AndCommandsUseSchtasks()
    {
        var manager = WindowsManager();
        var bytes = manager.BuildArtifactBytes();
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xFE, bytes[1]);

        var register = manager.RegisterCommands();
        Assert.Single(register);
        Assert.Contains("/create", register[0].Argv);
        Assert.Contains("/xml", register[0].Argv);
        Assert.Contains(SetupCore.WindowsTaskName, register[0].Argv);
        var unregister = manager.UnregisterCommands();
        Assert.Contains("/delete", unregister[0].Argv);
        Assert.True(manager.StatusMeansUp(0, ""));
        Assert.False(manager.StatusMeansUp(1, ""));
    }

    // ---------------------------------------------------------------

    private static void AssertOrdered(string text, params string[] fragments)
    {
        var position = 0;
        foreach (var fragment in fragments)
        {
            var index = text.IndexOf(fragment, position, StringComparison.Ordinal);
            Assert.True(index >= position,
                $"fragment not found in order: {fragment}");
            position = index + fragment.Length;
        }
    }
}
