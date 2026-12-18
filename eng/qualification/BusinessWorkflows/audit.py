"""Reconcile each invoice or document, retry and subscriber with the package and run receipts."""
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


def invoice_tail(engine, pid, periods):
    tail = [dict(stage="passed", engine=engine, pid=pid)]
    if engine == "Ephemeral":
        tail.insert(0, dict(stage="waits", cancelled="Cancelled", wait="WF-WAIT-TIMEOUT",
                            deadline="TimedOut", attempt="WF-STEP-TIMEOUT"))
    else:
        if engine == "Durable":
            tail.insert(0, dict(stage="rollover", period=periods + 1, cancelled=True))
        tail.insert(0, dict(stage="released", ReservedUnits=0, QueuedRequestCount=0))
    return tail


def check_group(group, first, count, engine, events):
    expected = set(range(first, first + count))
    for row in group:
        require(row["stage"] == "invoice" and row["id"] in expected, "duplicate or misplaced invoice")
        number = row["id"]
        expected.remove(number)
        variant = (number - 1) % 4
        total = (1560, 1562, 1560, 7800)[variant]
        dispute = variant in (1, 2)
        event = row["eventId"]
        if engine == "Ephemeral":
            require(event is None, "unexpected publication")
        else:
            require(isinstance(event, str) and event and event not in events, "missing or reused event")
            events.add(event)
        require(row == dict(stage="invoice", id=number, eventId=event, Total=total, Checked=12,
                            Entries=24, Debits=total, Credits=total, Cycles=variant,
                            Attempt=2 if variant == 0 else 1, Variances=int(dispute),
                            Outcome=("matched", "dispute", "dispute", "hold")[variant],
                            Missing=(3 if engine == "Dag" else 2) if variant == 3 else 0,
                            Route="dispute" if dispute else "reconcile", Protected=engine != "Ephemeral"),
                f"incorrect invoice {number}")


def check_invoices(rows, engine, minimum, minutes):
    pid = rows[0]["pid"]
    require(engine in ("Ephemeral", "Durable", "Dag") and 1 <= minimum <= 1000 and
            0 <= minutes <= 720 and pid > 0 and
            rows[0] == dict(stage="start", engine=engine, minimum=minimum, minutes=minutes, pid=pid),
            "wrong invoice start")
    tail = invoice_tail(engine, pid, (len(rows) - 4) // 5)
    require(rows[-len(tail):] == tail, "incorrect termination, resource or wait outcome")
    groups = rows[1:-len(tail)]
    batches, remainder = divmod(len(groups), 5)
    require(not remainder and batches >= minimum, "missing batch")
    events = set()
    elapsed = longest = 0
    for n in range(batches):
        group = groups[n * 5:n * 5 + 5]
        check_group(group[:4], 4 * n + 1, 4, engine, events)
        end = group[-1]
        require(end["stage"] == "batch" and end["batch"] == n + 1 and end["pid"] == pid and
                end["signoffs"] == (2 if engine == "Durable" else 0) and
                0 < end["elapsed"] - elapsed <= 180, "batch did not settle")
        longest = max(longest, end["elapsed"] - elapsed)
        elapsed = end["elapsed"]
    require(elapsed >= minutes * 60, "short load interval")
    return dict(batches=batches, invoices=4 * batches, lines=48 * batches, draftEntries=96 * batches,
                retries=batches, published=len(events), signoffs=2 * batches if engine == "Durable" else 0, seconds=elapsed, maxBatchSeconds=longest)


LIMITS = (1, 1, 2, 4, 8, 16, 1)
TICKS = 10_000_000  # TimeSpan ticks per second


def measure(row, period, first, count, limit):
    ticks = row["ticks"]
    require(row["stage"] == "timings" and row["period"] == period and
            type(ticks) is int and ticks > 0 and len(row["timings"]) == count, "missing or short timing ledger")
    edges, durations = [], []
    for index, sample in enumerate(row["timings"], first):
        start, end = sample["start"], sample["end"]
        require(sample["id"] == index and type(start) is type(end) is int and
                0 <= start < end <= ticks and end - start <= 180 * TICKS, "invalid invoice timing")
        edges.extend(((start, 1), (end, -1)))
        durations.append(end - start)
    active = peak = 0
    for _, delta in sorted(edges):  # Endpoints are exclusive.
        active += delta
        peak = max(peak, active)
    require(peak <= limit, "excess concurrency")
    durations.sort()

    def percentile(fraction):
        return durations[math.ceil(count * fraction) - 1] * 1000 / TICKS

    return dict(limit=limit, peak=peak, invoices=count, seconds=ticks / TICKS, invoicesPerSecond=count * TICKS / ticks,
                p50Ms=percentile(.50), p95Ms=percentile(.95), maxMs=percentile(1))


def check_load(rows, engine, batches, minutes):
    pid = rows[0]["pid"]
    require(engine in ("Ephemeral", "Durable", "Dag") and 8 <= batches <= 1000 and minutes == 0 and pid > 0 and
            rows[0] == dict(stage="load-start", engine=engine, minimum=batches, minutes=0, pid=pid), "wrong load start")
    events = set()
    profile = []
    first = position = 1
    for period, limit in enumerate(LIMITS, 1):
        phase = "warmup" if period == 1 else "recovery" if period == len(LIMITS) else "ramp"
        count = 4 if period == 1 else 4 * batches
        require(len(rows) >= position + count + 3 and rows[position] ==
                dict(stage="opening", phase=phase, period=period, first=first, count=count, limit=limit),
                "missing or unexpected load stage")
        position += 1
        check_group(rows[position:position + count], first, count, engine, events)
        position += count
        profile.append(dict(phase=phase, **measure(rows[position], period, first, count, limit)))
        require(rows[position + 1] == dict(stage="closed", period=period, pid=pid), "stage did not close")
        position += 2
        first += count
    tail = invoice_tail(engine, pid, len(LIMITS))
    if engine == "Durable":
        tail = [dict(stage="signoffs", period=i, count=2) for i in range(1, len(LIMITS) + 1)] + tail
    require(rows[position:] == tail, "incorrect final state")
    return dict(profile=profile, invoices=first - 1, published=len(events), retries=(first - 1) // 4,
                recoveryP95Ratio=profile[-1]["p95Ms"] / profile[1]["p95Ms"],
                recoveryThroughputRatio=profile[-1]["invoicesPerSecond"] / profile[1]["invoicesPerSecond"])


def audit(root, record, batches, minutes, scenario, load=False):
    meta = json.loads((record / "build.json").read_bytes())
    source, version = meta["source"], meta["version"]
    manifest = record / "SHA256SUMS"
    require(sha(manifest) == meta["manifestSha256"], "unexpected checksum manifest")
    packages = {name: digest for digest, name in (s.split() for s in manifest.read_text().splitlines())}
    receipt, log = root / "receipt.txt", root / "run.log"
    lines = receipt.read_text(encoding="utf-8-sig").splitlines()
    require(len(packages) == 12 and lines.count(f"Package {version} source {source}") == 1, "wrong build")
    ending = [f"Scenario {scenario}", f"Minimum batches {batches}", f"Minimum sustained load minutes {minutes}"]
    if load:
        ending.append("Closed-loop load profile")
    ending.append("Finished business workflow run.")
    require(lines[-len(ending):] == ending, "incomplete receipt")
    ids = ("OrcaCore", "OrcaCore.Core", "OrcaCore.Dag", "OrcaCore.Dag.Hosting", "OrcaCore.Durable.Hosting",
           "OrcaCore.Engine.Durable", "OrcaCore.Engine.Ephemeral", "OrcaCore.Provider.Abstractions",
           "OrcaCore.Providers.PostgreSql", "OrcaCore.Runtime.Protocol")
    expected = [f"Restored {p}/{version} sha256={packages[p + '.' + version + '.nupkg']}" for p in ids]
    require(sorted(s for s in lines if s.startswith("Restored ")) == sorted(expected), "wrong restored packages")
    here = Path(__file__).resolve().parent
    sample = here.parents[2] / "samples" / "OrcaCore.BusinessWorkflows"
    files = [*sample.glob("*.cs"), here / "Pilot.csproj", here / "Invoke-Pilot.ps1"]
    hashes = [f"Harness {path.name} sha256={sha(path)}" for path in files]
    require(all(sha(root / path.name) == sha(path) for path in files if path.suffix in (".cs", ".csproj")),
            "staged source differs from the example")
    require(sorted(s for s in lines if s.startswith("Harness ")) == sorted(hashes), "changed pilot")
    rows = [json.loads(s[9:]) for s in log.read_text(encoding="utf-8-sig").splitlines() if s.startswith("BUSINESS ")]
    result = (check_load(rows, scenario, batches, minutes) if load else
              check_rows(rows, batches, minutes) if scenario == "Document"
              else check_invoices(rows, scenario, batches, minutes))
    return dict(scenario=scenario, source=source, version=version, manifestSha256=sha(manifest), logSha256=sha(log),
                receiptSha256=sha(receipt), **result)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("record", type=Path)
    parser.add_argument("--batches", type=int, required=True)
    parser.add_argument("--minutes", type=int, default=0)
    parser.add_argument("--scenario", choices=("Document", "Ephemeral", "Durable", "Dag"), default="Document")
    parser.add_argument("--load", action="store_true")
    options = parser.parse_args()
    print(json.dumps(audit(options.root, options.record, options.batches, options.minutes, options.scenario, options.load), indent=2))
