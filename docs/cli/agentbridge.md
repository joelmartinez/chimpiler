# `chimpiler agentbridge` — AgentBridge client

The client for AgentBridge. It runs on the owner's machine (the
first deployment is a Mac). It takes signed jobs from a job queue,
verifies each one (Ed25519 signature against a
pinned publisher public key, expiry, one-time nonce), hands the
command to the wrapper core, and posts the result back.

Safety rules, enforced on the Mac, identical to the tested Python
reference implementation:

- No shell, ever. A command containing a shell metacharacter (pipe,
  semicolon, `$`, backticks, redirects, chaining, newline, and the
  rest) is rejected outright, quoted or not.
- An allowlist decides what runs without approval. Shells,
  interpreters, privilege tools, and tools that run other programs
  can never be allowlisted, and are refused even with an approval
  claim. There is no sudo.
- A command not on the allowlist runs only when the signed job
  carries the publisher's claim that the owner approved that exact
  command in chat. The Mac cannot verify that claim; every attempt
  (run, denied, rejected) appends one JSON record to the audit log,
  which is the check.
- A verified job is recorded in the one-time seen store BEFORE it
  runs, so a redelivered job can never run twice.

## Commands

```bash
# Evaluate one command through the wrapper core, locally
chimpiler agentbridge check --config wrapper.json "echo hello"
chimpiler agentbridge check --config wrapper.json --approved "some-tool --flag"

# Drain the job spool once (verify, run, post results)
chimpiler agentbridge run-once --config bridge.json

# Poll continuously; this is what launchd runs on the Mac
chimpiler agentbridge daemon --config bridge.json
```

## Config files

Wrapper config (`check --config`): the allowlist format from the
bridge design — `allowlist` entries (`program`, `mode` of
`any|none|exact|constrained`, plus per-entry argument rules),
`workdir`, `audit_log`, and optional `timeout_secs` /
`output_cap_bytes`.

Bridge client config (`run-once` / `daemon --config`):

```json
{
  "spool_dir": "/Users/bridge/.agentbridge/spool",
  "public_key_hex": "<publisher Ed25519 public key, hex>",
  "wrapper_config": "/Users/bridge/.agentbridge/wrapper.json",
  "seen_store": "/Users/bridge/.agentbridge/seen.jsonl"
}
```

Queue credentials are files the bridge user alone can read; they are
never values in these configs.

## Status

The file-spool and in-memory transports work and are tested. The
NATS (VPS queue) transport is an explicit stub that raises until the
server queue is provisioned and the client is wired in. Installing
this on a Mac is a separate, owner-approved step.
