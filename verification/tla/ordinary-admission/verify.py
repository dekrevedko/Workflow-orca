"""Run the bounded model and verify named counterexamples in private copies."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess

HERE = Path(__file__).resolve().parent
MODULE = "OrdinaryAdmission"
MODEL = (HERE / f"{MODULE}.tla").read_text(encoding="utf-8")

# Each replacement is confined to one action. A tool failure or unrelated
# counterexample must never count as a successful negative control.
CONTROLS = [
    ("partial", "distributed", "Decide", "IF committed THEN d ELSE 0", "0", "StepSafety"),
    ("double-charge", "local", "Replay", "UNCHANGED vars",
     "charges' = [charges EXCEPT ![d] = @ + 1]\n"
     "    /\\ UNCHANGED <<phase, slot, window, journal, writers, entered, horizon>>", "Accounting"),
    ("lost-confirmation-window", "local", "Resolve", "IF ~Distributed", "IF FALSE", "StepSafety"),
    ("replay-entry", "distributed", "Replay", "UNCHANGED vars",
     "journal[d] = \"Yes\" /\\ phase[d] = \"Withdrawn\"\n"
     "    /\\ entered' = entered \\cup {d}\n"
     "    /\\ UNCHANGED <<phase, slot, window, journal, charges, writers, horizon>>", "StepSafety"),
    ("stale-writer", "distributed", "Release", "writers \\ {d}", "writers", "Authority"),
    ("early-free", "local", "Fence", "UNCHANGED <<slot, window, journal, charges, entered, horizon>>",
     "slot' = [slot EXCEPT ![Scope(d)] = 0]\n"
     "    /\\ UNCHANGED <<window, journal, charges, entered, horizon>>", "Conservation"),
    ("late-renewal", "distributed", "Activity", '{"Running", "Requested"}',
     '{"Running", "Requested", "Fenced"}', "StepSafety"),
    ("stale-return", "distributed", "Late",
     "IF slot[Scope(d)] = d THEN [slot EXCEPT ![Scope(d)] = 0] ELSE slot",
     "[slot EXCEPT ![Scope(d)] = 0]", "Conservation"),
    ("lost-wake", "local", "Reserve", "Selectable(d)", 'phase[d] = "Due"', "Progress"),
]


def run(args, label, scope, source, expected=None):
    root = args.output / label
    root.mkdir(parents=True, exist_ok=False)
    (root / f"{MODULE}.tla").write_text(source, encoding="utf-8")
    config = f"{scope}.cfg"
    (root / config).write_bytes((HERE / config).read_bytes())
    command = [args.java, "-XX:+UseParallelGC", "-Xmx1024m", "-cp", str(args.jar),
               "tlc2.TLC", "-workers", "1", "-config", config, f"{MODULE}.tla"]
    result = subprocess.run(command, cwd=root, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            text=True, encoding="utf-8", errors="replace", timeout=180)
    log = result.stdout
    (root / "tlc.log").write_text(log, encoding="utf-8")
    if expected is None:
        match = re.search(r"(?m)^\d+ states generated, (\d+) distinct states found, 0 states left on queue", log)
        if result.returncode or not match or "No error has been found" not in log:
            raise RuntimeError(f"{label} did not complete successfully. See {root}")
        print(f"{scope} passed with {match[1]} distinct states")
        return
    if expected == "Progress":
        message = "Temporal properties were violated"
    elif expected == "StepSafety":
        message = "Action property StepSafety is violated"
    else:
        message = f"Invariant {expected} is violated"
    if not result.returncode or message not in log or "State 1:" not in log:
        raise RuntimeError(f"{label} did not expose {expected}. See {root}")
    print(f"{label} exposed {expected}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--java", required=True)
    parser.add_argument("--jar", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True, help="Fresh directory for logs and private models")
    args = parser.parse_args()
    args.jar = args.jar.resolve()
    pin = json.loads((HERE.parent / "toolchain.json").read_text(encoding="utf-8"))
    if hashlib.sha256(args.jar.read_bytes()).hexdigest() != pin["tlc"]["sha256"]:
        raise RuntimeError("Expected the repository-pinned TLC jar")
    for scope in ("local", "distributed"):
        run(args, scope, scope, MODEL)
    for label, scope, action, before, after, expected in CONTROLS:
        start = MODEL.index("\n" + action + "(")
        end = MODEL.index("\n\n", start)
        block = MODEL[start:end]
        if block.count(before) != 1:
            raise RuntimeError(f"Review the mutation for {label}")
        mutant = MODEL[:start] + block.replace(before, after) + MODEL[end:]
        run(args, label, scope, mutant, expected)


if __name__ == "__main__":
    main()
