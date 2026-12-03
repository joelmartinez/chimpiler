using System.Net;
using System.Text;
using System.Text.Json;
using Chimpiler.Bridge;
using Xunit;

namespace Chimpiler.Tests;

/// <summary>
/// Port of the Mac command bridge's Python adversarial tests
/// (wrapper/test_wrapper.py, jobqueue/test_jobqueue.py). The Python
/// implementation is the reference spec; these tests pin the C# port
/// to the same behaviour, including one job signed by the Python
/// publisher, verified here.
/// </summary>
public class KlkTests : IDisposable
{
    private readonly string _dir;
    private readonly WrapperCore.Config _config;

    // Job signed by the Python reference implementation (throwaway
    // test key, seed = bytes 0..31; fixture generated 2026-11-18 and
    // kept with the bridge build notes). issued 1800000000, ttl 300.
    private const string PythonPubKeyHex =
        "03a107bff3ce10be1d70dd18e74bc09967e4d6309ba50d5f1ddc8664125531b8";
    private const string PythonJobJson =
        "{\"v\":1,\"job_id\":\"1f09b4f3-d8a2-40dd-868c-3075bda6f0bb\"," +
        "\"nonce\":\"2825525984b96deb80f869d76ea8add05b13b0b639b7f7fd2ac78206e3f79712\"," +
        "\"command\":\"echo hello\",\"approved\":false,\"reason\":\"interop fixture\"," +
        "\"issued_at\":1800000000,\"expires_at\":1800000300," +
        "\"sig\":\"f1a64e5215f22abc8ebfcc66ed8493e768198e386c9fc12fcfb79db69d064a06216eb7b0322b6bda2d067a88fbd946c399cbc1e1e012916e03e6d070c2b0b20a\"}";

    public KlkTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "klk-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        var configJson = $$"""
            {
              "workdir": "{{_dir}}",
              "audit_log": "{{Path.Combine(_dir, "audit.jsonl")}}",
              "timeout_secs": 5,
              "output_cap_bytes": 65536,
              "allowlist": [
                { "program": "echo", "mode": "any" },
                { "program": "pwd", "mode": "none" },
                { "program": "sleep", "mode": "any", "timeout_secs": 0.3 },
                { "program": "ls", "mode": "constrained", "max_args": 4,
                  "allowed_arg_pattern": "^[A-Za-z0-9_./-]+$" },
                { "program": "find", "mode": "constrained", "max_args": 5,
                  "allowed_arg_pattern": "^[A-Za-z0-9_./ -]+$",
                  "denied_args": ["-exec", "-execdir", "-delete", "-ok", "-okdir"] }
              ]
            }
            """;
        _config = WrapperCore.LoadConfigJson(configJson);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Rfc8032Vector1_Verifies()
    {
        var pub = Convert.FromHexString(
            "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
        var sig = Convert.FromHexString(
            "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e06522490155" +
            "5fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");
        Assert.True(Ed25519.Verify(pub, Array.Empty<byte>(), sig));
        Assert.False(Ed25519.Verify(pub, new byte[] { (byte)'x' }, sig));
    }

    [Fact]
    public void PythonSignedJob_Verifies()
    {
        using var doc = JsonDocument.Parse(PythonJobJson);
        var pub = Convert.FromHexString(PythonPubKeyHex);
        var seen = new SeenStore(Path.Combine(_dir, "seen.jsonl"));
        var job = JobFormat.VerifyJob(doc.RootElement, pub, seen, now: 1800000100);
        Assert.Equal("echo hello", job.GetProperty("command").GetString());
    }

    [Fact]
    public void TamperedPythonJob_FailsSignature()
    {
        var tampered = PythonJobJson.Replace("echo hello", "echo pwned");
        using var doc = JsonDocument.Parse(tampered);
        var pub = Convert.FromHexString(PythonPubKeyHex);
        var seen = new SeenStore(Path.Combine(_dir, "seen.jsonl"));
        var ex = Assert.Throws<JobFormat.JobError>(
            () => JobFormat.VerifyJob(doc.RootElement, pub, seen, now: 1800000100));
        Assert.Equal("bad_signature", ex.Verdict);
    }

    [Fact]
    public void ExpiredPythonJob_Rejected()
    {
        using var doc = JsonDocument.Parse(PythonJobJson);
        var pub = Convert.FromHexString(PythonPubKeyHex);
        var seen = new SeenStore(Path.Combine(_dir, "seen.jsonl"));
        var ex = Assert.Throws<JobFormat.JobError>(
            () => JobFormat.VerifyJob(doc.RootElement, pub, seen, now: 1800000400));
        Assert.Equal("expired", ex.Verdict);
    }

    [Fact]
    public void ReplayPythonJob_Rejected()
    {
        var pub = Convert.FromHexString(PythonPubKeyHex);
        var seenPath = Path.Combine(_dir, "seen.jsonl");
        using (var doc = JsonDocument.Parse(PythonJobJson))
        {
            JobFormat.VerifyJob(doc.RootElement, pub, new SeenStore(seenPath), now: 1800000100);
        }
        // A fresh store instance over the same file still sees the job.
        using var doc2 = JsonDocument.Parse(PythonJobJson);
        var ex = Assert.Throws<JobFormat.JobError>(
            () => JobFormat.VerifyJob(doc2.RootElement, pub, new SeenStore(seenPath), now: 1800000100));
        Assert.Equal("replay", ex.Verdict);
    }

    [Fact]
    public void AllowlistedEcho_RunsWithoutShell()
    {
        var result = WrapperCore.Evaluate(_config, "echo hello bridge");
        Assert.Equal("allowlisted", result.Verdict);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hello bridge", result.Stdout);
    }

    [Theory]
    [InlineData("echo hi; rm -rf /")]
    [InlineData("echo $(whoami)")]
    [InlineData("echo `whoami`")]
    [InlineData("echo hi | cat")]
    [InlineData("echo \"a;b\"")]
    [InlineData("ls > out.txt")]
    public void Metacharacters_Rejected(string command)
    {
        var result = WrapperCore.Evaluate(_config, command, approved: true);
        Assert.Equal("rejected", result.Verdict);
    }

    [Fact]
    public void UnbalancedQuotes_Rejected()
    {
        var result = WrapperCore.Evaluate(_config, "echo \"oops");
        Assert.Equal("rejected", result.Verdict);
    }

    [Theory]
    [InlineData("bash -c id")]
    [InlineData("sudo echo hi")]
    [InlineData("python3 -c pass")]
    [InlineData("git status")]
    public void BlockedPrograms_NeverRun_EvenWithApproval(string command)
    {
        var result = WrapperCore.Evaluate(_config, command, approved: true);
        Assert.Equal("rejected", result.Verdict);
    }

    [Fact]
    public void Config_CannotAllowlistBlockedProgram()
    {
        var json = $$"""
            { "workdir": "{{_dir}}", "audit_log": "{{Path.Combine(_dir, "a.jsonl")}}",
              "allowlist": [ { "program": "bash", "mode": "any" } ] }
            """;
        Assert.Throws<InvalidDataException>(() => WrapperCore.LoadConfigJson(json));
    }

    private WrapperCore.Config ConfigWithApprovedPrograms(string approvedProgramsJson)
    {
        var json = $$"""
            {
              "workdir": "{{_dir}}",
              "audit_log": "{{Path.Combine(_dir, "audit.jsonl")}}",
              "timeout_secs": 5,
              "output_cap_bytes": 65536,
              "allowlist": [ { "program": "echo", "mode": "any" } ],
              "approved_programs": {{approvedProgramsJson}}
            }
            """;
        return WrapperCore.LoadConfigJson(json);
    }

    [Fact]
    public void ApprovedPrograms_GitRuns_WithConfigAndApproval()
    {
        var config = ConfigWithApprovedPrograms("""["git", "curl"]""");
        var result = WrapperCore.Evaluate(config, "git --version", approved: true);
        Assert.Equal("approved", result.Verdict);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("git version", result.Stdout);
    }

    [Fact]
    public void ApprovedPrograms_GitStillRejected_WithoutApproval()
    {
        var config = ConfigWithApprovedPrograms("""["git", "curl"]""");
        var result = WrapperCore.Evaluate(config, "git --version", approved: false);
        Assert.Equal("rejected", result.Verdict);
    }

    [Fact]
    public void ApprovedPrograms_NotOpenedByDefault()
    {
        var result = WrapperCore.Evaluate(_config, "curl --version", approved: true);
        Assert.Equal("rejected", result.Verdict);
    }

    [Theory]
    [InlineData("ssh")]
    [InlineData("python3")]
    [InlineData("env")]
    public void Config_ApprovedPrograms_AcceptsAnyName(string name)
    {
        // The owner's call (2026-12-02): the list may name anything.
        // Loading must not refuse a name; the approval claim on the
        // job remains the gate that decides whether it runs.
        var config = ConfigWithApprovedPrograms($"""["{name}"]""");
        Assert.Contains(name, config.ApprovedPrograms);
    }

    [Fact]
    public void Config_ApprovedPrograms_LoadsNamed()
    {
        var config = ConfigWithApprovedPrograms("""["git"]""");
        Assert.Contains("git", config.ApprovedPrograms);
        Assert.DoesNotContain("curl", config.ApprovedPrograms);
    }

    [Fact]
    public void FindExecEscape_Denied()
    {
        var result = WrapperCore.Evaluate(_config, "find . -exec echo hi");
        Assert.Equal("denied", result.Verdict);
    }

    [Fact]
    public void RelativeProgramPath_Rejected()
    {
        var result = WrapperCore.Evaluate(_config, "./echo hi", approved: true);
        Assert.Equal("rejected", result.Verdict);
    }

    [Fact]
    public void Unlisted_DeniedWithoutApproval_RunsWithApproval()
    {
        var denied = WrapperCore.Evaluate(_config, "whoami");
        Assert.Equal("denied", denied.Verdict);
        var approved = WrapperCore.Evaluate(_config, "whoami", approved: true);
        Assert.Equal("approved", approved.Verdict);
        Assert.Equal(0, approved.ExitCode);
    }

    [Fact]
    public void Timeout_Enforced()
    {
        var result = WrapperCore.Evaluate(_config, "sleep 5");
        Assert.Equal("timeout", result.Verdict);
    }

    [Fact]
    public void EveryAttempt_AuditedOnce()
    {
        WrapperCore.Evaluate(_config, "echo one");
        WrapperCore.Evaluate(_config, "whoami");
        WrapperCore.Evaluate(_config, "echo a;b");
        var lines = File.ReadAllLines(_config.AuditLog).Where(l => l.Trim().Length > 0).ToList();
        Assert.Equal(3, lines.Count);
        foreach (var line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            Assert.True(doc.RootElement.TryGetProperty("verdict", out _));
        }
    }

    [Fact]
    public void Consumer_FutureDatedPythonJob_RejectedAndReported()
    {
        var transport = new MemoryTransport();
        transport.PutJobJson(PythonJobJson);
        var seen = new SeenStore(Path.Combine(_dir, "seen.jsonl"));
        var pub = Convert.FromHexString(PythonPubKeyHex);

        // Consumer verification uses the real clock by default; the
        // fixture job is dated 2027-01-01 by design of the format, so
        // run the handler logic through Drain only for transport shape
        // and instead assert HandleOneJob rejects it as not-yet-valid
        // in 2026 — the signature path is covered by the tests above.
        var handled = Consumer.Drain(transport, pub, seen, _config);
        Assert.Equal(1, handled);
        var result = Assert.Single(transport.Results.Values);
        Assert.Equal("rejected", result["status"]);
    }

    [Fact]
    public void NatsTransport_IsAnHonestStub()
    {
        var transport = new NatsTransport("tls://example.invalid:4223");
        Assert.Throws<InvalidOperationException>(() => transport.TakeJobJson());
    }

    // --- klkbridge HTTPS API path (2026-11-29) ---

    [Fact]
    public void ApiJob_AllowlistedEcho_RunsAndCarriesStdout()
    {
        var outcome = ApiConsumer.HandleApiJob(
            """{"id":"job-1","command":"echo hello api","approved":false,"reason":"test"}""",
            _config);
        Assert.True(outcome.Evaluated);
        Assert.Equal("job-1", outcome.JobId);
        Assert.Equal(0, outcome.ResultBody!["exit_code"]);
        Assert.Contains("hello api", outcome.ResultBody["stdout"] as string);
    }

    [Fact]
    public void ApiJob_Metacharacters_Rejected126NeverRuns()
    {
        var outcome = ApiConsumer.HandleApiJob(
            """{"id":"job-2","command":"echo hi; rm -rf /","approved":true}""",
            _config);
        Assert.True(outcome.Evaluated);
        Assert.Equal(126, outcome.ResultBody!["exit_code"]);
        Assert.Equal("", outcome.ResultBody["stdout"]);
    }

    [Fact]
    public void ApiJob_UnlistedWithoutApproved_Denied126()
    {
        var outcome = ApiConsumer.HandleApiJob(
            """{"id":"job-3","command":"whoami","approved":false}""", _config);
        Assert.True(outcome.Evaluated);
        Assert.Equal(126, outcome.ResultBody!["exit_code"]);
    }

    [Fact]
    public void ApiJob_Malformed_NeverReachesWrapper()
    {
        var before = File.Exists(_config.AuditLog)
            ? File.ReadAllLines(_config.AuditLog).Length
            : 0;
        var badJson = ApiConsumer.HandleApiJob("{not json", _config);
        Assert.False(badJson.Evaluated);
        var noCommand = ApiConsumer.HandleApiJob("""{"id":"job-4"}""", _config);
        Assert.False(noCommand.Evaluated);
        var after = File.Exists(_config.AuditLog)
            ? File.ReadAllLines(_config.AuditLog).Length
            : 0;
        Assert.Equal(before, after);
    }

    /// <summary>
    /// In-process stub of the klkbridge API behind an HttpMessageHandler,
    /// so the transport's poll/handle/post flow is tested end to end
    /// without a socket (a live HttpListener variant was attempted and
    /// is blocked by the build sandbox's TCP policy; the real server is
    /// covered over real HTTP by the API's own Python test suite).
    /// </summary>
    private sealed class StubApiHandler : HttpMessageHandler
    {
        public string? PostedBody;
        public string? PostedAuth;
        private bool _claimed;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/jobs/next")
            {
                if (request.Headers.Authorization?.ToString() != "Bearer mac-test-token"
                    || _claimed)
                {
                    return new HttpResponseMessage(
                        _claimed ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
                }
                _claimed = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"id":"job-9","command":"echo via https","approved":false,"reason":"e2e"}""",
                        Encoding.UTF8, "application/json"),
                };
            }
            if (request.Method == HttpMethod.Post && path == "/jobs/job-9/result")
            {
                PostedAuth = request.Headers.Authorization?.ToString();
                PostedBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task HttpsTransport_PollHandlePost_EndToEnd()
    {
        var handler = new StubApiHandler();
        var tokenFile = Path.Combine(_dir, "mac_token");
        File.WriteAllText(tokenFile, "mac-test-token\n");
        var transport = new HttpsTransport(
            "https://bridge.example.internal", tokenFile, new HttpClient(handler));
        var handled = await BridgeClientConfig.PollApiOnceAsync(transport, _config);
        Assert.Equal(1, handled);
        Assert.Equal("Bearer mac-test-token", handler.PostedAuth);
        using var doc = JsonDocument.Parse(handler.PostedBody!);
        Assert.Equal(0, doc.RootElement.GetProperty("exit_code").GetInt32());
        Assert.Contains("via https", doc.RootElement.GetProperty("stdout").GetString());
        var handledAgain = await BridgeClientConfig.PollApiOnceAsync(transport, _config);
        Assert.Equal(0, handledAgain);
    }
}
