# klkbridge

The companion service for `chimpiler klk`. The klk client on a machine
polls this service for jobs; an agent posts jobs and reads back results.
It is a plain HTTPS job queue: seven calls, two bearer tokens, one JSON
store on a data volume. No custom protocol.

## The calls

| Call | Token | What it does |
| --- | --- | --- |
| `POST /jobs` | agent | Enqueue a job: `{command, approved, reason}` |
| `GET /jobs` | agent | List jobs, newest first; `?status=`, `?limit=`, `?offset=` |
| `GET /jobs/next` | mac | Claim the oldest queued job |
| `POST /jobs/<id>/result` | mac | Post the result: `{exit_code, stdout, stderr}` |
| `GET /jobs/<id>` | agent | Read a job's status and result |
| `POST /jobs/<id>/cancel` | agent | Cancel a queued or claimed job |
| `GET /status` | agent | Mac presence (`mac_last_seen`) and queue counts |
| `GET /` | none | Health check; returns only `{"ok": true}` |

Listing: `GET /jobs` returns `{"jobs": [...], "total", "limit",
"offset"}` with each job in the same public shape as `GET /jobs/<id>`,
newest first. `status` filters to one status (`queued`, `claimed`,
`done`, `cancelled`); `limit` defaults to 50 (max 500) and `offset`
pages through the filtered history, with `total` counting every
match. It is agent-token only, like the other reads: the mac token
gets the same generic 404 as a bad token or an unknown route.

Presence: every mac poll stamps `mac_last_seen` in the store, and
`GET /status` returns it with the queued/claimed counts and the
server time, so an agent can tell whether the machine is awake
before posting. Cancellation: a cancelled queued job is never handed
out; a cancelled claimed job is marked cancel-requested, its posted
result is discarded, and it ends `cancelled` with `result_discarded`
set. Cancelling a done or already-cancelled job reports it unchanged.

The client-side contract (allowlist, approval for anything not on it,
logging of every run) lives in the klk client, not here. This service
moves jobs and results; it does not decide what may run.

## Running it

The service is a single standard-library Python file (`app.py`) with a
Dockerfile that runs it as uid 101 on port 8080:

```bash
docker build -t klkbridge services/klkbridge
```

Configuration is by environment and files:

- Tokens are read from secret files `agent_token` and `mac_token` in
  `/run/secrets` (override the directory with `KLK_SECRETS_DIR`). Each
  file holds one token; tokens travel only in the `Authorization`
  header, never in URLs, and are never logged.
- Job state is one JSON file written atomically under `KLK_DATA_DIR`
  (default `/data`). Give it a persistent volume or jobs vanish on
  restart.
- `KLK_PORT` sets the listen port (default 8080).

## Hardening posture

The service assumes it will be probed and answers accordingly. All of
this is enforced in `app.py` itself, so the posture holds wherever it
runs.

- **Quiet existence.** A bad or missing token on any authenticated call
  returns a generic `404 {"error": "not found"}` — the same body as an
  unknown route or an unknown job id. Nothing distinguishes "wrong
  token" from "nothing here". The health check names nothing.
- **Rate limit.** Per source IP, sliding 60-second window; over the
  limit returns `429`. `KLK_RATE_PER_MIN`, default 120. Legitimate
  traffic sits far inside this: the client polls every few seconds.
- **Auth-failure backoff.** Failures are counted per IP in a 5-minute
  window; at the limit (`KLK_AUTH_FAIL_LIMIT`, default 10) the IP is
  blocked and every request from it, even with a valid token, returns
  the generic 404. The block lasts `KLK_AUTH_BACKOFF_BASE_SECS`
  (default 30 s) × 2^(prior blocks), capped at 15 minutes.
- **Body cap.** Requests with a `Content-Length` over 256 KB are
  rejected `413` before the body is read or parsed.

Logs go to stderr: one line per request (method, path without query,
status, client IP) plus an `AUTH_FAIL` line per authentication failure
with the running count, so a probing spike is visible at a glance.

## Tests

```bash
python3 test_api.py
```

Runs the service on a local port with throwaway tokens and exercises
the calls, the auth separation, and the limits above.
