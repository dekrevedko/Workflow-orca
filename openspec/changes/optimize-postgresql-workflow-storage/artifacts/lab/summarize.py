"""Reduce instrumented cells without treating activity counts as wire trips."""
import json, sys, math, statistics, hashlib
from pathlib import Path

def cell(path):
    raw = path.read_bytes()
    data = json.loads(raw)
    n = data["count"]
    assert data["verified"] == n + 3 and len(data["times"]) == len(data["outputs"]) == n
    commands = [row for row in data["track"] if " Execute" in row["name"]]
    commits = [row["ms"] for row in data["track"] if " Commit" in row["name"]]
    def stats(values):
        return [round(statistics.median(values), 4), round(sorted(values)[math.ceil(len(values)*.95)-1], 4)] if values else []
    return dict(rawSha256=hashlib.sha256(raw).hexdigest(), starts=n, verified=data["verified"],
                execute=len(commands)/n, wire=data["wire"], writes=data["writes"],
                handle=stats(data["times"]), output=stats(data["outputs"]), commit=stats(commits),
                cold=data["cold"], cpuMs=data["cpuMs"], allocated=data["allocated"],
                server={k: round(sum(row[k] for row in data["rows"]), 3)
                        for k in ("calls","reads","compiles","compileUs","us","cpu")},
                samplesMs=data["times"], outputsMs=data["outputs"])

if __name__ == "__main__":
    files = sorted(Path(sys.argv[1]).glob("*-*/*.json"))
    assert len(files) == 8
    print(json.dumps({f.parent.name + "/" + f.stem:cell(f) for f in files}, indent=2))
