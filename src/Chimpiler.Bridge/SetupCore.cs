using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Chimpiler.Bridge;

/// <summary>The operating systems the KLK client can be set up on.</summary>
public enum KlkPlatform
{
    MacOS,
    Linux,
    Windows,
}

/// <summary>
/// Every path the KLK client setup manages, derived from the owner's
/// home directory. The config directory is <c>~/.klk</c> on macOS and
/// Linux and <c>%USERPROFILE%\.klk</c> on Windows — the same name on
/// all three, so the docs and the agent guide can speak of one place.
/// </summary>
public sealed record KlkPaths(
    string Home,
    string ConfigDir,
    string BridgeConfigPath,
    string WrapperConfigPath,
    string TokenFilePath,
    string AuditLogPath,
    string DaemonLogPath,
    string DaemonErrorLogPath);

/// <summary>
/// The outcome of merging a generated config template with an
/// existing config file: the JSON to write, plain-language notes on
/// what was preserved or filled in, and whether the existing file
/// could not be parsed (the caller backs it up before overwriting —
/// an owner's config is never silently destroyed).
/// </summary>
public sealed record KlkMergeResult(
    string Json,
    IReadOnlyList<string> Notes,
    bool ExistingWasUnparseable);

/// <summary>One fixed argv step of service registration or removal.</summary>
public sealed record KlkServiceCommand(string[] Argv, bool IgnoreFailure);

/// <summary>
/// A per-OS service registration for the KLK daemon: the generated
/// artifact (launchd plist, systemd user unit, or Task Scheduler
/// XML), the fixed commands that register and unregister it, and how
/// to ask the OS whether the daemon is up. Implementations are pure
/// builders — they touch nothing — so the generated artifacts are
/// unit-testable as text on any OS.
/// </summary>
public interface IKlkServiceManager
{
    KlkPlatform Platform { get; }

    /// <summary>Where the generated service artifact lives.</summary>
    string ArtifactPath { get; }

    /// <summary>The artifact as text (the plist, the unit, the task XML).</summary>
    string BuildArtifactText();

    /// <summary>
    /// The artifact as bytes for writing. UTF-8 without a BOM, except
    /// the Windows task XML, which schtasks expects as UTF-16.
    /// </summary>
    byte[] BuildArtifactBytes();

    /// <summary>Commands that (re)register and start the service, in order.</summary>
    IReadOnlyList<KlkServiceCommand> RegisterCommands();

    /// <summary>Commands that stop and unregister the service, in order.</summary>
    IReadOnlyList<KlkServiceCommand> UnregisterCommands();

    /// <summary>Commands to run after the artifact file has been deleted (Linux needs one last daemon-reload).</summary>
    IReadOnlyList<KlkServiceCommand> AfterRemovalCommands();

    /// <summary>The command whose result says whether the daemon is up.</summary>
    string[] StatusCommand();

    /// <summary>Interprets a status command's result.</summary>
    bool StatusMeansUp(int exitCode, string stdout);
}

/// <summary>
/// The core of `chimpiler klk setup`: config templates and their
/// idempotent merge, the client token file, and the per-OS service
/// managers. Everything here is deterministic file/text work; the
/// command handler in the CLI supplies the interaction (prompts) and
/// runs the service commands through the ops step runner.
/// </summary>
public static class SetupCore
{
    /// <summary>The launchd label, systemd unit name stem, and service identity.</summary>
    public const string MacLabel = "net.codecube.klkbridge";
    public const string LinuxUnitName = "klkbridge.service";
    public const string WindowsTaskName = "KLK Bridge Client";

    public static KlkPlatform DetectPlatform()
    {
        if (OperatingSystem.IsMacOS()) return KlkPlatform.MacOS;
        if (OperatingSystem.IsWindows()) return KlkPlatform.Windows;
        if (OperatingSystem.IsLinux()) return KlkPlatform.Linux;
        throw new PlatformNotSupportedException(
            "klk setup supports macOS, Linux, and Windows");
    }

    /// <summary>The current account's home directory (the profile path).</summary>
    public static string DefaultHome()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
        {
            throw new InvalidOperationException(
                "could not determine the account's home directory");
        }
        return home;
    }

    public static KlkPaths GetPaths(string home)
    {
        var dir = Path.Combine(home, ".klk");
        return new KlkPaths(
            Home: home,
            ConfigDir: dir,
            BridgeConfigPath: Path.Combine(dir, "bridge.json"),
            WrapperConfigPath: Path.Combine(dir, "wrapper.json"),
            TokenFilePath: Path.Combine(dir, "mac_token"),
            AuditLogPath: Path.Combine(dir, "audit.jsonl"),
            DaemonLogPath: Path.Combine(dir, "daemon.log"),
            DaemonErrorLogPath: Path.Combine(dir, "daemon.err.log"));
    }

    /// <summary>
    /// Resolves the installed tool's own command at setup time, so
    /// the service definition points at the real binary: the dotnet
    /// tool apphost for a normal install, or `dotnet &lt;dll&gt;` when
    /// the process was started through the dotnet host.
    /// </summary>
    public static (string Program, string[] PrefixArgs) ResolveToolCommand()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(processPath)
            && !string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet",
                StringComparison.OrdinalIgnoreCase))
        {
            return (processPath, Array.Empty<string>());
        }
        var entryDll = Assembly.GetEntryAssembly()?.Location;
        if (!string.IsNullOrEmpty(processPath) && !string.IsNullOrEmpty(entryDll))
        {
            return (processPath, new[] { entryDll });
        }
        throw new InvalidOperationException(
            "could not resolve the installed chimpiler tool path");
    }

    /// <summary>The daemon invocation every service artifact runs.</summary>
    public static string[] DaemonArgv(string toolProgram, string[] toolPrefixArgs, KlkPaths paths)
    {
        var argv = new List<string> { toolProgram };
        argv.AddRange(toolPrefixArgs);
        argv.AddRange(new[] { "klk", "daemon", "--config", paths.BridgeConfigPath });
        return argv.ToArray();
    }

    // ----------------------------------------------------------------
    // Config templates
    // ----------------------------------------------------------------

    /// <summary>
    /// The bridge client config template — exactly the API shape the
    /// daemon's own loader consumes (see BridgeClientConfig.Load).
    /// </summary>
    public static string BridgeConfigTemplate(KlkPaths paths, string endpoint) =>
        SerializeJson(new Dictionary<string, object?>
        {
            ["api_endpoint"] = endpoint,
            ["mac_token_file"] = paths.TokenFilePath,
            ["poll_interval_secs"] = 5,
            ["wrapper_config"] = paths.WrapperConfigPath,
        });

    /// <summary>
    /// The wrapper config template — exactly the shape
    /// WrapperCore.LoadConfigJson consumes, with the standing default
    /// allowlist (echo any, pwd none, hostname none, whoami none,
    /// date any).
    /// </summary>
    public static string WrapperConfigTemplate(KlkPaths paths) =>
        SerializeJson(new Dictionary<string, object?>
        {
            ["workdir"] = paths.ConfigDir,
            ["audit_log"] = paths.AuditLogPath,
            ["timeout_secs"] = 30,
            ["output_cap_bytes"] = 65536,
            ["allowlist"] = DefaultAllowlist(),
        });

    private static List<Dictionary<string, object?>> DefaultAllowlist() => new()
    {
        new() { ["program"] = "echo", ["mode"] = "any" },
        new() { ["program"] = "pwd", ["mode"] = "none" },
        new() { ["program"] = "hostname", ["mode"] = "none" },
        new() { ["program"] = "whoami", ["mode"] = "none" },
        new() { ["program"] = "date", ["mode"] = "any" },
    };

    private static string SerializeJson(Dictionary<string, object?> root)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream,
                   new JsonWriterOptions { Indented = true }))
        {
            WriteValue(writer, root);
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case RawJson raw:
                writer.WriteRawValue(raw.Text);
                break;
            case Dictionary<string, object?> map:
                writer.WriteStartObject();
                foreach (var (key, val) in map)
                {
                    writer.WritePropertyName(key);
                    WriteValue(writer, val);
                }
                writer.WriteEndObject();
                break;
            case List<Dictionary<string, object?>> list:
                writer.WriteStartArray();
                foreach (var item in list)
                {
                    WriteValue(writer, item);
                }
                writer.WriteEndArray();
                break;
            default:
                throw new InvalidOperationException(
                    $"unsupported template value: {value.GetType()}");
        }
    }

    // ----------------------------------------------------------------
    // Idempotent merge
    //
    // The merge rule, one rule for both files: values already in the
    // owner's file win; the template only fills in keys that are
    // missing. Two structural exceptions in bridge.json —
    // mac_token_file and wrapper_config always point at the files in
    // the config directory, because those pointers are how setup's
    // own artifacts line up — and one in the other direction:
    // api_endpoint in an existing bridge.json wins unless setup was
    // given an endpoint explicitly. An existing file that does not
    // parse is reported as unparseable; the caller backs it up and
    // writes a fresh template, so owner edits are never silently
    // destroyed and a corrupt file never wedges setup.
    // ----------------------------------------------------------------

    public static KlkMergeResult MergeBridgeConfig(
        string? existingJson, KlkPaths paths, string? endpointOverride)
    {
        var notes = new List<string>();
        if (!TryParseObject(existingJson, out var root))
        {
            var endpoint = endpointOverride
                ?? throw new ArgumentException(
                    "an endpoint is required when no bridge config exists",
                    nameof(endpointOverride));
            return new KlkMergeResult(
                BridgeConfigTemplate(paths, endpoint), notes,
                ExistingWasUnparseable: existingJson is not null);
        }

        if (endpointOverride is not null)
        {
            root["api_endpoint"] = endpointOverride;
            notes.Add("api_endpoint set from the endpoint given to setup");
        }
        else if (root.TryGetValue("api_endpoint", out var kept))
        {
            notes.Add($"api_endpoint kept from the existing config ({kept})");
        }
        else
        {
            throw new ArgumentException(
                "the existing bridge config has no api_endpoint and none was given",
                nameof(endpointOverride));
        }
        SetStructural(root, "mac_token_file", paths.TokenFilePath, notes);
        SetStructural(root, "wrapper_config", paths.WrapperConfigPath, notes);
        if (!root.ContainsKey("poll_interval_secs"))
        {
            root["poll_interval_secs"] = 5;
            notes.Add("poll_interval_secs filled in (5)");
        }
        return new KlkMergeResult(SerializeJson(root), notes, false);
    }

    public static KlkMergeResult MergeWrapperConfig(string? existingJson, KlkPaths paths)
    {
        var notes = new List<string>();
        if (!TryParseObject(existingJson, out var root))
        {
            return new KlkMergeResult(
                WrapperConfigTemplate(paths), notes,
                ExistingWasUnparseable: existingJson is not null);
        }

        FillMissing(root, "workdir", paths.ConfigDir, notes);
        FillMissing(root, "audit_log", paths.AuditLogPath, notes);
        FillMissing(root, "timeout_secs", 30, notes);
        FillMissing(root, "output_cap_bytes", 65536, notes);
        if (!root.ContainsKey("allowlist"))
        {
            root["allowlist"] = DefaultAllowlist();
            notes.Add("allowlist filled in with the defaults " +
                      "(the existing file had none)");
        }
        else
        {
            notes.Add("allowlist kept from the existing config " +
                      "(owner edits are preserved)");
        }
        if (root.ContainsKey("approved_programs"))
        {
            notes.Add("approved_programs kept from the existing config");
        }
        return new KlkMergeResult(SerializeJson(root), notes, false);
    }

    private static void SetStructural(
        Dictionary<string, object?> root, string key, string value, List<string> notes)
    {
        if (root.TryGetValue(key, out var existing)
            && existing is string s && s == value)
        {
            return;
        }
        root[key] = value;
        notes.Add($"{key} points at {value}");
    }

    private static void FillMissing(
        Dictionary<string, object?> root, string key, object value, List<string> notes)
    {
        if (!root.ContainsKey(key))
        {
            root[key] = value;
            notes.Add($"{key} filled in ({value})");
        }
    }

    /// <summary>
    /// Parses a config file into an ordered, writable map of raw JSON
    /// values (strings, numbers, arrays, objects stay as raw JSON
    /// text, re-emitted verbatim by the serializer). Returns false
    /// when the text is not a JSON object.
    /// </summary>
    private static bool TryParseObject(
        string? json, out Dictionary<string, object?> root)
    {
        root = new Dictionary<string, object?>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                root[property.Name] = property.Value.ValueKind switch
                {
                    JsonValueKind.String => (object?)property.Value.GetString(),
                    JsonValueKind.Number when property.Value.TryGetInt32(out var i) => i,
                    JsonValueKind.Number => new RawJson(property.Value.GetRawText()),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    _ => new RawJson(property.Value.GetRawText()),
                };
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ----------------------------------------------------------------
    // Token file
    // ----------------------------------------------------------------

    /// <summary>True when a token file exists and holds something.</summary>
    public static bool TokenFileHasContent(string path) =>
        File.Exists(path) && new FileInfo(path).Length > 0;

    /// <summary>
    /// Writes the client token (trimmed, no trailing newline — the
    /// transport trims when it reads) with owner-only permissions:
    /// mode 0600 on Unix. On Windows the file sits in the owner's
    /// profile directory, whose default ACL already restricts it to
    /// the owner; that is the owner-only intent there.
    /// The token is never echoed or logged by any caller.
    /// </summary>
    public static void WriteTokenFile(string path, string token)
    {
        var value = token.Trim();
        if (value.Length == 0)
        {
            throw new ArgumentException("the client token is empty", nameof(token));
        }
        File.WriteAllText(path, value);
        RestrictToOwner(path);
    }

    /// <summary>Best-effort owner-only permissions on a file or directory (Unix modes; a no-op elsewhere).</summary>
    public static void RestrictToOwner(string path, bool isDirectory = false)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var mode = isDirectory
            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(path, mode);
    }

    // ----------------------------------------------------------------
    // Service managers
    // ----------------------------------------------------------------

    /// <summary>
    /// Builds the service manager for a platform. <paramref name="identity"/>
    /// is the numeric uid on macOS (for the gui/&lt;uid&gt; launchd
    /// domain) and the DOMAIN\user identity on Windows (the task's
    /// logon user); Linux ignores it.
    /// </summary>
    public static IKlkServiceManager ServiceManagerFor(
        KlkPlatform platform, KlkPaths paths,
        string toolProgram, string[] toolPrefixArgs, string identity) =>
        platform switch
        {
            KlkPlatform.MacOS => new LaunchdServiceManager(paths, toolProgram, toolPrefixArgs, identity),
            KlkPlatform.Linux => new SystemdUserServiceManager(paths, toolProgram, toolPrefixArgs),
            KlkPlatform.Windows => new ScheduledTaskServiceManager(paths, toolProgram, toolPrefixArgs, identity),
            _ => throw new ArgumentOutOfRangeException(nameof(platform)),
        };

    /// <summary>Parses `loginctl show-user` output for the Linger property.</summary>
    public static bool? ParseLinger(string loginctlOutput)
    {
        foreach (var line in loginctlOutput.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Linger=", StringComparison.Ordinal))
            {
                return trimmed.Equals("Linger=yes", StringComparison.OrdinalIgnoreCase);
            }
        }
        return null;
    }

    /// <summary>A JSON value carried verbatim from an existing config (arrays, nested objects, non-integer numbers).</summary>
    private sealed record RawJson(string Text);
}

/// <summary>macOS: a launchd agent in ~/Library/LaunchAgents, the shape the owner originally wrote by hand.</summary>
public sealed class LaunchdServiceManager : IKlkServiceManager
{
    private readonly KlkPaths _paths;
    private readonly string _toolProgram;
    private readonly string[] _toolPrefixArgs;
    private readonly string _uid;

    public LaunchdServiceManager(
        KlkPaths paths, string toolProgram, string[] toolPrefixArgs, string uid)
    {
        _paths = paths;
        _toolProgram = toolProgram;
        _toolPrefixArgs = toolPrefixArgs;
        _uid = uid;
    }

    public KlkPlatform Platform => KlkPlatform.MacOS;

    public string ArtifactPath => Path.Combine(
        _paths.Home, "Library", "LaunchAgents", SetupCore.MacLabel + ".plist");

    private string DomainTarget => $"gui/{_uid}/{SetupCore.MacLabel}";

    public string BuildArtifactText()
    {
        var args = SetupCore.DaemonArgv(_toolProgram, _toolPrefixArgs, _paths);
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" " +
                  "\"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        sb.Append("<plist version=\"1.0\">\n<dict>\n");
        sb.Append("\t<key>Label</key>\n");
        sb.Append($"\t<string>{SetupCore.MacLabel}</string>\n");
        sb.Append("\t<key>ProgramArguments</key>\n\t<array>\n");
        foreach (var arg in args)
        {
            sb.Append($"\t\t<string>{Escape(arg)}</string>\n");
        }
        sb.Append("\t</array>\n");
        sb.Append("\t<key>RunAtLoad</key>\n\t<true/>\n");
        sb.Append("\t<key>KeepAlive</key>\n\t<true/>\n");
        sb.Append("\t<key>StandardOutPath</key>\n");
        sb.Append($"\t<string>{Escape(_paths.DaemonLogPath)}</string>\n");
        sb.Append("\t<key>StandardErrorPath</key>\n");
        sb.Append($"\t<string>{Escape(_paths.DaemonErrorLogPath)}</string>\n");
        sb.Append("</dict>\n</plist>\n");
        return sb.ToString();
    }

    public byte[] BuildArtifactBytes() =>
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            .GetBytes(BuildArtifactText());

    public IReadOnlyList<KlkServiceCommand> RegisterCommands() => new[]
    {
        // Bootout first so a re-run over a loaded job is clean; not
        // being loaded yet is the normal first-run case, not a failure.
        new KlkServiceCommand(
            new[] { "/bin/launchctl", "bootout", DomainTarget }, IgnoreFailure: true),
        new KlkServiceCommand(
            new[] { "/bin/launchctl", "bootstrap", $"gui/{_uid}", ArtifactPath },
            IgnoreFailure: false),
    };

    public IReadOnlyList<KlkServiceCommand> UnregisterCommands() => new[]
    {
        new KlkServiceCommand(
            new[] { "/bin/launchctl", "bootout", DomainTarget }, IgnoreFailure: true),
    };

    public IReadOnlyList<KlkServiceCommand> AfterRemovalCommands() =>
        Array.Empty<KlkServiceCommand>();

    public string[] StatusCommand() =>
        new[] { "/bin/launchctl", "print", DomainTarget };

    public bool StatusMeansUp(int exitCode, string stdout) =>
        exitCode == 0 && ParseShowsRunning(stdout);

    /// <summary>`launchctl print` reports the job's state; "state = running" is up.</summary>
    public static bool ParseShowsRunning(string printOutput) =>
        printOutput.Split('\n').Any(line =>
            line.Trim().Equals("state = running", StringComparison.Ordinal));

    private static string Escape(string value) =>
        System.Security.SecurityElement.Escape(value) ?? value;
}

/// <summary>Linux: a systemd user unit, enabled and started with systemctl --user.</summary>
public sealed class SystemdUserServiceManager : IKlkServiceManager
{
    private readonly KlkPaths _paths;
    private readonly string _toolProgram;
    private readonly string[] _toolPrefixArgs;

    public SystemdUserServiceManager(
        KlkPaths paths, string toolProgram, string[] toolPrefixArgs)
    {
        _paths = paths;
        _toolProgram = toolProgram;
        _toolPrefixArgs = toolPrefixArgs;
    }

    public KlkPlatform Platform => KlkPlatform.Linux;

    public string ArtifactPath => Path.Combine(
        _paths.Home, ".config", "systemd", "user", SetupCore.LinuxUnitName);

    public string BuildArtifactText()
    {
        var argv = SetupCore.DaemonArgv(_toolProgram, _toolPrefixArgs, _paths);
        var execStart = string.Join(" ", argv.Select(QuoteIfNeeded));
        var sb = new StringBuilder();
        sb.Append("[Unit]\n");
        sb.Append("Description=KLK bridge client (klkbridge daemon)\n");
        sb.Append("After=network-online.target\n");
        sb.Append("\n[Service]\n");
        sb.Append($"ExecStart={execStart}\n");
        sb.Append("Restart=always\n");
        sb.Append("RestartSec=5\n");
        sb.Append($"StandardOutput=append:{_paths.DaemonLogPath}\n");
        sb.Append($"StandardError=append:{_paths.DaemonErrorLogPath}\n");
        sb.Append("\n[Install]\n");
        sb.Append("WantedBy=default.target\n");
        return sb.ToString();
    }

    public byte[] BuildArtifactBytes() =>
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            .GetBytes(BuildArtifactText());

    public IReadOnlyList<KlkServiceCommand> RegisterCommands() => new[]
    {
        new KlkServiceCommand(
            new[] { "systemctl", "--user", "daemon-reload" }, IgnoreFailure: false),
        new KlkServiceCommand(
            new[] { "systemctl", "--user", "enable", "--now", SetupCore.LinuxUnitName },
            IgnoreFailure: false),
    };

    public IReadOnlyList<KlkServiceCommand> UnregisterCommands() => new[]
    {
        new KlkServiceCommand(
            new[] { "systemctl", "--user", "disable", "--now", SetupCore.LinuxUnitName },
            IgnoreFailure: true),
    };

    public IReadOnlyList<KlkServiceCommand> AfterRemovalCommands() => new[]
    {
        new KlkServiceCommand(
            new[] { "systemctl", "--user", "daemon-reload" }, IgnoreFailure: true),
    };

    public string[] StatusCommand() =>
        new[] { "systemctl", "--user", "is-active", SetupCore.LinuxUnitName };

    public bool StatusMeansUp(int exitCode, string stdout) =>
        exitCode == 0 && stdout.Trim().Equals("active", StringComparison.Ordinal);

    private static string QuoteIfNeeded(string arg) =>
        arg.Contains(' ') ? $"\"{arg}\"" : arg;
}

/// <summary>
/// Windows: a Task Scheduler logon task under the owner's own
/// account (no admin rights). The task definition is generated XML,
/// registered with schtasks /create /xml.
/// </summary>
public sealed class ScheduledTaskServiceManager : IKlkServiceManager
{
    private readonly KlkPaths _paths;
    private readonly string _toolProgram;
    private readonly string[] _toolPrefixArgs;
    private readonly string _userId;

    public ScheduledTaskServiceManager(
        KlkPaths paths, string toolProgram, string[] toolPrefixArgs, string userId)
    {
        _paths = paths;
        _toolProgram = toolProgram;
        _toolPrefixArgs = toolPrefixArgs;
        _userId = userId;
    }

    public KlkPlatform Platform => KlkPlatform.Windows;

    /// <summary>The generated task XML lives beside the configs.</summary>
    public string ArtifactPath => Path.Combine(_paths.ConfigDir, "klkbridge-task.xml");

    private static string SchtasksPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");

    public string BuildArtifactText()
    {
        var ns = XNamespace.Get("http://schemas.microsoft.com/windows/2004/02/mit/task");
        var arguments = string.Join(" ",
            _toolPrefixArgs.Select(Quote).Concat(new[]
            {
                "klk", "daemon", "--config", Quote(_paths.BridgeConfigPath),
            }));
        var task = new XElement(ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo",
                new XElement(ns + "Description",
                    "KLK bridge client: polls the klkbridge job queue and runs " +
                    "approved commands through the wrapper core.")),
            new XElement(ns + "Triggers",
                new XElement(ns + "LogonTrigger",
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "UserId", _userId))),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal",
                    new XAttribute("id", "Author"),
                    new XElement(ns + "UserId", _userId),
                    new XElement(ns + "LogonType", "InteractiveToken"),
                    new XElement(ns + "RunLevel", "LeastPrivilege"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(ns + "StopIfGoingOnBatteries", "false"),
                new XElement(ns + "AllowHardTerminate", "true"),
                new XElement(ns + "StartWhenAvailable", "true"),
                new XElement(ns + "AllowStartOnDemand", "true"),
                new XElement(ns + "Enabled", "true"),
                new XElement(ns + "Hidden", "true"),
                new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                new XElement(ns + "RestartOnFailure",
                    new XElement(ns + "Interval", "PT1M"),
                    new XElement(ns + "Count", "3"))),
            new XElement(ns + "Actions",
                new XAttribute("Context", "Author"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", _toolProgram),
                    new XElement(ns + "Arguments", arguments),
                    new XElement(ns + "WorkingDirectory", _paths.ConfigDir))));
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" + task + "\n";
    }

    public byte[] BuildArtifactBytes() =>
        Encoding.Unicode.GetPreamble()
            .Concat(Encoding.Unicode.GetBytes(BuildArtifactText()))
            .ToArray();

    public IReadOnlyList<KlkServiceCommand> RegisterCommands() => new[]
    {
        new KlkServiceCommand(
            new[] { SchtasksPath, "/create", "/xml", ArtifactPath,
                    "/tn", SetupCore.WindowsTaskName, "/f" },
            IgnoreFailure: false),
    };

    public IReadOnlyList<KlkServiceCommand> UnregisterCommands() => new[]
    {
        new KlkServiceCommand(
            new[] { SchtasksPath, "/delete", "/tn", SetupCore.WindowsTaskName, "/f" },
            IgnoreFailure: true),
    };

    public IReadOnlyList<KlkServiceCommand> AfterRemovalCommands() =>
        Array.Empty<KlkServiceCommand>();

    public string[] StatusCommand() =>
        new[] { SchtasksPath, "/query", "/tn", SetupCore.WindowsTaskName };

    /// <summary>
    /// schtasks /query proves the task exists, not that the daemon
    /// is running; the setup handler additionally checks for the
    /// daemon process on Windows (see the handler).
    /// </summary>
    public bool StatusMeansUp(int exitCode, string stdout) => exitCode == 0;

    private static string Quote(string arg) =>
        arg.Contains(' ') || arg.Contains('"')
            ? $"\"{arg.Replace("\"", "\\\"")}\""
            : arg;
}
