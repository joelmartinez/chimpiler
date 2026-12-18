#!/usr/bin/env python3
"""klkbridge API: a tiny HTTPS job queue between an agent and a machine
running the chimpiler klk client.

Seven calls, two bearer tokens, one JSON store on the /data volume:

  POST /jobs            (agent token)  enqueue {command, approved, reason}
  GET  /jobs            (agent token)  list jobs, newest first;
                                       ?status=, ?limit=, ?offset=
  GET  /jobs/next       (mac token)    claim the oldest queued job
  POST /jobs/<id>/result (mac token)   post {exit_code, stdout, stderr}
  GET  /jobs/<id>       (agent token)  read a job's status and result
  POST /jobs/<id>/cancel (agent token) cancel a queued or claimed job
  GET  /status          (agent token)  mac presence + queue counts
  GET  /                (no auth)      health check for the deploy template

Every mac poll of /jobs/next stamps mac_last_seen in the store, so an
agent can tell whether the machine is awake before posting. Cancelling
a queued job retires it unclaimed; cancelling a claimed job marks it
cancel-requested and its posted result is discarded, ending cancelled.

Tokens are read from Swarm secret files (/run/secrets/agent_token and
/run/secrets/mac_token); KLK_SECRETS_DIR overrides the directory for
local runs and tests. The store is a single JSON file written atomically
under KLK_DATA_DIR (default /data). Standard library only.

Hardening (2026-11-29): quiet existence (generic 404 for bad tokens,
unknown routes and unknown jobs alike; health returns only {"ok": true}),
per-IP rate limiting, escalating per-IP auth-failure backoff, a 256 KB
request-body cap enforced from Content-Length before parsing, and
stderr request/AUTH_FAIL logging that never includes token values.
See README.md for the full hardening posture.
"""
import json
import os
import secrets as secrets_mod
import sys
import threading
import time
import uuid
from collections import deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

DATA_DIR = os.environ.get("KLK_DATA_DIR", "/data")
SECRETS_DIR = os.environ.get("KLK_SECRETS_DIR", "/run/secrets")
STORE_PATH = os.path.join(DATA_DIR, "jobs.json")
MAX_BODY = 262144

RATE_PER_MIN = int(os.environ.get("KLK_RATE_PER_MIN", "120"))
AUTH_FAIL_LIMIT = int(os.environ.get("KLK_AUTH_FAIL_LIMIT", "10"))
AUTH_FAIL_WINDOW = 300.0
AUTH_BACKOFF_BASE = float(os.environ.get("KLK_AUTH_BACKOFF_BASE_SECS", "30"))
AUTH_BACKOFF_CAP = 900.0

GENERIC_404 = {"error": "not found"}
OVERSIZED = object()


def log_line(text):
    print(text, file=sys.stderr, flush=True)


class Limiter:
    """Per-source-IP request allowance and auth-failure backoff."""

    def __init__(self):
        self.lock = threading.Lock()
        self.requests = {}   # ip -> deque of request timestamps (60s window)
        self.failures = {}   # ip -> deque of auth-failure timestamps
        self.blocked_until = {}  # ip -> monotonic deadline
        self.block_level = {}    # ip -> number of blocks so far

    def is_blocked(self, ip):
        with self.lock:
            return time.monotonic() < self.blocked_until.get(ip, 0.0)

    def allow_request(self, ip):
        now = time.monotonic()
        with self.lock:
            hits = self.requests.setdefault(ip, deque())
            while hits and now - hits[0] > 60.0:
                hits.popleft()
            if len(hits) >= RATE_PER_MIN:
                return False
            hits.append(now)
            return True

    def record_auth_failure(self, ip):
        """Record one auth failure; returns the running failure count.

        Reaching AUTH_FAIL_LIMIT failures inside the window blocks the
        IP for base * 2**level seconds (capped), escalating per block.
        """
        now = time.monotonic()
        with self.lock:
            fails = self.failures.setdefault(ip, deque())
            while fails and now - fails[0] > AUTH_FAIL_WINDOW:
                fails.popleft()
            fails.append(now)
            count = len(fails)
            if count >= AUTH_FAIL_LIMIT:
                level = self.block_level.get(ip, 0)
                duration = min(AUTH_BACKOFF_BASE * (2 ** level),
                               AUTH_BACKOFF_CAP)
                self.blocked_until[ip] = now + duration
                self.block_level[ip] = level + 1
                fails.clear()
            return count


LIMITER = Limiter()


def read_token(name):
    with open(os.path.join(SECRETS_DIR, name), "r", encoding="utf-8") as fh:
        return fh.read().strip()


class Store:
    def __init__(self, path):
        self.path = path
        self.lock = threading.Lock()
        self.jobs = []
        self.mac_last_seen = None
        if os.path.exists(path):
            with open(path, "r", encoding="utf-8") as fh:
                stored = json.load(fh)
            if isinstance(stored, list):
                # Legacy shape: the file was a bare list of jobs.
                self.jobs = stored
            else:
                self.jobs = stored.get("jobs", [])
                self.mac_last_seen = stored.get("mac_last_seen")

    def save(self):
        tmp = self.path + ".tmp"
        with open(tmp, "w", encoding="utf-8") as fh:
            json.dump({"jobs": self.jobs,
                       "mac_last_seen": self.mac_last_seen}, fh)
        os.replace(tmp, self.path)

    def touch_mac(self):
        with self.lock:
            self.mac_last_seen = int(time.time())
            self.save()

    def status(self):
        with self.lock:
            return {
                "mac_last_seen": self.mac_last_seen,
                "queued": sum(1 for j in self.jobs
                              if j["status"] == "queued"),
                "claimed": sum(1 for j in self.jobs
                               if j["status"] == "claimed"),
                "server_time": int(time.time()),
            }

    def cancel(self, job_id):
        """Cancel a job. Queued jobs retire at once and are never
        handed out; claimed jobs are marked cancel-requested and end
        cancelled when their result posts (see finish). Done and
        already-cancelled jobs are returned unchanged."""
        with self.lock:
            for job in self.jobs:
                if job["id"] == job_id:
                    if job["status"] == "queued":
                        job["status"] = "cancelled"
                        job["finished_at"] = int(time.time())
                        self.save()
                    elif job["status"] == "claimed":
                        job["cancel_requested"] = True
                        self.save()
                    return job
            return None

    def add(self, command, approved, reason):
        with self.lock:
            job = {
                "id": uuid.uuid4().hex,
                "command": command,
                "approved": bool(approved),
                "reason": reason or "",
                "status": "queued",
                "created_at": int(time.time()),
                "claimed_at": None,
                "finished_at": None,
                "result": None,
            }
            self.jobs.append(job)
            self.save()
            return job

    def claim_next(self):
        with self.lock:
            for job in self.jobs:
                if job["status"] == "queued":
                    job["status"] = "claimed"
                    job["claimed_at"] = int(time.time())
                    self.save()
                    return job
            return None

    def finish(self, job_id, result):
        with self.lock:
            for job in self.jobs:
                if job["id"] == job_id:
                    if job["status"] != "claimed":
                        return None, job["status"]
                    job["finished_at"] = int(time.time())
                    if job.get("cancel_requested"):
                        # The agent cancelled while the mac held the
                        # job: the posted result is discarded and the
                        # job ends cancelled, never done.
                        job["status"] = "cancelled"
                        job["result"] = None
                        job["result_discarded"] = True
                        self.save()
                        return job, "cancelled"
                    job["status"] = "done"
                    job["result"] = result
                    self.save()
                    return job, "done"
            return None, "missing"

    def get(self, job_id):
        with self.lock:
            for job in self.jobs:
                if job["id"] == job_id:
                    return dict(job)
            return None

    def list_jobs(self, status=None, limit=50, offset=0):
        """Jobs newest first, optionally filtered to one status.

        Returns (page, total) where total counts every job matching
        the filter, so a caller can page through the full history.
        """
        with self.lock:
            jobs = [dict(j) for j in reversed(self.jobs)
                    if status is None or j["status"] == status]
            return jobs[offset:offset + limit], len(jobs)


STORE = None
TOKENS = {}


def public(job):
    view = {k: job[k] for k in ("id", "command", "approved", "reason",
                                "status", "created_at", "claimed_at",
                                "finished_at", "result")}
    view["cancel_requested"] = bool(job.get("cancel_requested"))
    view["result_discarded"] = bool(job.get("result_discarded"))
    return view


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def _ip(self):
        return self.client_address[0]

    def _send(self, code, obj=None):
        body = b"" if obj is None else json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if body:
            self.wfile.write(body)
        path = self.path.split("?", 1)[0]
        log_line(f"{self.command} {path} {code} {self._ip()}")

    def _preflight(self):
        """Block and rate-limit gate run before any routing.

        Returns True when the request may proceed; otherwise the
        rejection response has already been sent.
        """
        if LIMITER.is_blocked(self._ip()):
            self._send(404, GENERIC_404)
            return False
        if not LIMITER.allow_request(self._ip()):
            self._send(429, {"error": "rate limited"})
            return False
        return True

    def _auth(self, role):
        header = self.headers.get("Authorization", "")
        token = header[7:] if header.startswith("Bearer ") else ""
        if token and secrets_mod.compare_digest(token, TOKENS[role]):
            return True
        count = LIMITER.record_auth_failure(self._ip())
        log_line(f"AUTH_FAIL ip={self._ip()} failures={count}")
        return False

    def _body(self):
        """Parse the JSON body; oversized bodies are refused with 413
        from Content-Length before any bytes are parsed."""
        length = int(self.headers.get("Content-Length") or 0)
        if length > MAX_BODY:
            self.close_connection = True
            self._send(413, {"error": "body too large"})
            return OVERSIZED
        raw = self.rfile.read(length) if length else b"{}"
        try:
            return json.loads(raw)
        except ValueError:
            return None

    def do_GET(self):
        if not self._preflight():
            return
        if self.path == "/":
            return self._send(200, {"ok": True})
        if self.path.split("?", 1)[0] == "/jobs":
            if not self._auth("agent"):
                return self._send(404, GENERIC_404)
            query = parse_qs(urlparse(self.path).query)

            def _int_param(name, default):
                try:
                    return int(query[name][0])
                except (KeyError, IndexError, ValueError):
                    return default

            limit = min(max(_int_param("limit", 50), 1), 500)
            offset = max(_int_param("offset", 0), 0)
            status_filter = query.get("status", [None])[0] or None
            page, total = STORE.list_jobs(status=status_filter,
                                          limit=limit, offset=offset)
            return self._send(200, {"jobs": [public(j) for j in page],
                                    "total": total, "limit": limit,
                                    "offset": offset})
        if self.path == "/jobs/next":
            if not self._auth("mac"):
                return self._send(404, GENERIC_404)
            STORE.touch_mac()
            job = STORE.claim_next()
            if job is None:
                return self._send(204)
            return self._send(200, public(job))
        if self.path == "/status":
            if not self._auth("agent"):
                return self._send(404, GENERIC_404)
            return self._send(200, STORE.status())
        if self.path.startswith("/jobs/"):
            if not self._auth("agent"):
                return self._send(404, GENERIC_404)
            job = STORE.get(self.path[len("/jobs/"):])
            if job is None:
                return self._send(404, GENERIC_404)
            return self._send(200, public(job))
        return self._send(404, GENERIC_404)

    def do_POST(self):
        if not self._preflight():
            return
        if self.path == "/jobs":
            if not self._auth("agent"):
                return self._send(404, GENERIC_404)
            data = self._body()
            if data is OVERSIZED:
                return
            if not data or not isinstance(data.get("command"), str) \
                    or not data["command"].strip():
                return self._send(400, {"error": "command is required"})
            job = STORE.add(data["command"], data.get("approved", False),
                            data.get("reason", ""))
            return self._send(201, public(job))
        if self.path.startswith("/jobs/") and self.path.endswith("/result"):
            if not self._auth("mac"):
                return self._send(404, GENERIC_404)
            job_id = self.path[len("/jobs/"):-len("/result")]
            data = self._body()
            if data is OVERSIZED:
                return
            if data is None or not isinstance(data.get("exit_code"), int):
                return self._send(400, {"error": "exit_code is required"})
            result = {
                "exit_code": data["exit_code"],
                "stdout": str(data.get("stdout", ""))[:65536],
                "stderr": str(data.get("stderr", ""))[:65536],
            }
            job, state = STORE.finish(job_id, result)
            if state == "missing":
                return self._send(404, GENERIC_404)
            if job is None:
                return self._send(409, {"error": f"job is {state}"})
            return self._send(200, public(job))
        if self.path.startswith("/jobs/") and self.path.endswith("/cancel"):
            if not self._auth("agent"):
                return self._send(404, GENERIC_404)
            job_id = self.path[len("/jobs/"):-len("/cancel")]
            job = STORE.cancel(job_id)
            if job is None:
                return self._send(404, GENERIC_404)
            return self._send(200, public(job))
        return self._send(404, GENERIC_404)


def main():
    global STORE
    os.makedirs(DATA_DIR, exist_ok=True)
    TOKENS["agent"] = read_token("agent_token")
    TOKENS["mac"] = read_token("mac_token")
    STORE = Store(STORE_PATH)
    port = int(os.environ.get("KLK_PORT", "8080"))
    ThreadingHTTPServer(("0.0.0.0", port), Handler).serve_forever()


if __name__ == "__main__":
    main()
