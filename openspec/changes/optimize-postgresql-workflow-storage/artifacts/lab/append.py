"""Split the two real workflow commits in each PG trace. Excludes result processing."""
import json
import statistics
import sys
from pathlib import Path

for path in sorted(Path(sys.argv[1]).glob("PostgreSql-*/*.json")):
    data = json.loads(path.read_bytes())
    records = [[], []]
    for n in range(data["count"]):
        active = None
        index = 0
        for entry in data["track"]:
            if entry["now"] != n:
                continue
            if entry["sql"].startswith("set local lock_timeout"):
                assert active is None
                active = []
            if active is None:
                continue
            if " CommitAsync " in entry["name"]:
                assert "PostgreSqlWorkflowStore.cs" in entry["name"]
                records[index].append((len(active), sum(active), entry["ms"]))
                active = None
                index += 1
            else:
                active.append(entry["ms"])
        assert index == 2 and active is None
    for kind, group in zip(["start", "fenced"], records):
        commands, work, commits = zip(*group)
        assert len(set(commands)) == 1
        print(path.parent.name, path.stem, kind, commands[0],
              round(statistics.median(work), 4), round(statistics.median(commits), 4))
