"""Check the raw consumer log against the exact feed, clock, identities and window limits."""
import argparse
import hashlib
import json
import math
from pathlib import Path


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def audit(root, record, minutes):
    build = json.loads((record / "build.json").read_bytes())
    manifest = record / "SHA256SUMS"
    require(sha(manifest) == build["manifestSha256"], "Manifest changed")
    hashes = {name: digest for digest, name in (row.split() for row in manifest.read_text().splitlines())}
    receipt = root / "receipt.txt"
    lines = receipt.read_text(encoding="utf-8-sig").splitlines()
    require(len(hashes) == 12 and lines.count(f"Package {build['version']} source {build['source']}") == 1,
            "Package identity mismatch")
    require(lines[-2:] == [f"Minimum sustained load minutes {minutes}", "Finished ephemeral run."],
            "Incomplete run or wrong duration")
    expected = []
    for name in ("OrcaCore", "OrcaCore.Core", "OrcaCore.Engine.Ephemeral"):
        package = name + "." + build["version"] + ".nupkg"
        expected.append(f"Restored {name}/{build['version']} sha256={hashes[package]}")
    require(sorted(s for s in lines if s.startswith("Restored ")) == sorted(expected), "Restored feed mismatch")
    for name in ("Pilot.csproj", "Program.cs", "Invoke-Pilot.ps1"):
        require(lines.count(f"Harness {name} sha256={sha(Path(__file__).with_name(name))}") == 1, "Harness drift")
    log = root / "run.log"
    start, *windows, end = map(json.loads, log.read_text(encoding="utf-8-sig").splitlines())
    require(start["stage"] == "start" and start["minutes"] == minutes and len(windows) >= 2, "Start")
    return evaluate(start, windows, end, minutes, build["version"]) | dict(
        source=build["source"], version=build["version"], manifestSha256=sha(manifest),
        logSha256=sha(log), receiptSha256=sha(receipt), host=lines[:3], started=start, finished=end)


def evaluate(start, windows, end, minutes, version):
    breaches = []
    seen = set()
    elapsed = 0
    for index, window in enumerate(windows, 1):
        require(window["stage"] == "window" and window["window"] == index and window["pid"] == start["pid"],
                "Process or window discontinuity")
        require(window["start"] == elapsed and math.isfinite(window["elapsed"]) and window["elapsed"] > window["start"], "Clock discontinuity")
        elapsed = window["elapsed"]
        speed = 48 / (elapsed - window["start"])
        require(math.isclose(speed, window["throughput"]), "Throughput")
        require(len(window["samples"]) == 48 and window["effects"] == index * 48 and
                window["cancellations"] == 4, "Window counts")
        durations = [[], []]
        for offset, sample in enumerate(window["samples"]):
            n = (index - 1) * 48 + offset
            require(sample["N"] == n and sample["Id"] and sample["Id"] not in seen, "Repeated or missing instance")
            seen.add(sample["Id"])
            require(sample["Output"] == (3 * n + 1 if n % 2 else n + 1), "Wrong output")
            require(0 < sample["Seconds"] <= elapsed - window["start"] and
                    (n % 2 or sample["Seconds"] >= .95), "Invalid latency")
            durations[n % 2].append(sample["Seconds"])
        for name, times in zip(("timerP95", "joinP95"), durations):
            p95 = sorted(times)[math.ceil(.95 * len(times)) - 1]
            require(p95 == window[name], name)
        if speed < .5 or max(window["timerP95"], window["joinP95"]) > 25:
            breaches.append(index)
    require(not breaches or version == "1.0.0", "Window performance target missed")
    require(elapsed >= 60 * minutes and end["stage"] == "passed" and end["window"] == len(windows)
            and end["pid"] == start["pid"] and end["effects"] == len(seen) and 0 <= end["drainSeconds"] <= 60,
            "Duration, settlement count or shutdown")
    advisory = dict(performanceAdvisory=True, breachedWindows=breaches) if version == "1.0.0" else {}
    return dict(**advisory, windows=len(windows), seconds=elapsed, workflows=len(seen), cancelledWaits=4 * len(windows),
                minThroughput=min(x["throughput"] for x in windows), maxTimerP95=max(x["timerP95"] for x in windows),
                maxJoinP95=max(x["joinP95"] for x in windows),
                memory={key: dict(first=windows[0][key], peak=max(x[key] for x in windows), last=windows[-1][key])
                        for key in ("workingSet", "privateBytes", "managedBytes")})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("record", type=Path)
    parser.add_argument("--minutes", type=int, default=360)
    args = parser.parse_args()
    require(0 <= args.minutes <= 720, "Duration")
    print(json.dumps(audit(args.run, args.record, args.minutes), indent=2))
