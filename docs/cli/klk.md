# `chimpiler klk` — KLK client (klkbridge)

The client for KLK, served by the klkbridge job queue. It runs on the owner's machine (the
first deployment is a Mac). It polls the klkbridge HTTPS API for jobs,
hands each command to the wrapper core, and posts the result back.

Safety rules, enforced on the Mac, identical to the tested Python
reference implementation:

- No shell, ever. A command containing a shell metacharacter (pipe,
  semicolon, `$`, backticks, redirects, chaining, newline, and the
  rest) is rejected outright, quoted or not.
- An allowlist decides what runs without approval. Shells,
  interpreters, privilege tools, and tools that run other programs
  can never be allowlisted, and are refused even with an approval
  claim. There is no sudo. One exception, at the owner's direction:
  the owner's config may name blocked programs under
  `approved_programs` — any of them — which lets jobs carrying the
  owner's approval claim run the named ones (the allowlist still
  cannot name them, and unapproved jobs are still refused).
- A command not on the allowlist runs only when the job carries the
  claim that the owner approved that exact command in chat. The Mac
  cannot verify that claim; every attempt (run, denied, rejected)
  appends one JSON record to the audit log, which is the check.

## Transport: the klkbridge HTTPS API

The real transport is a simple HTTPS web API (Joel's direction,
2026-11-29 — this superseded the earlier signed-job/NATS queue
design). Seven calls:

| Call | Auth | Meaning |
| --- | --- | --- |
| `POST /jobs` | agent bearer token | enqueue `{command, approved, reason}` |
| `GET /jobs` | agent bearer token | list jobs, newest first; `?status=`, `?limit=`, `?offset=` |
| `GET /jobs/next` | Mac bearer token | claim the oldest queued job (200 with the job, 204 when empty) |
| `POST /jobs/<id>/result` | Mac bearer token | post `{exit_code, stdout, stderr}` |
| `GET /jobs/<id>` | agent bearer token | read a job's status and result |
| `POST /jobs/<id>/cancel` | agent bearer token | cancel a queued or claimed job |
| `GET /status` | agent bearer token | Mac presence and queue counts |

Plus an open health check, `GET /`, which returns only `{"ok": true}`
— presence and queue state are never visible without the agent
token, and the Mac token cannot read them either.

Every Mac poll of `GET /jobs/next` stamps `mac_last_seen` in the
service's store. `GET /status` returns it with the queued and claimed
counts and the server's own time, so an agent can tell whether the
machine is awake — and how stale the last sighting is — before
posting a job. A job posted while the machine is off simply waits in
the queue.

Cancellation is the agent's retract for a posted job. Cancelling a
**queued** job retires it on the spot: it is never handed out.
Cancelling a **claimed** job cannot stop a command the Mac may
already be running; the job is marked cancel-requested, and when its
result posts the result is discarded and the job ends `cancelled`
with `result_discarded` set, so the record says plainly that the
output was thrown away. Cancelling a done or already-cancelled job
changes nothing and reports the job's current status. Either way the
call answers 200 with the job; an unknown id gets the same generic
404 as everything else unauthenticated or unknown.

Tokens travel only in the
`Authorization` header — never in URLs, never in logs. The Mac client
reads its token from a token **file** at each use; the token value is
never a config value.

The daemon polls `GET /jobs/next` at the configured interval
(default 5 s), handles one claimed job per poll (claiming is
server-side), and posts the result. `run-once` polls until the queue
reports empty, bounded by a few empty polls. A non-200/204 poll status
is treated as "no job this cycle" and logged as a bare HTTP status.

The older signed-job format (Ed25519 signature against a pinned
publisher public key, expiry, one-time nonce, seen store) remains in
place for the local file-spool transport below; API jobs are not
signed — the bearer token and the Mac-side wrapper are the controls.

## Commands

```bash
# Evaluate one command through the wrapper core, locally
chimpiler klk check --config wrapper.json "echo hello"
chimpiler klk check --config wrapper.json --approved "some-tool --flag"

# Drain the job queue once (run, post results)
chimpiler klk run-once --config bridge.json

# Poll continuously; this is what the OS service runs
chimpiler klk daemon --config bridge.json

# One-command setup (after installing the tool): configs, token, service
chimpiler klk setup https://bridge.example.internal

# Remove the service registration (configs kept unless --purge-configs)
chimpiler klk setup --remove
chimpiler klk setup --remove --purge-configs
```

## Config files

Wrapper config (`check --config`): the allowlist format from the
bridge design — `allowlist` entries (`program`, `mode` of
`any|none|exact|constrained`, plus per-entry argument rules),
`workdir`, `audit_log`, and optional `timeout_secs` /
`output_cap_bytes`. An optional `approved_programs` array may name
any blocked programs the owner wants open to approved jobs (see
the exception above). Jobs also run with
the account's home directory in their environment, which tools
such as brew and git expect.

Bridge client config (`run-once` / `daemon --config`) — API shape:

```json
{
  "api_endpoint": "https://bridge.example.internal",
  "mac_token_file": "/Users/bridge/.klk/mac_token",
  "poll_interval_secs": 5,
  "wrapper_config": "/Users/bridge/.klk/wrapper.json"
}
```

`poll_interval_secs` is optional (default 5). The config is chosen by
which fields are present: api fields select the HTTPS transport.

Local test shape — the file spool, which stands in for the queue in
local testing with signed jobs:

```json
{
  "spool_dir": "/Users/bridge/.klk/spool",
  "public_key_hex": "<publisher Ed25519 public key, hex>",
  "wrapper_config": "/Users/bridge/.klk/wrapper.json",
  "seen_store": "/Users/bridge/.klk/seen.jsonl"
}
```

Queue credentials are files the bridge user alone can read; they are
never values in these configs.

## Setup: `chimpiler klk setup`

Installing the tool is the only manual step left. Everything Joel
originally did by hand on 2026-12-01 — creating `~/.klk`, writing
both configs, placing the client token, hand-writing the launchd
plist and loading it — is now one command, run by the owner on the
machine being set up:

```bash
dotnet tool install --global Chimpiler
chimpiler klk setup https://bridge.example.internal
```

Setup resolves the installed tool's own path, then:

1. Creates the config directory (`~/.klk` on macOS and Linux,
   `%USERPROFILE%\.klk` on Windows) and writes `bridge.json` and
   `wrapper.json` from the templates above. The wrapper template
   carries the standing default allowlist (`echo` any, `pwd` none,
   `hostname` none, `whoami` none, `date` any).
2. Takes the client token once at a hidden (no-echo) prompt and
   writes it to the token file with owner-only permissions (mode
   0600 on Unix; on Windows the file sits in the owner's profile
   directory, whose default ACL restricts it to the owner). The
   token is never echoed, logged, or placed in a config value. An
   existing token file is kept untouched.
3. Loads both written configs through the daemon's own parsers, so
   a setup that would not run fails here, not at first poll.
4. Registers the daemon as a per-user service and starts it:
   - **macOS** — a launchd agent at
     `~/Library/LaunchAgents/net.codecube.klkbridge.plist`
     (RunAtLoad + KeepAlive, logs to `~/.klk/daemon.log` /
     `daemon.err.log`), loaded with `launchctl bootstrap` after a
     `bootout` of any previous load, so re-runs are clean.
   - **Linux** — a systemd user unit at
     `~/.config/systemd/user/klkbridge.service` (`Restart=always`),
     `systemctl --user daemon-reload` and `enable --now`. If
     loginctl linger is off, setup says so in its output: the
     daemon then stops at the last logout until an administrator
     enables linger. Setup never uses sudo.
   - **Windows** — a Task Scheduler logon task ("KLK Bridge
     Client") under the owner's account, no admin rights: generated
     task XML registered with `schtasks /create /xml`, hidden in
     the Task Scheduler UI, restarting on failure. One divergence
     the platform forces: the daemon is a console process, and a
     logon task in the owner's session shows its console window;
     its output is on the console rather than in `daemon.log`.
5. Verifies the daemon is actually up (the launchd job's state,
   the systemd unit's active state, or the scheduled task plus the
   daemon process on Windows) and reports in plain language. If it
   is not up, setup fails loudly with what was checked and where
   the daemon logs are.

**Re-running setup is the repair path**, including after
`dotnet tool update --global Chimpiler`. The merge rule is one rule
for both config files: values already in the owner's file win; the
template only fills in keys that are missing — so an edited
allowlist, `approved_programs`, timeouts, and poll interval all
survive a re-run. Two structural pointers in `bridge.json`
(`mac_token_file`, `wrapper_config`) always point at the files in
the config directory, and `api_endpoint` is replaced only when
setup is given an endpoint explicitly. A config file that does not
parse is backed up to `<name>.bak` and replaced with a fresh
template, never silently destroyed.

**Removal** is `chimpiler klk setup --remove`: it stops and
unregisters the service and deletes the generated service
artifact. The configs are kept; adding `--purge-configs` deletes
the config directory too, after a confirmation prompt (skippable
with `--yes`).

## `chimpiler ops` — the ops runner (fixed menu)

Server operations that used to need the owner at a terminal are a
fixed menu of named, compiled-in operations instead. A job string
carries only an operation name plus constrained arguments — never a
command — so approval in chat is approval of a named operation, and
`ssh` stays a blocked program in the wrapper core above.

Menu v1:

| Operation | Arguments | What runs |
| --- | --- | --- |
| `install-file` | staged file name, destination directory, SHA-256 | One fixed `install` step, and only after the staged file's bytes hash to the approved SHA-256 — a mismatch installs nothing |
| `sshd-test-and-reload` | none | `sshd -t`, then a reload only if the test passes |
| `ghcr-login` | none | The root-owned login script at a fixed path, which refreshes the server's GHCR login from its token file |

Install destinations are limited to `/usr/local/sbin`,
`/etc/ssh/sshd_config.d`, and `/etc/codecube-sites`; the staged file
name must be a plain file name (no paths, no traversal). Steps run
directly with no shell, in order, stopping at the first failure, and
each operation reports its steps and outcome back as its result.

```bash
chimpiler ops list
chimpiler ops plan install-file codecube-sites-root /usr/local/sbin <sha256-hex>
chimpiler ops run sshd-test-and-reload
```

`plan` validates and prints the fixed steps without executing.
`run` executes on the host it is invoked on; install-file reads
staged files from `~/klk-staging` unless `--staging-dir` says
otherwise.

Queued jobs reach the same runner: a job whose command string is
`ops <operation> [args...]` is routed by both bridge handlers (the
HTTPS API handler and the signed-spool consumer) to the ops runner
instead of the wrapper core. Ops jobs are privileged, so they run
only when the job carries the owner's approval of the named
operation (the job's `approved` flag); an unapproved ops job is
denied with exit 126 and nothing runs. There is no allowlist path
for ops. The bridge client config may name the staging directory
with `ops_staging_dir`; it defaults to `~/klk-staging`.

## Status

The HTTPS API transport and the file-spool/in-memory transports work
and are tested. The NATS transport class remains in the code as a
stub that raises: the NATS design was superseded by Joel's
2026-11-29 simple-HTTPS-API direction, and the stub is retained only
as a historical placeholder. On-machine installation is
`chimpiler klk setup` (see Setup above), an owner-run command;
agents working through the bridge follow
`docs/cli/klk-agent-guide.md`.
