#!/usr/bin/env python3
"""End-to-end test of the klkbridge API against live local servers.

Main instance: the job flow plus quiet-existence behaviour (generic
404 everywhere, minimal health body), mac presence (/status), and
cancellation (queued, claimed, and done jobs). Second and third
instances run with low hardening limits to prove the auth-failure
backoff, the per-IP rate limit, and the oversized-body rejection. A
fourth instance starts from a legacy bare-list store file to prove
the current store shape still loads it.
"""
import json
import os
import subprocess
import sys
import tempfile
import time
import urllib.request
import urllib.error

ROOT = os.path.dirname(os.path.abspath(__file__))
PORT = 18099
BASE = f"http://127.0.0.1:{PORT}"
PORT2 = 18100
BASE2 = f"http://127.0.0.1:{PORT2}"
PORT3 = 18101
BASE3 = f"http://127.0.0.1:{PORT3}"
PORT4 = 18102
BASE4 = f"http://127.0.0.1:{PORT4}"


def call(method, path, token=None, body=None, base=BASE):
    req = urllib.request.Request(base + path, method=method)
    if token:
        req.add_header("Authorization", f"Bearer {token}")
    data = None
    if body is not None:
        data = json.dumps(body).encode()
        req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, data=data, timeout=5) as resp:
            raw = resp.read()
            return resp.status, json.loads(raw) if raw else None
    except urllib.error.HTTPError as err:
        raw = err.read()
        try:
            return err.code, json.loads(raw) if raw else None
        except ValueError:
            return err.code, None


def call_raw(method, path, token, raw_body, base=BASE):
    req = urllib.request.Request(base + path, method=method)
    if token:
        req.add_header("Authorization", f"Bearer {token}")
    req.add_header("Content-Type", "application/json")
    req.add_header("Content-Length", str(len(raw_body)))
    try:
        with urllib.request.urlopen(req, data=raw_body, timeout=5) as resp:
            resp.read()
            return resp.status
    except urllib.error.HTTPError as err:
        err.read()
        return err.code


def start_server(tmp, port, extra_env, seed_store=None):
    secrets_dir = os.path.join(tmp, f"secrets{port}")
    data_dir = os.path.join(tmp, f"data{port}")
    os.makedirs(secrets_dir)
    os.makedirs(data_dir)
    with open(os.path.join(secrets_dir, "agent_token"), "w") as fh:
        fh.write("agent-test-token\n")
    with open(os.path.join(secrets_dir, "mac_token"), "w") as fh:
        fh.write("mac-test-token\n")
    if seed_store is not None:
        with open(os.path.join(data_dir, "jobs.json"), "w") as fh:
            json.dump(seed_store, fh)
    env = dict(os.environ, KLK_SECRETS_DIR=secrets_dir,
               KLK_DATA_DIR=data_dir, KLK_PORT=str(port), **extra_env)
    proc = subprocess.Popen([sys.executable, os.path.join(ROOT, "app.py")],
                            env=env, stdout=subprocess.DEVNULL,
                            stderr=subprocess.DEVNULL)
    base = f"http://127.0.0.1:{port}"
    for _ in range(50):
        try:
            status, _ = call("GET", "/", base=base)
            if status == 200:
                break
        except Exception:
            time.sleep(0.1)
    return proc, data_dir


def main():
    failures = []

    def check(name, cond):
        print(("PASS " if cond else "FAIL ") + name)
        if not cond:
            failures.append(name)

    with tempfile.TemporaryDirectory() as tmp:
        proc, data_dir = start_server(tmp, PORT, {})
        try:
            status, body = call("GET", "/")
            check("health is open", status == 200 and body["ok"])
            check("health leaks no service name",
                  body == {"ok": True})
            status, _ = call("POST", "/jobs", body={"command": "echo hi"})
            check("post without token is generic 404", status == 404)
            status, _ = call("POST", "/jobs", token="mac-test-token",
                             body={"command": "echo hi"})
            check("mac token cannot post jobs (404)", status == 404)
            status, _ = call("GET", "/no-such-route",
                             token="agent-test-token")
            check("unknown route is generic 404", status == 404)
            status, job = call("POST", "/jobs", token="agent-test-token",
                               body={"command": "echo hi", "approved": False})
            check("agent posts a job", status == 201 and job["status"] == "queued")
            job_id = job["id"]
            status, _ = call("GET", "/jobs/next", token="agent-test-token")
            check("agent token cannot claim (404)", status == 404)
            status, claimed = call("GET", "/jobs/next", token="mac-test-token")
            check("mac claims the job", status == 200 and claimed["id"] == job_id
                  and claimed["status"] == "claimed")
            status, _ = call("GET", "/jobs/next", token="mac-test-token")
            check("second claim is 204 (no queued jobs)", status == 204)
            status, _ = call("POST", f"/jobs/{job_id}/result",
                             token="agent-test-token",
                             body={"exit_code": 0, "stdout": "hi\n"})
            check("agent token cannot post results (404)", status == 404)
            status, done = call("POST", f"/jobs/{job_id}/result",
                                token="mac-test-token",
                                body={"exit_code": 0, "stdout": "hi\n",
                                      "stderr": ""})
            check("mac posts the result", status == 200
                  and done["status"] == "done"
                  and done["result"]["stdout"] == "hi\n")
            status, _ = call("POST", f"/jobs/{job_id}/result",
                             token="mac-test-token", body={"exit_code": 0})
            check("double result is 409", status == 409)
            status, fetched = call("GET", f"/jobs/{job_id}",
                                   token="agent-test-token")
            check("agent reads the finished job", status == 200
                  and fetched["result"]["exit_code"] == 0)
            status, _ = call("GET", "/jobs/nope", token="agent-test-token")
            check("unknown job is 404", status == 404)
            with open(os.path.join(data_dir, "jobs.json")) as fh:
                stored = json.load(fh)
            check("store persisted one done job", len(stored["jobs"]) == 1
                  and stored["jobs"][0]["status"] == "done")

            # --- Presence: /status is agent-only; mac polls stamp it ---
            status, st = call("GET", "/status", token="agent-test-token")
            check("agent reads status", status == 200
                  and isinstance(st["mac_last_seen"], int)
                  and st["queued"] == 0 and st["claimed"] == 0
                  and st["server_time"] >= st["mac_last_seen"])
            status, _ = call("GET", "/status", token="mac-test-token")
            check("mac token cannot read status (404)", status == 404)
            status, _ = call("GET", "/status")
            check("anonymous status is generic 404", status == 404)
            status, job_a = call("POST", "/jobs", token="agent-test-token",
                                 body={"command": "echo a"})
            status, job_b = call("POST", "/jobs", token="agent-test-token",
                                 body={"command": "echo b"})
            check("two more jobs queued", job_a["status"] == "queued"
                  and job_b["status"] == "queued")
            status, st = call("GET", "/status", token="agent-test-token")
            check("status counts two queued", st["queued"] == 2)
            seen_before = st["mac_last_seen"]
            time.sleep(1.1)
            status, claimed = call("GET", "/jobs/next",
                                   token="mac-test-token")
            check("poll still claims the oldest first",
                  status == 200 and claimed["id"] == job_a["id"])
            status, st = call("GET", "/status", token="agent-test-token")
            check("poll advanced mac_last_seen",
                  st["mac_last_seen"] > seen_before)
            check("status counts one claimed, one queued",
                  st["claimed"] == 1 and st["queued"] == 1)

            # --- Cancel a claimed job: its result is discarded ---
            status, cancelling = call("POST", f"/jobs/{job_a['id']}/cancel",
                                      token="agent-test-token")
            check("cancel of claimed job is accepted", status == 200
                  and cancelling["status"] == "claimed"
                  and cancelling["cancel_requested"])
            status, discarded = call("POST", f"/jobs/{job_a['id']}/result",
                                     token="mac-test-token",
                                     body={"exit_code": 0, "stdout": "a\n",
                                           "stderr": ""})
            check("result of a cancel-requested job is discarded",
                  status == 200 and discarded["status"] == "cancelled"
                  and discarded["result"] is None
                  and discarded["result_discarded"])
            status, fetched = call("GET", f"/jobs/{job_a['id']}",
                                   token="agent-test-token")
            check("cancelled job reads back cancelled", status == 200
                  and fetched["status"] == "cancelled"
                  and fetched["result"] is None)

            # --- Cancel a queued job: it is never handed out ---
            status, job_c = call("POST", "/jobs", token="agent-test-token",
                                 body={"command": "echo c"})
            status, cancelled = call("POST", f"/jobs/{job_b['id']}/cancel",
                                     token="agent-test-token")
            check("cancel of queued job lands at once", status == 200
                  and cancelled["status"] == "cancelled"
                  and cancelled["claimed_at"] is None)
            status, claimed = call("GET", "/jobs/next",
                                   token="mac-test-token")
            check("poll hands out the next job, not the cancelled one",
                  status == 200 and claimed["id"] == job_c["id"])
            status, _ = call("GET", "/jobs/next", token="mac-test-token")
            check("queue is empty after that (204)", status == 204)
            status, done_c = call("POST", f"/jobs/{job_c['id']}/result",
                                  token="mac-test-token",
                                  body={"exit_code": 0, "stdout": "c\n",
                                        "stderr": ""})
            check("uncancelled job still completes normally",
                  status == 200 and done_c["status"] == "done")

            # --- Cancel of done / cancelled jobs is a reported no-op ---
            status, noop = call("POST", f"/jobs/{job_id}/cancel",
                                token="agent-test-token")
            check("cancel of a done job reports it unchanged",
                  status == 200 and noop["status"] == "done"
                  and noop["result"]["stdout"] == "hi\n")
            status, noop = call("POST", f"/jobs/{job_b['id']}/cancel",
                                token="agent-test-token")
            check("cancel of a cancelled job reports it unchanged",
                  status == 200 and noop["status"] == "cancelled")
            status, _ = call("POST", "/jobs/nope/cancel",
                             token="agent-test-token")
            check("cancel of an unknown job is generic 404",
                  status == 404)
            status, _ = call("POST", f"/jobs/{job_c['id']}/cancel",
                             token="mac-test-token")
            check("mac token cannot cancel (404)", status == 404)
            with open(os.path.join(data_dir, "jobs.json")) as fh:
                stored = json.load(fh)
            check("store file carries jobs and mac_last_seen",
                  isinstance(stored, dict) and len(stored["jobs"]) == 4
                  and isinstance(stored["mac_last_seen"], int))

            # --- List: GET /jobs is agent-only, newest first ---
            status, listing = call("GET", "/jobs", token="agent-test-token")
            check("agent lists jobs newest first", status == 200
                  and listing["total"] == 4
                  and [j["id"] for j in listing["jobs"]] ==
                  [job_c["id"], job_b["id"], job_a["id"], job_id])
            check("listed jobs carry the public shape",
                  all(set(j) == {"id", "command", "approved", "reason",
                                 "status", "created_at", "claimed_at",
                                 "finished_at", "result",
                                 "cancel_requested", "result_discarded"}
                      for j in listing["jobs"]))
            status, done_only = call("GET", "/jobs?status=done",
                                     token="agent-test-token")
            check("status filter returns only matching jobs",
                  status == 200 and done_only["total"] == 2
                  and [j["id"] for j in done_only["jobs"]] ==
                  [job_c["id"], job_id])
            status, cancelled_only = call("GET", "/jobs?status=cancelled",
                                          token="agent-test-token")
            check("status filter matches cancelled jobs",
                  status == 200 and cancelled_only["total"] == 2
                  and all(j["status"] == "cancelled"
                          for j in cancelled_only["jobs"]))
            status, empty = call("GET", "/jobs?status=queued",
                                 token="agent-test-token")
            check("status filter with no matches is an empty list",
                  status == 200 and empty["total"] == 0
                  and empty["jobs"] == [])
            status, page1 = call("GET", "/jobs?limit=2",
                                 token="agent-test-token")
            status2, page2 = call("GET", "/jobs?limit=2&offset=2",
                                  token="agent-test-token")
            check("pagination walks the list without overlap",
                  status == 200 and status2 == 200
                  and [j["id"] for j in page1["jobs"]] ==
                  [job_c["id"], job_b["id"]]
                  and [j["id"] for j in page2["jobs"]] ==
                  [job_a["id"], job_id]
                  and page1["limit"] == 2 and page2["offset"] == 2)
            status, tail = call("GET", "/jobs?offset=99",
                                token="agent-test-token")
            check("offset past the end is an empty page",
                  status == 200 and tail["jobs"] == []
                  and tail["total"] == 4)
            # Negative list checks run last in this instance: each one
            # counts toward the auth-failure backoff limit.
            status, _ = call("GET", "/jobs", token="mac-test-token")
            check("mac token cannot list jobs (404)", status == 404)
            status, _ = call("GET", "/jobs")
            check("anonymous list is generic 404", status == 404)
            status, _ = call("GET", "/jobs", token="wrong-token")
            check("bad token list is generic 404", status == 404)
        finally:
            proc.terminate()
            proc.wait(timeout=5)

        # --- Hardening instance: auth-failure backoff ---
        proc2, _ = start_server(tmp, PORT2, {
            "KLK_AUTH_FAIL_LIMIT": "3",
            "KLK_AUTH_BACKOFF_BASE_SECS": "0.5",
            "KLK_RATE_PER_MIN": "1000",
        })
        try:
            for i in range(3):
                status, _ = call("POST", "/jobs", token="wrong-token",
                                 body={"command": "echo hi"}, base=BASE2)
                check(f"bad token attempt {i + 1} is generic 404",
                      status == 404)
            status, _ = call("POST", "/jobs", token="agent-test-token",
                             body={"command": "echo hi"}, base=BASE2)
            check("valid token blocked during backoff (404)",
                  status == 404)
            status, _ = call("GET", "/", base=BASE2)
            check("even health is 404 during backoff block",
                  status == 404)
            time.sleep(0.8)
            status, job = call("POST", "/jobs", token="agent-test-token",
                               body={"command": "echo back"}, base=BASE2)
            check("valid token works again after backoff expires",
                  status == 201 and job["status"] == "queued")
        finally:
            proc2.terminate()
            proc2.wait(timeout=5)

        # --- Hardening instance: rate limit + oversized body ---
        proc3, _ = start_server(tmp, PORT3, {
            "KLK_RATE_PER_MIN": "5",
            "KLK_AUTH_FAIL_LIMIT": "1000",
        })
        try:
            big = b'{"command": "' + b"x" * 300000 + b'"}'
            status = call_raw("POST", "/jobs", "agent-test-token", big,
                              base=BASE3)
            check("oversized body rejected with 413", status == 413)
            statuses = []
            for _ in range(8):
                status, _ = call("GET", "/", base=BASE3)
                statuses.append(status)
            check("burst from one IP is throttled (429 seen)",
                  429 in statuses)
        finally:
            proc3.terminate()
            proc3.wait(timeout=5)

        # --- Legacy store: a bare job list from before the store
        # gained mac_last_seen still loads, jobs intact ---
        legacy = [{"id": "legacy1", "command": "echo old",
                   "approved": False, "reason": "", "status": "done",
                   "created_at": 1, "claimed_at": 2, "finished_at": 3,
                   "result": {"exit_code": 0, "stdout": "old\n",
                              "stderr": ""}}]
        proc4, _ = start_server(tmp, PORT4, {}, seed_store=legacy)
        try:
            status, fetched = call("GET", "/jobs/legacy1",
                                   token="agent-test-token", base=BASE4)
            check("legacy bare-list store still loads", status == 200
                  and fetched["status"] == "done"
                  and fetched["result"]["stdout"] == "old\n")
            status, st = call("GET", "/status", token="agent-test-token",
                              base=BASE4)
            check("status before any poll has null last seen",
                  status == 200 and st["mac_last_seen"] is None
                  and st["queued"] == 0 and st["claimed"] == 0)
        finally:
            proc4.terminate()
            proc4.wait(timeout=5)

    print(f"{'ALL PASS' if not failures else 'FAILURES: ' + str(failures)}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
