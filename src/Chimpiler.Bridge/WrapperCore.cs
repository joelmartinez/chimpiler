using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Chimpiler.Bridge;

/// <summary>
/// Mac command bridge wrapper core: a C# port of the tested Python
/// reference (wrapper.py). Receives a raw command string, decides
/// whether it may run, and runs it with NO shell. See the Python file
/// for the full rule commentary; the rules are identical:
/// metacharacters reject outright, blocked programs never run (even
/// with an approval claim) apart from the owner's approved_programs
/// exception, execution is direct with a fixed workdir,
/// a scrubbed environment, a timeout and output caps, and every
/// attempt appends exactly one JSON record to the audit log.
/// </summary>
public static class WrapperCore
{
    private static readonly HashSet<char> Metacharacters =
        new("|;&$`<>()[]{}\\\n\r\0".ToCharArray());
    private static readonly HashSet<char> GlobChars = new("*?");

    public static readonly HashSet<string> BlockedPrograms = new()
    {
        "sh", "bash", "zsh", "dash", "ash", "fish", "csh", "tcsh", "ksh",
        "python", "python2", "python3", "perl", "ruby", "node", "php", "lua",
        "osascript", "tclsh", "expect",
        "sudo", "su", "doas", "pkexec",
        "env", "xargs", "git", "awk", "gawk", "mawk", "nawk",
        "ssh", "scp", "sftp", "nc", "netcat", "curl", "wget",
        "vi", "vim", "nvim", "nano", "emacs", "less", "more", "man",
    };

    /// <summary>
    /// The owner's config may open up blocked programs by naming
    /// them in its "approved_programs" list (owner's direction,
    /// 2026-12-02: the list may name anything the owner wants).
    /// A named program runs only on jobs that carry the owner's
    /// approval claim; the allowlist still cannot name it, and
    /// unapproved jobs are still refused. Programs the config does
    /// not name stay blocked in every case.
    /// </summary>

    private static readonly Dictionary<string, HashSet<string>> HardDeniedArgs = new()
    {
        ["find"] = new() { "-exec", "-execdir", "-ok", "-okdir", "-delete",
                           "-fprint", "-fprint0", "-fprintf", "-fls" },
        ["tar"] = new() { "--checkpoint-action", "--to-command", "--use-compress-program" },
        ["sed"] = new(),
    };

    private static readonly Dictionary<string, string[]> HardDeniedArgPrefixes = new()
    {
        ["sed"] = new[] { "--file=", "-f", "--expression=s/" },
    };

    public const string SafePath = "/usr/bin:/bin:/usr/sbin:/sbin";
    public const double DefaultTimeoutSecs = 30.0;
    public const double MaxTimeoutSecs = 300.0;
    public const int DefaultOutputCapBytes = 65536;

    public sealed class AllowEntry
    {
        public required string Program { get; init; }
        public string Mode { get; init; } = "constrained"; // any | none | exact | constrained
        public List<string> Args { get; init; } = new();
        public int? MaxArgs { get; init; }
        public string? AllowedArgPattern { get; init; }
        public List<string> DeniedArgs { get; init; } = new();
        public List<string> DeniedArgPrefixes { get; init; } = new();
        public double? TimeoutSecs { get; init; }
        public int? OutputCapBytes { get; init; }
    }

    public sealed class Config
    {
        public required Dictionary<string, AllowEntry> Entries { get; init; }
        public HashSet<string> ApprovedPrograms { get; init; } = new();
        public required string Workdir { get; init; }
        public required string AuditLog { get; init; }
        public double TimeoutSecs { get; init; } = DefaultTimeoutSecs;
        public int OutputCapBytes { get; init; } = DefaultOutputCapBytes;
    }

    public sealed class Result
    {
        public required string Verdict { get; init; } // allowlisted | approved | denied | rejected | error | timeout
        public required string Reason { get; init; }
        public List<string> Argv { get; init; } = new();
        public int? ExitCode { get; init; }
        public string Stdout { get; init; } = "";
        public string Stderr { get; init; } = "";
        public bool StdoutTruncated { get; init; }
        public bool StderrTruncated { get; init; }
        public int DurationMs { get; set; }
    }

    public static Config LoadConfig(string path) => LoadConfigJson(File.ReadAllText(path));

    public static Config LoadConfigJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var raw = doc.RootElement;
        var entries = new Dictionary<string, AllowEntry>();
        foreach (var item in raw.GetProperty("allowlist").EnumerateArray())
        {
            var entry = new AllowEntry
            {
                Program = item.GetProperty("program").GetString()!,
                Mode = GetStr(item, "mode") ?? "constrained",
                Args = GetStrList(item, "args"),
                MaxArgs = GetInt(item, "max_args"),
                AllowedArgPattern = GetStr(item, "allowed_arg_pattern"),
                DeniedArgs = GetStrList(item, "denied_args"),
                DeniedArgPrefixes = GetStrList(item, "denied_arg_prefixes"),
                TimeoutSecs = GetDouble(item, "timeout_secs"),
                OutputCapBytes = GetInt(item, "output_cap_bytes"),
            };
            var baseName = Path.GetFileName(entry.Program);
            if (BlockedPrograms.Contains(baseName))
            {
                throw new InvalidDataException(
                    $"allowlist entry for blocked program '{entry.Program}' is not permitted in v1");
            }
            if (entry.Mode is not ("any" or "none" or "exact" or "constrained"))
            {
                throw new InvalidDataException($"bad mode for '{entry.Program}': '{entry.Mode}'");
            }
            if (entry.Mode == "any" && HardDeniedArgs.ContainsKey(baseName))
            {
                throw new InvalidDataException(
                    $"'{entry.Program}' may only be allowlisted with constrained argument rules");
            }
            entries[entry.Program] = entry;
        }
        var approvedPrograms = new HashSet<string>();
        if (raw.TryGetProperty("approved_programs", out var ap) && ap.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in ap.EnumerateArray())
            {
                approvedPrograms.Add(Path.GetFileName(item.GetString()!));
            }
        }
        return new Config
        {
            Entries = entries,
            ApprovedPrograms = approvedPrograms,
            Workdir = raw.GetProperty("workdir").GetString()!,
            AuditLog = raw.GetProperty("audit_log").GetString()!,
            TimeoutSecs = GetDouble(raw, "timeout_secs") ?? DefaultTimeoutSecs,
            OutputCapBytes = GetInt(raw, "output_cap_bytes") ?? DefaultOutputCapBytes,
        };
    }

    private static string? GetStr(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static double? GetDouble(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static List<string> GetStrList(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetString()!).ToList()
            : new List<string>();

    public static List<char> FindMetacharacters(string raw) =>
        raw.Where(c => Metacharacters.Contains(c)).Distinct().OrderBy(c => c).ToList();

    /// <summary>
    /// POSIX-style tokenising for strings that already passed the raw
    /// metacharacter check (which rejects backslash outright), so quotes
    /// group words but cannot smuggle shell syntax. Throws on unbalanced
    /// quotes, mirroring shlex.
    /// </summary>
    public static List<string> Tokenize(string raw)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        char? quote = null;
        foreach (var ch in raw)
        {
            if (quote is not null)
            {
                if (ch == quote)
                {
                    quote = null;
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '\'' or '"')
            {
                quote = ch;
                inToken = true;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
            }
            else
            {
                current.Append(ch);
                inToken = true;
            }
        }
        if (quote is not null)
        {
            throw new FormatException("No closing quotation");
        }
        if (inToken)
        {
            tokens.Add(current.ToString());
        }
        return tokens;
    }

    private static string? CheckEntry(AllowEntry entry, List<string> argv)
    {
        var args = argv.Skip(1).ToList();
        var baseName = Path.GetFileName(argv[0]);
        if (HardDeniedArgs.TryGetValue(baseName, out var hardDenied))
        {
            foreach (var bad in hardDenied)
            {
                if (args.Contains(bad))
                {
                    return $"argument '{bad}' is hard-denied for {baseName}";
                }
            }
        }
        if (HardDeniedArgPrefixes.TryGetValue(baseName, out var hardPrefixes))
        {
            foreach (var prefix in hardPrefixes)
            {
                if (args.Any(a => a.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    return $"argument prefix '{prefix}' is hard-denied for {baseName}";
                }
            }
        }
        if (entry.Mode == "none" && args.Count > 0)
        {
            return $"{entry.Program} takes no arguments";
        }
        if (entry.Mode == "exact" && !args.SequenceEqual(entry.Args))
        {
            return $"{entry.Program} requires exact arguments";
        }
        if (entry.Mode is "any" or "exact" or "none")
        {
            return null;
        }
        // constrained
        if (entry.MaxArgs is not null && args.Count > entry.MaxArgs)
        {
            return $"too many arguments for {entry.Program} (max {entry.MaxArgs})";
        }
        foreach (var arg in args)
        {
            if (entry.DeniedArgs.Contains(arg))
            {
                return $"argument '{arg}' is denied for {entry.Program}";
            }
            foreach (var prefix in entry.DeniedArgPrefixes)
            {
                if (arg.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return $"arguments starting with '{prefix}' are denied for {entry.Program}";
                }
            }
            if (entry.AllowedArgPattern is not null &&
                !Regex.IsMatch(arg, $"^(?:{entry.AllowedArgPattern})$"))
            {
                return $"argument '{arg}' does not match the rule for {entry.Program}";
            }
            if (arg.Any(c => GlobChars.Contains(c)))
            {
                return "glob characters are not expanded and are not allowed here";
            }
        }
        return null;
    }

    private static (AllowEntry? Entry, string Reason) MatchAllowlist(Config config, List<string> argv)
    {
        var program = argv[0];
        config.Entries.TryGetValue(program, out var entry);
        if (entry is null && !program.Contains('/'))
        {
            entry = config.Entries.Values.FirstOrDefault(
                cand => Path.GetFileName(cand.Program) == program);
        }
        if (entry is null)
        {
            return (null, $"'{program}' is not on the allowlist");
        }
        if (program.Contains('/') && program != entry.Program &&
            Path.GetFileName(entry.Program) != program)
        {
            return (null, $"path '{program}' does not match the allowlist entry");
        }
        var reason = CheckEntry(entry, argv);
        return reason is not null ? (null, reason) : (entry, "");
    }

    private static Dictionary<string, string> BuildEnv()
    {
        var env = new Dictionary<string, string>
        {
            ["PATH"] = SafePath,
            ["LANG"] = "en_US.UTF-8",
            ["LC_ALL"] = "en_US.UTF-8",
            ["TERM"] = "dumb",
        };
        // Programs the owner runs through the bridge (brew, git)
        // expect the account's home directory in the environment;
        // the daemon's own environment does not carry it, so supply
        // the profile path of the account the client runs as.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            env["HOME"] = home;
        }
        return env;
    }

    private static (string Text, bool Truncated) Cap(byte[] data, int cap)
    {
        var truncated = data.Length > cap;
        var slice = truncated ? data.AsSpan(0, cap) : data.AsSpan();
        return (Encoding.UTF8.GetString(slice), truncated);
    }

    private static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static void WriteAudit(Config config, string raw, Result result, bool approved, string source)
    {
        var record = new Dictionary<string, object?>
        {
            ["ts"] = DateTimeOffset.UtcNow.ToString("o"),
            ["source"] = source,
            ["raw"] = raw,
            ["argv"] = result.Argv,
            ["verdict"] = result.Verdict,
            ["reason"] = result.Reason,
            ["approved_claim"] = approved,
            ["exit_code"] = result.ExitCode,
            ["duration_ms"] = result.DurationMs,
            ["stdout_sha256"] = Sha256Hex(result.Stdout),
            ["stderr_sha256"] = Sha256Hex(result.Stderr),
            ["stdout_truncated"] = result.StdoutTruncated,
            ["stderr_truncated"] = result.StderrTruncated,
        };
        var path = config.AuditLog;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var line = JsonSerializer.Serialize(record) + "\n";
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(Encoding.UTF8.GetBytes(line));
    }

    /// <summary>Decide and (when allowed) run one raw command. Always audits.</summary>
    public static Result Evaluate(Config config, string? raw, bool approved = false, string source = "local")
    {
        var sw = Stopwatch.StartNew();
        var result = DecideAndRun(config, raw, approved);
        result.DurationMs = (int)sw.ElapsedMilliseconds;
        WriteAudit(config, raw ?? "", result, approved, source);
        return result;
    }

    private static Result DecideAndRun(Config config, string? raw, bool approved)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new Result { Verdict = "rejected", Reason = "empty command" };
        }
        var bad = FindMetacharacters(raw);
        if (bad.Count > 0)
        {
            var shown = string.Join(", ", bad.Select(c => c switch
            {
                '\n' => "'\\n'",
                '\r' => "'\\r'",
                '\0' => "'\\0'",
                _ => $"'{c}'",
            }));
            return new Result
            {
                Verdict = "rejected",
                Reason = $"shell metacharacters disqualify this command: {shown}",
            };
        }
        List<string> argv;
        try
        {
            argv = Tokenize(raw);
        }
        catch (FormatException ex)
        {
            return new Result { Verdict = "rejected", Reason = $"could not parse command: {ex.Message}" };
        }
        if (argv.Count == 0)
        {
            return new Result { Verdict = "rejected", Reason = "empty command" };
        }

        var program = argv[0];
        var baseName = Path.GetFileName(program);
        if (BlockedPrograms.Contains(baseName)
            && !(approved && config.ApprovedPrograms.Contains(baseName)))
        {
            return new Result
            {
                Verdict = "rejected",
                Reason = $"'{baseName}' is a blocked program (shell, interpreter, or tool that runs other programs)",
                Argv = argv,
            };
        }
        if (program.Contains('/') && !Path.IsPathFullyQualified(program))
        {
            return new Result { Verdict = "rejected", Reason = "relative program paths are not allowed", Argv = argv };
        }

        var (entry, reason) = MatchAllowlist(config, argv);
        string verdict;
        if (entry is not null)
        {
            verdict = "allowlisted";
        }
        else if (approved)
        {
            verdict = "approved";
        }
        else
        {
            return new Result { Verdict = "denied", Reason = reason, Argv = argv };
        }

        var timeout = config.TimeoutSecs;
        var cap = config.OutputCapBytes;
        if (entry is not null)
        {
            if (entry.TimeoutSecs is not null) timeout = entry.TimeoutSecs.Value;
            if (entry.OutputCapBytes is not null) cap = entry.OutputCapBytes.Value;
        }
        timeout = Math.Min(Math.Max(timeout, 0.05), MaxTimeoutSecs);

        if (!Directory.Exists(config.Workdir))
        {
            return new Result
            {
                Verdict = "error",
                Reason = $"working directory does not exist: {config.Workdir}",
                Argv = argv,
            };
        }

        var psi = new ProcessStartInfo
        {
            FileName = program,
            WorkingDirectory = config.Workdir,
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
        foreach (var (key, value) in BuildEnv())
        {
            psi.Environment[key] = value;
        }

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            var notFound = ex.Message.Contains("No such file", StringComparison.OrdinalIgnoreCase);
            return new Result
            {
                Verdict = "error",
                Reason = notFound ? $"program not found: {program}" : $"program not executable: {program}",
                Argv = argv,
            };
        }
        proc.StandardInput.Close();
        var stdoutTask = proc.StandardOutput.BaseStream.ReadAllBytesAsync();
        var stderrTask = proc.StandardError.BaseStream.ReadAllBytesAsync();
        if (!proc.WaitForExit((int)(timeout * 1000)))
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            proc.WaitForExit();
            var (outText, outTrunc) = Cap(stdoutTask.GetAwaiter().GetResult(), cap);
            var (errText, errTrunc) = Cap(stderrTask.GetAwaiter().GetResult(), cap);
            return new Result
            {
                Verdict = "timeout",
                Reason = $"command exceeded {timeout}s timeout",
                Argv = argv,
                Stdout = outText,
                Stderr = errText,
                StdoutTruncated = outTrunc,
                StderrTruncated = errTrunc,
            };
        }
        var (stdout, stdoutTrunc) = Cap(stdoutTask.GetAwaiter().GetResult(), cap);
        var (stderr, stderrTrunc) = Cap(stderrTask.GetAwaiter().GetResult(), cap);
        return new Result
        {
            Verdict = verdict,
            Reason = proc.ExitCode == 0 ? "ok" : $"exited {proc.ExitCode}",
            Argv = argv,
            ExitCode = proc.ExitCode,
            Stdout = stdout,
            Stderr = stderr,
            StdoutTruncated = stdoutTrunc,
            StderrTruncated = stderrTrunc,
        };
    }
}

internal static class StreamReadExtensions
{
    public static async Task<byte[]> ReadAllBytesAsync(this Stream stream)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        return ms.ToArray();
    }
}
