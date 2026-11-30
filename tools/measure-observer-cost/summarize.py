"""Report each independent cohort. Use nearest-rank percentiles and aggregate time shares."""
import argparse
import json
import math
from pathlib import Path
from statistics import median


def percentile(values, fraction):
    if not values:
        raise ValueError("No samples")
    return sorted(values)[math.ceil(len(values) * fraction) - 1]


def samples(rows, operation):
    return [s for r in rows for s in r["samples"] if s["Operation"] == operation]


def summarize(folder):
    for path in sorted(folder.glob("*.jsonl")):
        rows = [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]
        if not rows or "observers" not in rows[0]:
            continue
        print(f"\n{folder.name} / {path.stem}")
        print(" observers   repeat p50/p95 ms   % in UPDATE   target terminal+read ms (n)")
        for n in sorted({r["observers"] for r in rows}):
            stalled = [r for r in rows if r["observers"] == n and not r["drainPeers"]]
            repeated = samples(stalled, "repeat")
            times = [s["ElapsedMs"] for s in repeated]
            if repeated[0]["UpdateMs"] is None:
                share = "–"
            else:
                share = f"{100 * sum(s['UpdateMs'] for s in repeated) / sum(times):.1f}"
            terminal = [sum(s["ElapsedMs"] for s in r["samples"]
                            if s["Operation"] in {"terminal", "recipientClaimAndRead"})
                        for r in stalled if r["terminal"] and n > 0]
            completion = f"{percentile(terminal, .95):.1f} ({len(terminal)})" if terminal else "–"
            print(f"{n:10}   {median(times):7.1f}/{percentile(times, .95):6.1f}   {share:>11}   {completion}")
        peers = samples([r for r in rows if r["drainPeers"]], "repeat")
        print(f" mixed ten, repeat append p95 ms: {percentile([s['ElapsedMs'] for s in peers], .95):.1f}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folders", nargs="+", type=Path)
    for directory in parser.parse_args().folders:
        summarize(directory)
