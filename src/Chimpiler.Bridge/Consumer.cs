using System.Text;
using System.Text.Json;

namespace Chimpiler.Bridge;

/// <summary>Queue transport the Mac daemon consumes from.</summary>
public interface IJobTransport
{
    /// <summary>Take the next queued job as raw JSON, or null when empty.</summary>
    string? TakeJobJson();

    /// <summary>Post a result object back for the publisher.</summary>
    void PutResult(Dictionary<string, object?> result);
}

/// <summary>
/// Directory spool transport: jobs/ and results/ as JSON files, written
/// atomically. Stands in for the VPS queue in local testing, exactly
/// like the Python FileTransport.
/// </summary>
public sealed class FileTransport : IJobTransport
{
    private readonly string _jobsDir;
    private readonly string _resultsDir;

    public FileTransport(string root)
    {
        _jobsDir = Path.Combine(root, "jobs");
        _resultsDir = Path.Combine(root, "results");
        Directory.CreateDirectory(_jobsDir);
        Directory.CreateDirectory(_resultsDir);
    }

    public void PutJobJson(string jobJson, string jobId)
    {
        var path = Path.Combine(_jobsDir, $"{jobId}.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, jobJson);
        File.Move(tmp, path, overwrite: true);
    }

    public string? TakeJobJson()
    {
        var pending = Directory.GetFiles(_jobsDir, "*.json").OrderBy(p => p).ToList();
        if (pending.Count == 0)
        {
            return null;
        }
        var path = pending[0];
        try
        {
            return File.ReadAllText(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    public void PutResult(Dictionary<string, object?> result)
    {
        var jobId = result["job_id"] as string ?? "unknown";
        var path = Path.Combine(_resultsDir, $"{jobId}.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(result));
        File.Move(tmp, path, overwrite: true);
    }

    public Dictionary<string, object?>? GetResult(string jobId)
    {
        var path = Path.Combine(_resultsDir, $"{jobId}.json");
        if (!File.Exists(path))
        {
            return null;
        }
        return JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(path));
    }
}

/// <summary>In-process transport, for tests and local end-to-end runs.</summary>
public sealed class MemoryTransport : IJobTransport
{
    private readonly Queue<string> _jobs = new();
    public Dictionary<string, Dictionary<string, object?>> Results { get; } = new();

    public void PutJobJson(string jobJson) => _jobs.Enqueue(jobJson);

    public string? TakeJobJson() => _jobs.Count > 0 ? _jobs.Dequeue() : null;

    public void PutResult(Dictionary<string, object?> result) =>
        Results[result["job_id"] as string ?? ""] = result;
}

/// <summary>
/// Placeholder for the VPS JetStream transport. Raises until the VPS
/// queue exists and the NATS client is wired in, so nothing can
/// silently pretend to be the real queue (mirrors the Python stub).
/// </summary>
public sealed class NatsTransport : IJobTransport
{
    public string Url { get; }
    public string Stream { get; }

    public NatsTransport(string url, string stream = "BRIDGE")
    {
        Url = url;
        Stream = stream;
    }

    private static InvalidOperationException Unavailable() => new(
        "NATS transport is not wired in yet: the VPS queue step comes " +
        "after the local format tests (see the bridge design)");

    public string? TakeJobJson() => throw Unavailable();

    public void PutResult(Dictionary<string, object?> result) => throw Unavailable();
}

/// <summary>
/// The consumer handler: verify one job, hand its command to the
/// wrapper core, and shape the result. A job that fails verification
/// never reaches the wrapper and never runs. Port of consumer.py.
/// </summary>
public static class Consumer
{
    public static Dictionary<string, object?> HandleOneJob(
        string jobJson, byte[] publicKey, SeenStore seen, WrapperCore.Config config,
        string? opsStagingDir = null, OpsCore.IStepRunner? opsRunner = null,
        IReadOnlyList<string>? opsAllowedDirs = null)
    {
        JsonDocument? doc = null;
        string? jobId = null;
        string? nonce = null;
        try
        {
            doc = JsonDocument.Parse(jobJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("job_id", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    jobId = id.GetString();
                }
                if (root.TryGetProperty("nonce", out var n) && n.ValueKind == JsonValueKind.String)
                {
                    nonce = n.GetString();
                }
            }
            var job = JobFormat.VerifyJob(root, publicKey, seen);
            var command = job.GetProperty("command").GetString();
            var approved = job.GetProperty("approved").GetBoolean();
            if (OpsJob.IsOpsJob(command))
            {
                // Ops jobs route to the fixed-menu ops runner, never
                // to the wrapper core (see OpsJob).
                var ops = OpsJob.Evaluate(
                    command!, approved,
                    opsStagingDir ?? OpsJob.DefaultStagingDir,
                    opsRunner, opsAllowedDirs);
                return new Dictionary<string, object?>
                {
                    ["job_id"] = job.GetProperty("job_id").GetString(),
                    ["nonce"] = job.GetProperty("nonce").GetString(),
                    ["status"] = "done",
                    ["verdict"] = ops.Verdict,
                    ["reason"] = ops.Reason,
                    ["exit_code"] = ops.ExitCode,
                    ["stdout"] = ops.Stdout,
                    ["stderr"] = ops.Stderr,
                    ["stdout_truncated"] = false,
                    ["stderr_truncated"] = false,
                    ["duration_ms"] = 0L,
                    ["finished_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                };
            }
            var result = WrapperCore.Evaluate(
                config,
                command,
                approved: approved,
                source: "queue");
            return new Dictionary<string, object?>
            {
                ["job_id"] = job.GetProperty("job_id").GetString(),
                ["nonce"] = job.GetProperty("nonce").GetString(),
                ["status"] = "done",
                ["verdict"] = result.Verdict,
                ["reason"] = result.Reason,
                ["exit_code"] = result.ExitCode,
                ["stdout"] = result.Stdout,
                ["stderr"] = result.Stderr,
                ["stdout_truncated"] = result.StdoutTruncated,
                ["stderr_truncated"] = result.StderrTruncated,
                ["duration_ms"] = result.DurationMs,
                ["finished_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
        }
        catch (JobFormat.JobError ex)
        {
            return Rejected(jobId, nonce, ex.Verdict, ex.Detail);
        }
        catch (JsonException ex)
        {
            return Rejected(jobId, nonce, "bad_shape", $"job is not valid JSON: {ex.Message}");
        }
        finally
        {
            doc?.Dispose();
        }
    }

    private static Dictionary<string, object?> Rejected(
        string? jobId, string? nonce, string verdict, string reason) => new()
    {
        ["job_id"] = jobId,
        ["nonce"] = nonce,
        ["status"] = "rejected",
        ["verdict"] = verdict,
        ["reason"] = reason,
        ["exit_code"] = null,
        ["stdout"] = "",
        ["stderr"] = "",
        ["finished_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
    };

    /// <summary>Process every queued job once; returns how many were handled.</summary>
    public static int Drain(IJobTransport transport, byte[] publicKey, SeenStore seen,
        WrapperCore.Config config, string? opsStagingDir = null)
    {
        var handled = 0;
        while (true)
        {
            var jobJson = transport.TakeJobJson();
            if (jobJson is null)
            {
                return handled;
            }
            var result = HandleOneJob(jobJson, publicKey, seen, config, opsStagingDir);
            if (result["job_id"] is string)
            {
                transport.PutResult(result);
            }
            handled++;
        }
    }
}

/// <summary>
/// Client configuration for the klk subcommand. Two shapes: the api
/// shape (api_endpoint + mac_token_file, the real klkbridge HTTPS
/// queue) or the spool shape (spool dir, pinned publisher public key,
/// seen store — the local signed-job test transport). Queue
/// credentials are files, never values in this config.
/// </summary>
public sealed class BridgeClientConfig
{
    // Spool shape (local testing with signed jobs).
    public string? SpoolDir { get; init; }
    public string? PublicKeyHex { get; init; }
    public string? SeenStorePath { get; init; }

    // API shape (the real klkbridge HTTPS queue).
    public string? ApiEndpoint { get; init; }
    public string? MacTokenFile { get; init; }
    public int PollIntervalSecs { get; init; } = 5;

    public required string WrapperConfigPath { get; init; }

    /// <summary>
    /// Where ops jobs' install-file reads staged files from. Optional
    /// in the config file (ops_staging_dir); defaults to the ops
    /// runner's staging directory (see OpsJob.DefaultStagingDir).
    /// </summary>
    public string OpsStagingDir { get; init; } = OpsJob.DefaultStagingDir;

    public bool UseApi => ApiEndpoint is not null;

    public static BridgeClientConfig Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var raw = doc.RootElement;

        string? Get(string name) =>
            raw.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        var cfg = new BridgeClientConfig
        {
            SpoolDir = Get("spool_dir"),
            PublicKeyHex = Get("public_key_hex"),
            WrapperConfigPath = raw.GetProperty("wrapper_config").GetString()!,
            SeenStorePath = Get("seen_store"),
            ApiEndpoint = Get("api_endpoint"),
            MacTokenFile = Get("mac_token_file"),
            OpsStagingDir = Get("ops_staging_dir") ?? OpsJob.DefaultStagingDir,
            PollIntervalSecs =
                raw.TryGetProperty("poll_interval_secs", out var p)
                && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var secs)
                    ? secs
                    : 5,
        };
        if (cfg.UseApi)
        {
            if (string.IsNullOrEmpty(cfg.MacTokenFile))
            {
                throw new InvalidDataException(
                    "api config requires mac_token_file (a file path, never the token value)");
            }
        }
        else if (cfg.SpoolDir is null || cfg.PublicKeyHex is null || cfg.SeenStorePath is null)
        {
            throw new InvalidDataException(
                "config needs either the api fields (api_endpoint, mac_token_file) " +
                "or the spool fields (spool_dir, public_key_hex, seen_store)");
        }
        return cfg;
    }

    public byte[] PublicKey => Convert.FromHexString(PublicKeyHex!.Trim());

    /// <summary>
    /// Poll loop the launchd job runs, until cancelled. With api fields
    /// in the config it polls the klkbridge HTTPS API at the configured
    /// interval, handling one claimed job per poll; otherwise it drains
    /// the local file spool (the signed-job test transport).
    /// </summary>
    public async Task RunDaemonAsync(CancellationToken cancellationToken,
        TimeSpan? pollInterval = null, TextWriter? log = null)
    {
        var config = WrapperCore.LoadConfig(WrapperConfigPath);
        if (UseApi)
        {
            var interval = pollInterval ?? TimeSpan.FromSeconds(PollIntervalSecs);
            var transport = new HttpsTransport(ApiEndpoint!, MacTokenFile!);
            log?.WriteLine($"klk daemon: polling {ApiEndpoint} every {interval.TotalSeconds:0}s");
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var handled = await PollApiOnceAsync(transport, config, log, cancellationToken, OpsStagingDir);
                    if (handled > 0)
                    {
                        log?.WriteLine($"klk daemon: handled {handled} job(s)");
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Status and transport trouble are logged, never the token.
                    log?.WriteLine($"klk daemon: poll failed: {ex.GetType().Name}: {ex.Message}");
                }
                try
                {
                    await Task.Delay(interval, cancellationToken);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
            return;
        }

        var spoolInterval = pollInterval ?? TimeSpan.FromSeconds(2);
        var spool = new FileTransport(SpoolDir!);
        var seen = new SeenStore(SeenStorePath!);
        log?.WriteLine($"klk daemon: watching spool {SpoolDir}");
        while (!cancellationToken.IsCancellationRequested)
        {
            var handled = Consumer.Drain(spool, PublicKey, seen, config, OpsStagingDir);
            if (handled > 0)
            {
                log?.WriteLine($"klk daemon: handled {handled} job(s)");
            }
            try
            {
                await Task.Delay(spoolInterval, cancellationToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// One API poll cycle: claim at most one job, evaluate it, post the
    /// result. Returns 1 when a job was handled, else 0. A non-200/204
    /// status means no job this cycle and is surfaced in the log as a
    /// bare HTTP status.
    /// </summary>
    public static async Task<int> PollApiOnceAsync(HttpsTransport transport,
        WrapperCore.Config config, TextWriter? log = null,
        CancellationToken cancellationToken = default, string? opsStagingDir = null)
    {
        var (handled, _) = await PollApiCycleAsync(
            transport, config, log, cancellationToken, opsStagingDir);
        return handled;
    }

    private static async Task<(int Handled, bool Empty)> PollApiCycleAsync(
        HttpsTransport transport, WrapperCore.Config config, TextWriter? log,
        CancellationToken cancellationToken, string? opsStagingDir = null)
    {
        var (status, jobJson) = await transport.PollNextAsync(cancellationToken);
        if (status == 204)
        {
            return (0, true);
        }
        if (status != 200 || jobJson is null)
        {
            log?.WriteLine($"klk: poll returned HTTP {status}; no job this cycle");
            return (0, true);
        }
        var outcome = ApiConsumer.HandleApiJob(jobJson, config, opsStagingDir);
        if (!outcome.Evaluated || outcome.JobId is null || outcome.ResultBody is null)
        {
            log?.WriteLine($"klk: malformed API job not run: {outcome.Error}");
            return (0, false);
        }
        var postStatus = await transport.PostResultAsync(
            outcome.JobId, outcome.ResultBody, cancellationToken);
        if (postStatus != 200)
        {
            log?.WriteLine($"klk: result post for job {outcome.JobId} returned HTTP {postStatus}");
        }
        return (1, false);
    }

    /// <summary>
    /// run-once over the API: poll until the queue reports empty (204),
    /// bounded by a small number of empty polls, handling what it finds.
    /// </summary>
    public async Task<int> RunApiOnceAsync(TextWriter? log = null,
        int maxEmptyPolls = 3, CancellationToken cancellationToken = default)
    {
        var config = WrapperCore.LoadConfig(WrapperConfigPath);
        var transport = new HttpsTransport(ApiEndpoint!, MacTokenFile!);
        var handled = 0;
        var empty = 0;
        while (empty < maxEmptyPolls)
        {
            var (n, wasEmpty) = await PollApiCycleAsync(
                transport, config, log, cancellationToken, OpsStagingDir);
            handled += n;
            empty = wasEmpty ? empty + 1 : 0;
        }
        return handled;
    }
}
