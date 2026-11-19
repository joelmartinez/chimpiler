using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Chimpiler.Bridge;

/// <summary>
/// Signed job format v1: a C# port of the tested Python reference
/// (jobformat.py). A job is a small JSON object the publisher creates,
/// the VPS queue carries, and the Mac verifies before it ever reaches
/// the wrapper core. Canonical form: the job object without the "sig"
/// field, keys sorted, tight separators, UTF-8. Verification order is
/// shape, signature, expiry, replay; a verified job is recorded in the
/// seen store BEFORE it runs, so redelivery after a crash cannot run
/// it a second time.
/// </summary>
public static class JobFormat
{
    public const int FormatVersion = 1;
    public const int MaxTtlSecs = 900;
    public const int DefaultTtlSecs = 300;
    public const int ClockSkewSecs = 60;

    public sealed class JobError : Exception
    {
        public string Verdict { get; }
        public string Detail { get; }

        public JobError(string verdict, string detail) : base(detail)
        {
            Verdict = verdict;
            Detail = detail;
        }
    }

    /// <summary>Canonical signed bytes for a parsed job object.</summary>
    public static byte[] CanonicalBytes(JsonElement job)
    {
        var props = job.EnumerateObject()
            .Where(p => p.Name != "sig")
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Indented = false,
        }))
        {
            writer.WriteStartObject();
            foreach (var prop in props)
            {
                writer.WritePropertyName(prop.Name);
                WriteValue(writer, prop.Value);
            }
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                writer.WriteStringValue(value.GetString());
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(value.GetRawText());
                break;
            default:
                writer.WriteRawValue(value.GetRawText());
                break;
        }
    }

    public static void CheckShape(JsonElement job)
    {
        if (job.ValueKind != JsonValueKind.Object)
        {
            throw new JobError("bad_shape", "job is not an object");
        }
        if (!job.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number ||
            !v.TryGetInt32(out var version) || version != FormatVersion)
        {
            throw new JobError("bad_shape", "unsupported version");
        }
        foreach (var field in new[] { "job_id", "nonce", "command", "reason", "sig" })
        {
            if (!job.TryGetProperty(field, out var f) || f.ValueKind != JsonValueKind.String)
            {
                throw new JobError("bad_shape", $"field {field} missing or wrong type");
            }
        }
        if (!job.TryGetProperty("approved", out var approved) ||
            approved.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new JobError("bad_shape", "field approved missing or wrong type");
        }
        foreach (var field in new[] { "issued_at", "expires_at" })
        {
            if (!job.TryGetProperty(field, out var f) || f.ValueKind != JsonValueKind.Number ||
                !f.TryGetInt64(out _))
            {
                throw new JobError("bad_shape", $"field {field} missing or wrong type");
            }
        }
        byte[] nonce;
        byte[] sig;
        try
        {
            if (!Guid.TryParse(job.GetProperty("job_id").GetString(), out _))
            {
                throw new FormatException("bad job_id");
            }
            nonce = Convert.FromHexString(job.GetProperty("nonce").GetString()!);
            sig = Convert.FromHexString(job.GetProperty("sig").GetString()!);
        }
        catch (Exception ex)
        {
            throw new JobError("bad_shape", $"unparseable id, nonce, or sig: {ex.Message}");
        }
        if (nonce.Length < 16)
        {
            throw new JobError("bad_shape", "nonce too short");
        }
        if (sig.Length != 64)
        {
            throw new JobError("bad_shape", "sig must be 64 bytes");
        }
        if (string.IsNullOrWhiteSpace(job.GetProperty("command").GetString()))
        {
            throw new JobError("bad_shape", "empty command");
        }
        var issued = job.GetProperty("issued_at").GetInt64();
        var expires = job.GetProperty("expires_at").GetInt64();
        if (expires <= issued)
        {
            throw new JobError("bad_shape", "expiry is not after issue time");
        }
        if (expires - issued > MaxTtlSecs)
        {
            throw new JobError("bad_shape", "ttl exceeds the 900s maximum");
        }
    }

    /// <summary>
    /// Full Mac-side verification. Returns the job element or throws
    /// JobError. A job that passes is recorded in the seen store before
    /// it runs (record: true, the only mode the daemon uses).
    /// </summary>
    public static JsonElement VerifyJob(JsonElement job, byte[] publicKey, SeenStore seen,
        long? now = null, bool record = true)
    {
        var nowSecs = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        CheckShape(job);
        var sig = Convert.FromHexString(job.GetProperty("sig").GetString()!);
        if (!Ed25519.Verify(publicKey, CanonicalBytes(job), sig))
        {
            throw new JobError("bad_signature", "signature does not verify");
        }
        var issued = job.GetProperty("issued_at").GetInt64();
        var expires = job.GetProperty("expires_at").GetInt64();
        if (issued > nowSecs + ClockSkewSecs)
        {
            throw new JobError("not_yet_valid", "issued_at is in the future");
        }
        if (nowSecs > expires)
        {
            throw new JobError("expired", "job has expired");
        }
        var key = (job.GetProperty("job_id").GetString()!, job.GetProperty("nonce").GetString()!);
        if (seen.Contains(key))
        {
            throw new JobError("replay", "job_id/nonce already seen");
        }
        if (record)
        {
            seen.Record(job);
        }
        return job;
    }
}

/// <summary>
/// Persistent one-time record of (job_id, nonce) pairs. Append-only
/// JSONL on disk, loaded into memory on open; pruned only once an
/// entry is past expiry plus a grace window, when it could never
/// verify again anyway. Port of the Python SeenStore.
/// </summary>
public sealed class SeenStore
{
    public const int PruneGraceSecs = 3600;

    private readonly string _path;
    private readonly Dictionary<(string JobId, string Nonce), long> _seen = new();

    public SeenStore(string path)
    {
        _path = path;
        if (!File.Exists(path))
        {
            return;
        }
        foreach (var line in File.ReadLines(path))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var rec = doc.RootElement;
                _seen[(rec.GetProperty("job_id").GetString()!,
                       rec.GetProperty("nonce").GetString()!)] =
                    rec.GetProperty("expires_at").GetInt64();
            }
            catch
            {
                // A torn final line is ignored, like the Python store.
            }
        }
    }

    public bool Contains((string JobId, string Nonce) key) => _seen.ContainsKey(key);

    public void Record(JsonElement job)
    {
        var jobId = job.GetProperty("job_id").GetString()!;
        var nonce = job.GetProperty("nonce").GetString()!;
        var expires = job.GetProperty("expires_at").GetInt64();
        _seen[(jobId, nonce)] = expires;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var line = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["job_id"] = jobId,
            ["nonce"] = nonce,
            ["expires_at"] = expires,
        }) + "\n";
        using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(Encoding.UTF8.GetBytes(line));
    }
}
