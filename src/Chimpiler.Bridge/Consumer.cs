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
        string jobJson, byte[] publicKey, SeenStore seen, WrapperCore.Config config)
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
            var result = WrapperCore.Evaluate(
                config,
                job.GetProperty("command").GetString(),
                approved: job.GetProperty("approved").GetBoolean(),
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
        WrapperCore.Config config)
    {
        var handled = 0;
        while (true)
        {
            var jobJson = transport.TakeJobJson();
            if (jobJson is null)
            {
                return handled;
            }
            var result = HandleOneJob(jobJson, publicKey, seen, config);
            if (result["job_id"] is string)
            {
                transport.PutResult(result);
            }
            handled++;
        }
    }
}

/// <summary>
/// Client configuration for the agentbridge subcommand: where the spool
/// lives, which publisher public key is pinned, and where the wrapper
/// config and seen store live. Queue credentials are files, never
/// values in this config.
/// </summary>
public sealed class BridgeClientConfig
{
    public required string SpoolDir { get; init; }
    public required string PublicKeyHex { get; init; }
    public required string WrapperConfigPath { get; init; }
    public required string SeenStorePath { get; init; }

    public static BridgeClientConfig Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var raw = doc.RootElement;
        return new BridgeClientConfig
        {
            SpoolDir = raw.GetProperty("spool_dir").GetString()!,
            PublicKeyHex = raw.GetProperty("public_key_hex").GetString()!,
            WrapperConfigPath = raw.GetProperty("wrapper_config").GetString()!,
            SeenStorePath = raw.GetProperty("seen_store").GetString()!,
        };
    }

    public byte[] PublicKey => Convert.FromHexString(PublicKeyHex.Trim());

    /// <summary>
    /// Poll loop the launchd job runs: drain the spool, wait, repeat,
    /// until cancelled. Reconnect/backoff for the real NATS transport
    /// lands with that transport; the file spool is local and needs
    /// none.
    /// </summary>
    public async Task RunDaemonAsync(CancellationToken cancellationToken,
        TimeSpan? pollInterval = null, TextWriter? log = null)
    {
        var interval = pollInterval ?? TimeSpan.FromSeconds(2);
        var transport = new FileTransport(SpoolDir);
        var seen = new SeenStore(SeenStorePath);
        var config = WrapperCore.LoadConfig(WrapperConfigPath);
        log?.WriteLine($"agentbridge daemon: watching spool {SpoolDir}");
        while (!cancellationToken.IsCancellationRequested)
        {
            var handled = Consumer.Drain(transport, PublicKey, seen, config);
            if (handled > 0)
            {
                log?.WriteLine($"agentbridge daemon: handled {handled} job(s)");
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
    }
}
