"""Recompute the acceptance metrics from one extracted PostgreSQL pilot artifact."""
import argparse
import hashlib
import re
import json
import math
import sys
from pathlib import Path


def check(condition, message):
    if not condition:
        raise ValueError(message)


def audit(log, minutes, version=None):
    advisory = version == "1.0.0"
    lines = log.read_text(encoding="utf-8-sig").splitlines()
    rows = [json.loads(line[6:]) for line in lines if line.startswith("PILOT {")]

    def stages(stage):
        return [r["observations"] for r in rows if r["stage"] == stage]

    def single(stage):
        value, = stages(stage)
        return value

    db = single("postgresql")
    check(db["version"].split()[0] == "17.10" and db["fsync"] == db["synchronousCommit"] == "on", "database")
    waves, loads, windows = map(stages, ("wave", "load", "window"))
    drains = stages("drained")
    workers = waves[0]["workers"] if waves else []
    if len(waves) >= 2:
        check(len(set(workers)) == 2 and single("retained")["events"] >= 200, "retained history")
    events = set()
    for i, wave in enumerate(waves):
        barrier = wave["parked"]
        check(wave["workers"] == workers and wave["warm"] == (i < 2), "worker continuity")
        check([barrier[k] for k in ("Reserved", "Queued", "OrdinaryWaiting")] == [2, 4, 6], "admission")
        check(len({h["Ticket"] for h in barrier["Held"]}) == 2, "tickets")
        check(not any(v for k, v in barrier["Pressure"].items() if k.endswith("PoisonedCount")), "poison")
        numbers = list(range(i * 12 + 1, i * 12 + 13))
        check(sorted(x["Number"] for x in wave["latencies"]) == numbers, "latency identities")
        check(sorted(e["Output"]["Number"] for e in wave["effects"]) == numbers, "effect identities")
        for effect in wave["effects"]:
            check(effect["Output"]["Value"] == effect["Output"]["Number"] + 2 and effect["Attempts"] > 0, "result")
            events.add(effect["EventId"])
        check(len(events) == drains[i]["effects"] == 12 * (i + 1), "distinct events")
    for drain in drains:
        check(not any(drain[k] for k in ("reservations", "queued", "outstanding", "externalOutboxBacklog",
                                         "activeInstances", "activeDags")), "incomplete drain")
    breaches = []
    for i, load in enumerate(loads):
        samples = [x for wave in waves[2 + i*4:6 + i*4] for x in wave["latencies"]]
        check(load["processes"] == workers and load["accepted"] == load["duplicates"] == load["samples"] == len(samples) == 48,
              "load population")
        check(math.isfinite(load["seconds"]) and load["seconds"] > 0 and
              math.isclose(load["throughput"], 48/load["seconds"]), "throughput")
        for dag, name in [(True, "dagP95"), (False, "ordinaryP95")]:
            group = [x for x in samples if x["IsDag"] == dag]
            check(len(group) == 24 and all(math.isfinite(x["Seconds"]) and x["Seconds"] > 0 for x in group), "population")
            check(sorted(x["Seconds"] for x in group)[22] == load[name], "p95")
        if 48 / load["seconds"] < 0.5 or max(load["dagP95"], load["ordinaryP95"]) > 25:
            breaches.append(i + 1)
    for i, window in enumerate(windows):
        check(window["windows"] == i+1 and [window[k]["pid"] for k in ("first", "second")] == workers, "process change")
    passed = lines.count("PILOT PASS") == 1
    if passed:
        check((advisory or not breaches) and lines[-1] == "PILOT PASS", "false positive load")
    if passed or stages("restored"):
        check(len(waves) >= 6 and len(windows) == len(loads) and len(waves) == 2 + 4 * len(loads), "incomplete windows")
        check(windows[-1]["elapsed"] >= minutes * 60 and len(drains) == len(waves) + 1, "duration or final drain")
        check(not any("GOVERNANCE RETRY EXHAUSTED" in line for line in lines), "exhausted")
        sealed = {(x["Number"], x["child"], x["TicketId"]) for x in stages("fenced")}
        check(len(sealed) == len(stages("fenced")), "duplicate confirmation")
        check(all((x["Number"], x["child"], x["TicketId"]) in sealed for x in stages("ambiguous")),
              "unconfirmed ambiguous ticket")
        restored = single("restored")
        seconds = restored["restoreSeconds"]
        check(math.isfinite(seconds) and seconds > 0 and (advisory or not passed or seconds <= 60),
              "false positive restore")
        check(single("backup")["bytes"] > 0 and restored["priorIngressDeduplicated"]
              and restored["sourceOnlyEventAcceptedOnRestore"] and not set(restored["workers"]).intersection(workers), "restore")
        before, after = (restored[k].copy() for k in ("effectBefore", "effectAfter"))
        check(after.pop("Attempts") > before.pop("Attempts") and after == before, "redelivery")
        check(restored["effects"] == drains[-1]["effects"] == len(events) + 4, "restore effects")
    timing = {}
    if advisory:
        timing = dict(performanceAdvisory=True,
                      restoreTargetMissed=any(r["restoreSeconds"] > 60 for r in stages("restored")))
    return dict(**timing, logSha256=hashlib.sha256(log.read_bytes()).hexdigest(), passed=passed, minutes=minutes,
                dotnet=single("runtime")["dotnet"], database=db, measured=max(0, len(waves)-2)*12,
                passingWindows=sum(i + 1 not in breaches for i in range(len(windows))),
                breachedWindows=breaches, workers=workers,
                failure=next((line[:240] for line in lines if "Exception:" in line), None),
                ambiguous=stages("ambiguous"), fenced=stages("fenced"),
                holdFailure=stages("holdFailure"), recheck=stages("holdRecheck"),
                dumpStart=stages("dumpStart"), backup=stages("backup"), restoreSeconds=[x["restoreSeconds"] for x in stages("restored")],
                loads=loads, memory=windows)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("--source", default="98036f1c81338b7f85e3dc75ba39b5059e559a67")
    parser.add_argument("--version", default="1.0.0-rc.1")
    parser.add_argument("--checksums", type=Path, default=Path(__file__).resolve().parents[2] /
                        "docs/releases/1.0.0-rc.1/SHA256SUMS")
    parser.add_argument("--restore-jobs", type=int, choices=(1, 4))
    args = parser.parse_args()
    if re.fullmatch(r"1\.0\.0|\d+\.\d+\.\d+-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*", args.version) is None:
        parser.error("--version requires 1.0.0 or a prerelease version")
    root, source = args.root, args.source
    suffix = f".{args.version}.nupkg"
    expected = {}
    for line in args.checksums.read_text(encoding="utf-8-sig").splitlines():
        sha, name = line.split()
        check(name.endswith(suffix) and re.fullmatch("[a-f0-9]{64}", sha), "checksum format or version")
        expected[name.removesuffix(suffix)] = sha
    check(len(expected) == 12, "package inventory")
    receipts = sorted(root.rglob("receipt.txt"))
    check(receipts, "no receipts")
    failed = False
    for receipt in receipts:
        lines = receipt.read_text(encoding="utf-8-sig").splitlines()
        check(f"Package {args.version} source {source}" in lines, "source")
        restored = [row.split() for row in lines if row.startswith("Restored ")]
        check(len(set(r[1] for r in restored)) == 9, "package count")
        for _, package, digest in restored:
            name, version = package.split("/")
            check(version == args.version and digest == "sha256=" + expected[name], "digest")
        minutes, = [int(x.split()[-1]) for x in lines if x.startswith("Minimum sustained")]
        runs = sorted(f for f in receipt.parent.glob("run-*.log") if re.fullmatch(r"run-\d+\.log", f.name))
        check(runs, "missing runs")
        check(len(runs) == sum(bool(re.match(r"Run \d+ (?:passed|failed)", line)) for line in lines), "run count")
        failed |= not any(line == f"Passed {len(runs)} independently initialized repetitions." for line in lines)
        for log in runs:
            result = audit(log, minutes, args.version)
            jobs = result["database"].get("restoreJobs", 1)
            check(jobs in (1, 4) and (args.restore_jobs is None or jobs == args.restore_jobs), "restore mode")
            recorded = [s for s in lines if s.startswith("Restore jobs ")]
            if recorded or "restoreJobs" in result["database"]:
                check(recorded == [f"Restore jobs {jobs}"] and "restoreJobs" in result["database"],
                      "restore receipt mismatch")
            print(json.dumps(dict(path=log.relative_to(root).as_posix(), host=lines[:3], source=source, version=args.version,
                                  server=[x for x in lines if x.startswith(f"Run {log.stem[4:]} ") and "PostgreSQL" in x],
                                  receiptSha256=hashlib.sha256(receipt.read_bytes()).hexdigest(), **result),
                             separators=(",", ":")))
            failed |= not result["passed"]
    return int(failed)


if __name__ == "__main__":
    sys.exit(main())
