#!/usr/bin/env python3
"""End-to-end test of the klkbridge API against live local servers.

Main instance: the four-call flow plus quiet-existence behaviour
(generic 404 everywhere, minimal health body). Second and third
instances run with low hardening limits to prove the auth-failure
backoff, the per-IP rate limit, and the oversized-body rejection.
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


def start_server(tmp, port, extra_env):
    secrets_dir = os.path.join(tmp, f"secrets{port}")
    data_dir = os.path.join(tmp, f"data{port}")
    os.makedirs(secrets_dir)
    os.makedirs(data_dir)
    with open(os.path.join(secrets_dir, "agent_token"), "w") as fh:
        fh.write("agent-test-token\n")
    with open(os.path.join(secrets_dir, "mac_token"), "w") as fh:
        fh.write("mac-test-token\n")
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
            check("store persisted one done job", len(stored) == 1
                  and stored[0]["status"] == "done")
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

    print(f"{'ALL PASS' if not failures else 'FAILURES: ' + str(failures)}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
