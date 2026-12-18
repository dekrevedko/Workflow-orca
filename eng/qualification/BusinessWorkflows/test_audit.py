"""Apply negative controls to a copy of the real event ledger in memory."""
import argparse
import copy
import json
from pathlib import Path

from audit import check_invoices, check_load, check_rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    args = parser.parse_args()
    lines = (args.run / "run.log").read_text(encoding="utf-8-sig").splitlines()
    rows = [json.loads(line[9:]) for line in lines if line.startswith("BUSINESS ")]
    minutes = rows[0]["minutes"]
    engine = rows[0].get("engine")
    minimum = rows[0]["minimum" if engine else "batches"]

    load = rows[0]["stage"] == "load-start"

    def check(data):
        if load:
            check_load(data, engine, minimum, minutes)
        elif engine:
            check_invoices(data, engine, minimum, minutes)
        else:
            check_rows(data, minimum, minutes)

    check(rows)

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
    if engine:
        controls = {
            "missing invoice": lambda data: data.pop(1),
            "duplicate invoice": edit("invoice", "id", 2, id=1),
            "lost line": edit("invoice", "Checked", 11),
            "dropped pair": edit("invoice", "Entries", 22),
            "unbalanced journal": edit("invoice", "Credits", 0),
            "wrong amount": edit("invoice", "Total", 1560, id=2),
            "missed variance": edit("invoice", "Variances", 0, id=3),
            "wrong routing": edit("invoice", "Route", "dispute", id=1),
            "skipped retry": edit("invoice", "Attempt", 1, id=1),
            "skipped term": edit("invoice", "Cycles", 2, id=4),
            "dropped evidence": edit("invoice", "Missing", 0, id=4),
            "hold bypass": edit("invoice", "Outcome", "matched", id=4),
            "protection": edit("invoice", "Protected", engine == "Ephemeral"),
            "restart": edit("batch", "pid", -1),
            "elapsed": edit("batch", "elapsed", 0),
            "truncated": lambda data: data.pop()
        }
        if load:
            del controls["elapsed"]
            controls.update({
                "restart": edit("closed", "pid", -1),
                "wrong recovery": edit("opening", "phase", "ramp", phase="recovery"),
                "wrong ramp": edit("opening", "limit", 8, limit=16),
                "truncated timings": edit("timings", "timings", []),
                "bad elapsed": edit("timings", "ticks", 0),
                "overlapping serial requests": edit("timings", "timings", [
                    dict(id=i, start=0, end=1) for i in range(1, 5)]),
                "crossed samples": edit("timings", "timings", [
                    dict(id=1, start=i, end=i + 1) for i in range(4)]),
            })
        if engine == "Ephemeral":
            for field in ("cancelled", "wait", "attempt", "deadline"):
                controls[field] = edit("waits", field, "Completed")
        else:
            controls["missing publication"] = edit("invoice", "eventId", None)
            controls["duplicate publication"] = edit("invoice", "eventId", next(r["eventId"] for r in rows if r.get("id") == 1), id=2)
            controls["leaked units"] = edit("released", "ReservedUnits", 1)
            controls["queued request"] = edit("released", "QueuedRequestCount", 1)
            if engine == "Durable":
                controls["lost signoff"] = edit("signoffs", "count", 1) if load else edit("batch", "signoffs", 1)
                controls["wrong period"] = edit("rollover", "period", 1)
                controls["missing cancellation"] = edit("rollover", "cancelled", False)
    for name, mutate in controls.items():
        changed = [copy.copy(row) for row in rows]
        mutate(changed)
        try:
            check(changed)
        except ValueError:
            continue
        raise RuntimeError(f"Accepted corrupted ledger with {name}")
    print(f"Rejected all {len(controls)} altered ledgers.")


if __name__ == "__main__":
    main()
