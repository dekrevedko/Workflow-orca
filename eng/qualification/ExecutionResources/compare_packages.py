"""Run paired, isolated package comparisons. Each arm starts its own database."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
from statistics import median
import subprocess
import sys

HERE = Path(__file__).resolve().parent
BUILD = HERE / "build_consumer.py"
PROFILES = {"unbound": ("unbound", 1), "local": ("local", 1),
            "distributed": ("distributed", 1), "distributed-3": ("distributed", 3)}


def digest(file):
    return hashlib.sha256(file.read_bytes()).hexdigest()


def invoke(argv, log, **options):
    with log.open("x", encoding="utf-8") as stream:
        subprocess.run(argv, stdout=stream, stderr=subprocess.STDOUT, check=True, **options)


def build(root, arm, feed):
    dest = root / arm
    env = dict(os.environ, OrcaPreFeature="true" if arm == "control" else "false")
    invoke([sys.executable, "-B", BUILD, "Comparison", feed, dest], root / f"{arm}.log", env=env)
    return dest / "bin/Release/net10.0/Comparison.dll"


def evaluate(rows, profile, smoke):
    # Report each ratio. Ratio of medians is not the paired estimator.
    speed = [c["jobsPerSecond"] / b["jobsPerSecond"] for b, c in rows]
    p95 = [c["p95"] / b["p95"] for b, c in rows]
    minimum, maximum = (.95, 1.10) if profile == "unbound" else (.85, 1.25)
    return dict(smoke=smoke, throughputRatios=speed, p95Ratios=p95,
                medianThroughputRatio=median(speed), medianP95Ratio=median(p95),
                passesTimingBudget=None if smoke else median(speed) >= minimum and median(p95) <= maximum,
                statementCounts=[(b["statements"], c["statements"]) for b, c in rows],
                requiresStatementReview=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("control", type=Path, help="Exact pre-feature package feed at b158355e")
    parser.add_argument("candidate", type=Path, help="Exact candidate package feed")
    parser.add_argument("output", type=Path, help="New external results directory")
    parser.add_argument("--provider", choices=["pg", "sql"], required=True)
    parser.add_argument("--profile", choices=PROFILES, required=True)
    parser.add_argument("--smoke", action="store_true", help="Eight jobs per arm. No timing verdict.")
    args = parser.parse_args()
    profile, hosts = PROFILES[args.profile]
    root = args.output.resolve()
    if root.is_relative_to(HERE.parents[2]):
        parser.error("Keep the evidence and cache outside the checkout.")
    if args.control.resolve() == args.candidate.resolve():
        parser.error("The feeds must be distinct.")
    root.mkdir(parents=True, exist_ok=False)
    sources = [Path(__file__), BUILD, HERE / "Comparison/Comparison.csproj", HERE / "Comparison/Program.cs"]
    meta = dict(driver={f.name: digest(f) for f in sources}, machine=platform.machine(),
                processor=platform.processor(), cpus=os.cpu_count(), platform=platform.platform(),
                sdk=subprocess.check_output(["dotnet", "--version"], text=True).strip())
    (root / "environment.json").write_text(json.dumps(meta, indent=2), encoding="utf-8")
    dlls = {arm: build(root, arm, getattr(args, arm)) for arm in ("control", "candidate")}
    if (root / "control/packages.json").read_bytes() == (root / "candidate/packages.json").read_bytes():
        raise ValueError("Control and candidate package hashes match.")
    pairs = []
    count = 8 if args.smoke else 10_000
    for index in ([1] if args.smoke else range(6)):
        label = f"pair-{index}" if index else "warmup"
        order = ("control", "candidate") if index % 2 else ("candidate", "control")
        seed = 241 + index
        samples = {}
        for arm in order:
            prefix = root / f"{label}-{arm}"
            print(prefix.name, flush=True)
            invoke(["dotnet", dlls[arm], args.provider, profile, str(hosts), str(count), str(seed), prefix],
                   prefix.with_suffix(".log"))
            value = json.loads((prefix / "result.json").read_bytes())
            if (value["arm"], value["profile"], value["hostCount"], value["count"], value["seed"]) != (
                    arm, profile, hosts, count, seed):
                raise ValueError("Run identity mismatch")
            samples[arm] = value
        baseline, candidate = samples["control"], samples["candidate"]
        for key in ("provider", "version", "os", "runtime", "processors", "concurrency", "workersPerHost"):
            if baseline[key] != candidate[key]:
                raise ValueError(f"Pair differs in {key}")
        if index:
            pairs.append((baseline, candidate))
    result = evaluate(pairs, profile, args.smoke)
    (root / "comparison.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(result))
    if result["passesTimingBudget"] is False:
        raise SystemExit("Timing budget missed. Keep the raw evidence.")


if __name__ == "__main__":
    main()
