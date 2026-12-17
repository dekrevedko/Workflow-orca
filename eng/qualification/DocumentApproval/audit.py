"""Reconcile every document, retry and subscriber with the package and run receipts."""
import argparse
import hashlib
import json
import math
from pathlib import Path

DELAYS = {"manager": 240, "compliance": 120, "signature": 40}
OUTCOMES = ("approved", "declined", "blocked", "needs-signature")


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def check_rows(rows, minimum, minutes):
    pid = rows[0]["pid"]
    require(1 <= minimum <= 1000 and 0 <= minutes <= 720 and pid > 0 and
            rows[0] == dict(stage="start", batches=minimum, minutes=minutes, pid=pid), "wrong start")
    require(rows[-1]["stage"] == "passed" and rows[-1]["pid"] == pid, "incomplete run")
    batches = rows[-1]["batches"]
    require(batches >= minimum, "truncated run")
    seen = set()
    durations = []

    def unique(value):
        require(isinstance(value, str) and value and value not in seen, "missing or reused identity")
        seen.add(value)

    # 12 reviews, 4 joins, 4 effects, 2 subscribers, one closing receipt.
    require(len(rows) == 23 * batches + 2, "unexpected record count")
    for batch in range(1, batches + 1):
        group = rows[1 + (batch - 1) * 23:1 + batch * 23]
        first = 4 * (batch - 1) + 1
        expected = dict(enumerate(OUTCOMES, first))
        reviews = set()
        joined = set()
        for row in group[:16]:
            doc = row["id"]
            require(doc in expected, "foreign document")
            if row["stage"] == "joined":
                require(doc not in joined and row["replay"] is True and row["nodes"] == 4 and
                        row["outcome"] == expected[doc], "incorrect DAG decision")
                require(all((doc, role) in reviews for role in DELAYS), "premature join")
                joined.add(doc)
                unique(row["run"])
            else:
                role = row["role"]
                require(row["stage"] == "review" and (doc, role) not in reviews and
                        row["delay"] == DELAYS[role] and row["duplicate"] is True, "incorrect review")
                require(row["attempts"] == (2 if doc == first and role == "manager" else 1), "request retries")
                index = ("signature", "compliance", "manager").index(role)
                require(row["jitter"] == (doc + index) % 3 * 25, "wrong transport delay")
                require(row["response"] == f"response-document-{doc}-{role}", "misrouted response")
                reviews.add((doc, role))
                for key in ("child", "request", "response"):
                    unique(row[key])

        require(len(reviews) == 12 and joined == set(expected), "missing work")
        for (doc, outcome), row in zip(expected.items(), group[16:20], strict=True):
            require(row["stage"] == "decision" and row["id"] == doc and row["outcome"] == outcome and
                    row["deliveries"] == (2 if doc == first else 1), "incorrect stored decision or deliveries")
            unique(row["eventId"])
        summary = ",".join(f"{doc}={outcome}" for doc, outcome in expected.items())
        for name, row in zip(("audit", "notifications"), group[20:22], strict=True):
            require(row["stage"] == "subscriber" and row["subscriber"] == name and
                    row["batch"] == batch and row["eventId"] == f"close-{batch}" and
                    row["summary"] == summary, "subscriber mismatch")
            unique(row["instance"])
        end = group[-1]
        require(end["stage"] == "batch" and end["batch"] == batch and end["targets"] == 2 and
                end["pid"] == pid and end["duplicateFanout"] is True and
                0 < end["elapsed"] <= 180, "batch did not settle")
        durations.append(end["elapsed"])

    require(math.isclose(sum(durations), rows[-1]["seconds"]) and rows[-1]["seconds"] >= minutes * 60,
            "elapsed duration mismatch")
    return dict(batches=batches, documents=4 * batches, reviews=12 * batches, duplicateResponses=12 * batches,
                handoffRetries=batches, lostAcknowledgements=batches, storedDecisions=4 * batches,
                fanoutDeliveries=2 * batches, seconds=sum(durations), maxBatchSeconds=max(durations))


def audit(root, record, batches, minutes):
    meta = json.loads((record / "build.json").read_bytes())
    source, version = meta["source"], meta["version"]
    manifest = record / "SHA256SUMS"
    require(sha(manifest) == meta["manifestSha256"], "unexpected checksum manifest")
    packages = {name: digest for digest, name in (s.split() for s in manifest.read_text().splitlines())}
    receipt, log = root / "receipt.txt", root / "run.log"
    lines = receipt.read_text(encoding="utf-8-sig").splitlines()
    require(len(packages) == 12 and lines.count(f"Package {version} source {source}") == 1, "wrong build")
    require(lines[-3:] == [f"Document batches {batches}", f"Minimum sustained load minutes {minutes}",
                            "Finished document run."], "incomplete receipt")
    ids = ("OrcaCore", "OrcaCore.Core", "OrcaCore.Dag", "OrcaCore.Dag.Hosting", "OrcaCore.Durable.Hosting",
           "OrcaCore.Engine.Durable", "OrcaCore.Engine.Ephemeral", "OrcaCore.Provider.Abstractions",
           "OrcaCore.Providers.PostgreSql", "OrcaCore.Runtime.Protocol")
    expected = [f"Restored {p}/{version} sha256={packages[p + '.' + version + '.nupkg']}" for p in ids]
    require(sorted(s for s in lines if s.startswith("Restored ")) == sorted(expected), "wrong restored packages")
    files = ["Contracts.cs", "Program.cs", "ReviewBus.cs", "Pilot.csproj", "Invoke-Pilot.ps1"]
    hashes = [f"Harness {name} sha256={sha(Path(__file__).with_name(name))}" for name in files]
    require(sorted(s for s in lines if s.startswith("Harness ")) == sorted(hashes), "changed pilot")
    rows = [json.loads(s[9:]) for s in log.read_text(encoding="utf-8-sig").splitlines() if s.startswith("DOCUMENT ")]
    return dict(source=source, version=version, manifestSha256=sha(manifest), logSha256=sha(log),
                receiptSha256=sha(receipt), **check_rows(rows, batches, minutes))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("record", type=Path)
    parser.add_argument("--batches", type=int, required=True)
    parser.add_argument("--minutes", type=int, default=0)
    options = parser.parse_args()
    print(json.dumps(audit(options.root, options.record, options.batches, options.minutes), indent=2))
