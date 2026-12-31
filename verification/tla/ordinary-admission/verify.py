"""Run the bounded model and verify named counterexamples in private copies."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess

HERE = Path(__file__).resolve().parent
MODULES = {"local": "OrdinaryAdmission", "distributed": "OrdinaryAdmission", "confirmation": "LocalConfirmation"}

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
    ("expiry-included", "confirmation", "Check", "now < sampled[d]", "now <= sampled[d]", "EntrySafety"),
    ("expired-refund", "confirmation", "Confirm", "IF committed THEN 1",
     "IF committed /\\ now < sampled[d] + Validity THEN 1", "Reservation"),
    ("replay-extension", "confirmation", "Replay", "UNCHANGED vars",
     "nextStart' = now + Interval\n"
     "    /\\ UNCHANGED <<now, phase, id, slot, sampled, observed, charges, entered, allowed>>", "Window"),
    ("ignore-refusal", "confirmation", "Recheck", "IF allow", "IF TRUE", "Window"),
    ("ignore-rate", "confirmation", "Recheck", "now >= nextStart", "TRUE", "Window"),
    ("reuse-old-policy", "confirmation", "Recheck", "![2] = now", "![2] = sampled[1]", "Window"),
    ("drop-recheck", "confirmation", "Check", 'ELSE "Recheck"', 'ELSE "Done"', "EntrySafety"),
]


def run(args, label, scope, source, expected=None):
    module = MODULES[scope]
    root = args.output / label
    root.mkdir(parents=True, exist_ok=False)
    (root / f"{module}.tla").write_text(source, encoding="utf-8")
    config = f"{scope}.cfg"
    (root / config).write_bytes((HERE / config).read_bytes())
    command = [args.java, "-XX:+UseParallelGC", "-Xmx1024m", "-cp", str(args.jar),
               "tlc2.TLC", "-workers", "1", "-config", config, f"{module}.tla"]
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
    elif expected in ("StepSafety", "EntrySafety"):
        message = f"Action property {expected} is violated"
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
    models = {key: (HERE / f"{name}.tla").read_text(encoding="utf-8") for key, name in MODULES.items()}
    for scope, model in models.items():
        run(args, scope, scope, model)
    for label, scope, action, before, after, expected in CONTROLS:
        model = models[scope]
        start = model.index("\n" + action + "(")
        end = model.index("\n\n", start)
        block = model[start:end]
        if block.count(before) != 1:
            raise RuntimeError(f"Review the mutation for {label}")
        mutant = model[:start] + block.replace(before, after) + model[end:]
        run(args, label, scope, mutant, expected)


if __name__ == "__main__":
    main()
