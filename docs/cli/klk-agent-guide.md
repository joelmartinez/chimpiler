# KLK — agent guide

KLK is how an agent runs commands on the owner's own machine (the
first deployment is the owner's Mac) without a shell and without
standing access. The agent posts a job to the klkbridge HTTPS API;
the client on the owner's machine polls for jobs, decides whether
each command may run under the trust model below, runs it directly
(no shell, ever), and posts the result back. If you are an agent
working with KLK, this page is your operating instructions. The
full design is in `docs/cli/klk.md`.

## The trust model (enforced on the owner's machine, not by you)

Every command string you post is judged by the wrapper core on the
owner's machine, in this order:

1. **Metacharacters reject outright.** A command containing a pipe,
   semicolon, `$`, backticks, redirects, chaining, or a newline is
   refused before anything else is considered, quoted or not. One
   command = one program and its arguments.
2. **Blocked programs never run on the allowlist's say-so.** Shells,
   interpreters, privilege tools, and tools that run other programs
   (the list includes `ssh`, `curl`, `git`, the editors, and more)
   are refused even with an approval claim — **unless** the owner's
   own config names the program under `approved_programs`, in which
   case it may run on an approved job only. The owner decides that
   list; you cannot widen it, and a program the config does not
   name stays blocked in every case.
3. **The allowlist runs without approval.** The owner's config
   allowlists a small set of harmless commands (by default `echo`,
   `pwd`, `hostname`, `whoami`, `date`). Anything else needs the
   approval claim.
4. **The approval claim is the job's `approved` flag.** It asserts
   the owner approved *that exact command*. The machine cannot
   verify the claim — the audit log is the check (below). A false
   claim is a firing offence, not a shortcut.

## The standing approval rule

**Show the owner the exact command and get their go first, every
time.** No exceptions for commands that "look harmless", no
bundling several approvals into one vague assent, and no reusing a
past approval for a new command. Post the job only after the owner
has seen the command string exactly as it will run and said go.
This applies to ordinary jobs and to ops jobs alike.

Two things run without a per-command approval, because the owner
has already approved them standing: allowlisted commands, and
checking presence (`GET /status`) before you post.

## Posting a job and reading its result

You hold the **agent token** (a bearer token; the owner's machine
holds a different one — never ask for it, never send yours anywhere
but the `Authorization` header, never put a token in a URL or a
log).

```bash
# Enqueue a job. approved is the owner's approval claim for this
# exact command; reason says what the command is for.
curl -s -X POST https://bridge.example.internal/jobs \
  -H "Authorization: Bearer $KLK_AGENT_TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"command": "/opt/homebrew/bin/az group list -o table",
       "approved": true,
       "reason": "list the TrialPilot resource groups"}'

# Read the job back: status, then the result when it is done.
curl -s https://bridge.example.internal/jobs/<id> \
  -H "Authorization: Bearer $KLK_AGENT_TOKEN"

# List recent jobs, newest first (history, dashboards, audits).
curl -s "https://bridge.example.internal/jobs?limit=20" \
  -H "Authorization: Bearer $KLK_AGENT_TOKEN"
```

| Call | Meaning |
| --- | --- |
| `POST /jobs` | enqueue `{command, approved, reason}`; answers 201 with the job |
| `GET /jobs` | list jobs newest first, each in the same shape as `GET /jobs/<id>`; `?status=` filters to one status, `?limit=` (default 50, max 500) and `?offset=` page through history; the answer carries `total` for the filter |
| `GET /jobs/<id>` | the job's status and, when done, its `{exit_code, stdout, stderr}` |
| `POST /jobs/<id>/cancel` | retract a job you posted (below) |
| `GET /status` | the machine's last-seen time and the queued/claimed counts |
| `GET /` | open health check; returns only `{"ok": true}` |

Results are capped (64 KB of output by default) and the wrapper's
verdict travels with them: a refused command comes back with exit
126 and the reason (metacharacters, blocked program, denied without
approval). Read the reason before retrying — a refusal is the trust
model working, and reposting the same string will not change it.

**Presence first.** `GET /status` tells you when the machine last
polled. A job posted while the machine is off or asleep simply
waits in the queue and drains when it wakes — that is normal, not
a failure. Check presence before concluding a job is stuck.

**Cancellation.** `POST /jobs/<id>/cancel` retracts a job: a queued
job is never handed out; a claimed job is marked cancel-requested
and its result is discarded when it posts. Cancel when the owner
changes their mind or a job was posted in error.

## Writing commands that run

- **Absolute paths for anything outside the system set.** The
  daemon's PATH is short (`/usr/bin:/bin:/usr/sbin:/sbin`).
  Homebrew programs in particular fail by bare name — an empty
  result with exit 1 usually means "not found on that PATH", not a
  real failure. Write `/opt/homebrew/bin/az`, not `az`.
- **Jobs run with the account's HOME set**, plus a scrubbed
  environment (no other variables are promised). Do not rely on
  environment variables, shell aliases, or a working directory
  beyond the wrapper config's `workdir`.
- **Timeouts: 30 seconds by default, 300 seconds at the most.**
  A job that runs longer is killed. Long work starts *detached*
  and is checked on later: on macOS, `launchctl submit` with a
  label, then poll for its output file or the artifact it produces
  with short jobs. Never post a job you expect to run for minutes
  and wait on it.
- **One program per job.** If a task needs three commands, it is
  three jobs, each approved on its own exact string.

## Ops jobs: the fixed menu

Some work is privileged by nature (installing a root-owned file,
reloading sshd, refreshing a registry login). Those are **ops
jobs**: the job string is `ops <operation> [args...]` and names a
compiled-in operation from a fixed menu — never a command. The
menu, arguments, and step templates are in `docs/cli/klk.md`
(`chimpiler ops list` prints them). Rules:

- An ops job runs **only** with the owner's approval of the named
  operation (the job's `approved` flag). There is no allowlist path.
- The approval conversation is about the operation by name and its
  exact arguments — for `install-file`, that includes the SHA-256
  of the exact bytes to be installed; the runner refuses a mismatch
  and installs nothing.
- An unapproved or unknown ops job is denied with exit 126 and
  nothing runs.

## The audit log is the record

Every attempt on the owner's machine — run, denied, or rejected —
appends one JSON record to the wrapper's audit log
(`~/.klk/audit.jsonl`). When the owner asks "what ran on my
machine?", that log, not your recollection, is the answer. Never
ask the owner to delete or edit it.

## Setup and updates (owner-run, on the machine)

Installing or repairing the client is one command, run by the
owner on the machine itself — agents never run setup remotely:

```bash
dotnet tool install --global Chimpiler   # or: dotnet tool update --global Chimpiler
chimpiler klk setup https://bridge.example.internal
```

`klk setup` writes the configs in `~/.klk` (preserving owner edits
on re-runs), takes the client token once at a hidden prompt into
its token file, registers the daemon as a per-user service
(launchd / systemd user unit / Task Scheduler logon task), and
verifies the daemon is up before reporting success. After a tool
update, re-running `chimpiler klk setup` is the repair path.
`chimpiler klk setup --remove` unregisters the service;
`--purge-configs` additionally deletes `~/.klk`. If a job fails
because the daemon is down, tell the owner to run setup — do not
try to start the daemon through a job; that is exactly the access
the bridge does not give you.
