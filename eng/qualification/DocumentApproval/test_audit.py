"""Apply negative controls to a copy of the real event ledger in memory."""
import argparse
import copy
import json
from pathlib import Path

from audit import check_rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    args = parser.parse_args()
    lines = (args.run / "run.log").read_text(encoding="utf-8-sig").splitlines()
    rows = [json.loads(line[9:]) for line in lines if line.startswith("DOCUMENT ")]
    minimum, minutes = rows[0]["batches"], rows[0]["minutes"]
    check_rows(rows, minimum, minutes)

    def edit(stage, key, value, **match):
        def apply(data):
            row = next(r for r in data if r["stage"] == stage and all(r[k] == v for k, v in match.items()))
            row[key] = value
        return apply

    controls = {
        "missing review": lambda data: data.pop(1),
        "misrouted response": edit("review", "response", "other-document"),
        "duplicate callback credited": edit("review", "duplicate", False),
        "unrecovered request": edit("review", "attempts", 1, role="manager", id=1),
        "replay created a second run": edit("joined", "replay", False),
        "partial DAG": edit("joined", "nodes", 3),
        "compliance bypass": edit("decision", "outcome", "approved", id=3),
        "lost acknowledgement untested": edit("decision", "deliveries", 1, id=1),
        "unexpected extra attempt": edit("decision", "deliveries", 2, id=2),
        "cross-batch fan-out": edit("subscriber", "eventId", "close-0"),
        "subscriber order": edit("subscriber", "subscriber", "notifications"),
        "wrong subscriber output": edit("subscriber", "summary", "other"),
        "lost subscription": edit("batch", "targets", 1),
        "restart": edit("batch", "pid", -1),
        "truncated": lambda data: data.pop(),
        "elapsed": edit("passed", "seconds", 0)
    }
    for name, mutate in controls.items():
        changed = copy.deepcopy(rows)
        mutate(changed)
        try:
            check_rows(changed, minimum, minutes)
        except ValueError:
            continue
        raise RuntimeError(f"Accepted corrupted ledger with {name}")
    print(f"Rejected all {len(controls)} altered ledgers.")


if __name__ == "__main__":
    main()
