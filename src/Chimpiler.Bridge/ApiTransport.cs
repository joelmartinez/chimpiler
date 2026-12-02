using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Chimpiler.Bridge;

/// <summary>
/// HTTPS transport for the klkbridge API (Joel's 2026-11-29 direction:
/// a simple HTTPS web API replaces the NATS/signed-job queue design).
/// The Mac token is read from its file at every use; the token value
/// never appears in config values, URLs, or logs.
/// </summary>
public sealed class HttpsTransport
{
    private readonly string _endpoint;
    private readonly string _macTokenFile;
    private readonly HttpClient _http;

    public HttpsTransport(string endpoint, string macTokenFile, HttpClient? http = null)
    {
        _endpoint = endpoint.TrimEnd('/');
        _macTokenFile = macTokenFile;
        _http = http ?? new HttpClient();
    }

    private string ReadToken() => File.ReadAllText(_macTokenFile).Trim();

    private HttpRequestMessage NewRequest(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, _endpoint + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ReadToken());
        return req;
    }

    /// <summary>
    /// Poll GET /jobs/next once. Returns the HTTP status and, on 200,
    /// the claimed job JSON. 204 means the queue is empty; any other
    /// status (the API answers a generic 404 for auth trouble) is
    /// surfaced to the caller as a status, never hidden.
    /// </summary>
    public async Task<(int Status, string? JobJson)> PollNextAsync(
        CancellationToken cancellationToken = default)
    {
        using var req = NewRequest(HttpMethod.Get, "/jobs/next");
        using var resp = await _http.SendAsync(req, cancellationToken);
        if (resp.StatusCode == HttpStatusCode.OK)
        {
            return (200, await resp.Content.ReadAsStringAsync(cancellationToken));
        }
        return ((int)resp.StatusCode, null);
    }

    /// <summary>
    /// Post POST /jobs/&lt;id&gt;/result with the wrapper outcome shaped
    /// as {exit_code, stdout, stderr}. Returns the HTTP status.
    /// </summary>
    public async Task<int> PostResultAsync(string jobId,
        Dictionary<string, object?> result,
        CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["exit_code"] = result["exit_code"],
            ["stdout"] = result["stdout"] as string ?? "",
            ["stderr"] = result["stderr"] as string ?? "",
        };
        using var req = NewRequest(HttpMethod.Post, $"/jobs/{jobId}/result");
        req.Content = new StringContent(
            JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, cancellationToken);
        return (int)resp.StatusCode;
    }
}

/// <summary>
/// The API-job handler: parse one job claimed from the klkbridge API,
/// run its command through the wrapper core, and shape the result for
/// posting. A malformed job never reaches the wrapper.
/// </summary>
public static class ApiConsumer
{
    public sealed class Outcome
    {
        /// <summary>Job id when one could be read from the job JSON.</summary>
        public string? JobId { get; init; }

        /// <summary>True when the job was well-formed and evaluated.</summary>
        public bool Evaluated { get; init; }

        /// <summary>Why a malformed job was not evaluated.</summary>
        public string? Error { get; init; }

        /// <summary>{exit_code, stdout, stderr} for POST /jobs/&lt;id&gt;/result.</summary>
        public Dictionary<string, object?>? ResultBody { get; init; }
    }

    public static Outcome HandleApiJob(string jobJson, WrapperCore.Config config,
        string? opsStagingDir = null, OpsCore.IStepRunner? opsRunner = null,
        IReadOnlyList<string>? opsAllowedDirs = null)
    {
        string? jobId = null;
        try
        {
            using var doc = JsonDocument.Parse(jobJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Malformed(jobId, "job is not a JSON object");
            }
            if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            {
                jobId = id.GetString();
            }
            if (string.IsNullOrEmpty(jobId))
            {
                return Malformed(jobId, "job has no id");
            }
            if (!root.TryGetProperty("command", out var cmd)
                || cmd.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(cmd.GetString()))
            {
                return Malformed(jobId, "job has no command");
            }
            var approved = root.TryGetProperty("approved", out var ap)
                && ap.ValueKind == JsonValueKind.True;
            if (OpsJob.IsOpsJob(cmd.GetString()))
            {
                // Ops jobs route to the fixed-menu ops runner, never
                // to the wrapper core (see OpsJob).
                var ops = OpsJob.Evaluate(
                    cmd.GetString()!, approved,
                    opsStagingDir ?? OpsJob.DefaultStagingDir,
                    opsRunner, opsAllowedDirs);
                return new Outcome
                {
                    JobId = jobId,
                    Evaluated = true,
                    ResultBody = new Dictionary<string, object?>
                    {
                        ["exit_code"] = ops.ExitCode,
                        ["stdout"] = ops.Stdout,
                        ["stderr"] = ops.Stderr,
                    },
                };
            }
            var result = WrapperCore.Evaluate(
                config, cmd.GetString(), approved, source: "queue");
            // Mirror the CLI exit-code mapping: denied/rejected verdicts
            // with no process exit code report 126.
            var exitCode = result.ExitCode ?? result.Verdict switch
            {
                "denied" or "rejected" => 126,
                "error" or "timeout" => 1,
                _ => 0,
            };
            return new Outcome
            {
                JobId = jobId,
                Evaluated = true,
                ResultBody = new Dictionary<string, object?>
                {
                    ["exit_code"] = exitCode,
                    ["stdout"] = result.Stdout,
                    ["stderr"] = result.Stderr,
                },
            };
        }
        catch (JsonException ex)
        {
            return Malformed(jobId, $"job is not valid JSON: {ex.Message}");
        }
    }

    private static Outcome Malformed(string? jobId, string error) => new()
    {
        JobId = jobId,
        Evaluated = false,
        Error = error,
    };
}
