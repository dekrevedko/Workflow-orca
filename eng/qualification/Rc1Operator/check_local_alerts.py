"""Deliver operator signals from a pinned release feed to an isolated loopback receiver."""
import argparse
import hashlib
import json
import os
import subprocess
import threading
import uuid
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
PIN = ROOT / "docs/releases/1.0.0-rc.1/optimized"
IMAGE = "sha256:dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4"
EXPECTED = [
    dict(sequence=1, signal="quarantine", status="firing", count=1),
    dict(sequence=2, signal="quarantine", status="resolved", count=0),
    dict(sequence=3, signal="poison", status="firing", count=1),
]


def write_json(path, value):
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8", newline="\n")


def harness_hashes():
    files = (
        "eng/qualification/Invoke-Rc1WorkerLoss.ps1",
        "eng/qualification/Rc1Operator/Program.cs",
        "eng/qualification/Rc1Operator/LocalMonitor.cs",
        "eng/qualification/Rc1Operator/check_local_alerts.py",
        "eng/qualification/PostgreSqlPreview4/Pilot.csproj",
        "eng/Test-ReleasePackages.ps1",
        "global.json",
    )
    return {name: hashlib.sha256((ROOT / name).read_bytes()).hexdigest() for name in files}


def run(feed, directory, fail_first, version, record):
    hashes = harness_hashes()
    directory.mkdir(parents=True, exist_ok=False)
    output = directory / "results"
    run_id = uuid.uuid4().hex
    route = "/alerts/" + run_id
    received = []
    errors = []
    attempts = ([EXPECTED[0]] if fail_first else []) + EXPECTED
    release_args = (["-Optimized"] if version == "1.0.0-rc.1"
                    else ["-Version", version, "-ReleaseRecordDirectory", str(record)])

    class Sink(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass  # Do not log requests or headers.

        def do_POST(self):
            try:
                if self.path != route or self.headers.get_content_type() != "application/json":
                    raise ValueError("Wrong route or type")
                length = int(self.headers.get("Content-Length", "0"))
                if not 0 < length <= 256:
                    raise ValueError("Unexpected message size")
                event = json.loads(self.rfile.read(length))
                if event != attempts[len(received)]:
                    raise ValueError("Unexpected fields or transition")
                status = 503 if fail_first and not received else 204
                received.append(dict(utc=datetime.now(timezone.utc).isoformat(), status=status, body=event))
            except (ValueError, IndexError, OSError) as exc:
                errors.append(type(exc).__name__)
                status = 400
            self.send_response(status)
            self.end_headers()

    with HTTPServer(("127.0.0.1", 0), Sink) as server:
        env = dict(os.environ, ORCA_LOCAL_RUN=run_id, ORCA_LOCAL_PORT=str(server.server_port))
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            subprocess.run([
                "pwsh", "-NoProfile", "-File", str(ROOT / "eng/qualification/Invoke-Rc1WorkerLoss.ps1"),
                "-PackageDirectory", str(feed), "-EvidenceDirectory", str(output),
                *release_args, "-OperatorDrill", "-LocalAlerts", "-Image", IMAGE,
            ], env=env, check=True, cwd=ROOT)
        finally:
            server.shutdown()
            worker.join()
            write_json(directory / "webhook.json", received)

    if errors or [r["body"] for r in received if r["status"] == 204] != EXPECTED:
        raise ValueError("Unexpected alert receipts")
    receipt = json.loads((output / "operator.json").read_bytes())
    log = (output / "operator.log").read_bytes()
    source = json.loads((record / "build.json").read_bytes())["source"]
    if (receipt["source"] != source or not receipt["passed"] or receipt["image"] != IMAGE
            or hashlib.sha256(log).hexdigest() != receipt["logSha256"].lower()):
        raise ValueError("Drill receipt mismatch")
    stages = {o["stage"]: o["observations"] for o in
              (json.loads(line) for line in log.splitlines() if line.startswith(b'{"stage"'))}
    if stages["poison"]["record"] != receipt["restoredRecord"]:
        raise ValueError("Incorrect restored record")
    if hashes != harness_hashes():
        raise ValueError("Harness changed during execution")
    for name in ("Program.cs", "LocalMonitor.cs"):
        if hashlib.sha256((output / name).read_bytes()).hexdigest() != hashes["eng/qualification/Rc1Operator/" + name]:
            raise ValueError("Compiled fixture source mismatch")
    evidence = dict(run=run_id, scope="loopback", failFirst=fail_first, receipt=receipt, harnessSha256=hashes,
                    observations=stages, deliveries=received)
    write_json(directory / "evidence.json", evidence)
    print("PASS", directory.name, [r["status"] for r in received])
    return evidence


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--version", choices=("1.0.0-rc.1", "1.0.0-rc.2", "1.0.0"), default="1.0.0-rc.1")
    parser.add_argument("--release-record-directory", type=Path)
    args = parser.parse_args()
    if (args.version != "1.0.0-rc.1") != (args.release_record_directory is not None):
        parser.error("--release-record-directory is required for RC2 and stable qualification and unavailable with RC1")
    record = PIN
    if args.release_record_directory is not None:
        record = args.release_record_directory.resolve()
        if not all((record / name).is_file() for name in ("build.json", "SHA256SUMS")):
            parser.error("--release-record-directory must contain build.json and SHA256SUMS")
    feed = args.feed.resolve(strict=True)
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    reports = [run(feed, output / name, retry, args.version, record)
               for name, retry in [("normal", False), ("retry", True)]]
    write_json(output / "local-alerts.json", reports)
