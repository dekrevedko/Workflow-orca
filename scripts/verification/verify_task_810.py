#!/usr/bin/env python3
"""Bind the reviewed Task 8.10 catalog to passing cases from the normal CI lanes."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
CRITERIA = (
    {f"AC-{index}" for index in range(606, 619)}
    | {"AC-321", "AC-528", "DR-AC-008"}
    | {f"JS-AC-{index:03d}" for index in range(1, 19)}
)
CATALOG = Path("openspec/changes/reshape-developer-facing-interfaces/artifacts/task-8-10-cases.json")
PACKED_JOURNEYS = (
    "Packed DAG verified: dependent output 42 and cancelled child.",
    "Packed companion verified: valid terminal report and trusted stop for stale UID and nonterminal reports.",
)
ASSEMBLIES = {
    "unit": (
        "OrcaCore.DeveloperSurface.Guards",
        "OrcaCore.Engine.Durable.Tests",
        "OrcaCore.Hosting.Tests",
    ),
    "providers": ("OrcaCore.Providers.PostgreSql.Tests", "OrcaCore.Providers.SqlServer.Tests"),
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def verify_receipt(path, commit, tree):
    receipt = read_json(path)
    require((receipt["sourceRevision"], receipt["sourceTree"]) == (commit, tree),
            f"{path} does not attest to checkout {commit} tree {tree}")
    run_id = os.getenv("GITHUB_RUN_ID")
    if run_id:
        require(receipt["expectedCheckout"] == commit and receipt["workflowRunId"] == run_id,
                f"{path} was produced for a different GitHub checkout or workflow run")


def required_cases(manifest):
    criteria = manifest["criteria"]
    cases = manifest["cases"]
    controls = manifest["controls"]
    require(set(criteria) == CRITERIA, "the manifest must cover the exact 34 criteria")
    require(all(keys and len(keys) == len(set(keys)) for keys in criteria.values()),
            "each criterion requires a nonempty list of distinct case names")
    require(set(controls) == {"compiled-combined-attribute", "compiled-standalone-attribute"},
            "both compiled attribute forms must be exercised")
    require(({key for keys in criteria.values() for key in keys} | set(controls)) == set(cases),
            "the manifest has missing or unreferenced case definitions")
    required = set()
    for key, case in cases.items():
        lane = case["lane"]
        cls = case["class"]
        assembly = next((identity for identity in ASSEMBLIES[lane] if cls.startswith(identity + ".")), None)
        require(assembly, f"{key} must name a test in the expected CI lane")
        rows = case.get("rows", [""])
        require(rows and len(rows) == len(set(rows)), f"{key} requires distinct, exact test rows")
        for row in rows:
            identity = (lane, assembly, cls, case["method"], row)
            require(identity not in required, f"{key} repeats result identity {identity}")
            required.add(identity)
    return required


def passed_cases(report, lane, required):
    root = ET.parse(report).getroot()
    definitions = {}
    for node in root.findall("./t:TestDefinitions/t:UnitTest", NS):
        execution = node.find("t:Execution", NS)
        method = node.find("t:TestMethod", NS)
        if execution is None or method is None:
            continue
        code_base = method.get("codeBase", "").replace("\\", "/")
        assembly = Path(code_base).stem
        cls, name = method.get("className"), method.get("name")
        display = node.get("name", "")
        prefix = f"{cls}.{name}"
        if not display.startswith(prefix):
            continue
        identity = (lane, assembly, cls, name, display[len(prefix):])
        if identity in required:
            key = (node.get("id"), execution.get("id"))
            require(all(key) and key not in definitions, f"{report} has an invalid test definition for {identity}")
            definitions[key] = (identity, display)
    seen = set()
    for result in root.findall("./t:Results/t:UnitTestResult", NS):
        key = (result.get("testId"), result.get("executionId"))
        if key not in definitions:
            continue
        identity, display = definitions[key]
        require(key not in seen and result.get("testName") == display, f"{report} mismatches case {identity}")
        require(result.get("outcome") == "Passed", f"{report} did not pass {identity}: {result.get('outcome')}")
        seen.add(key)
        yield identity
    require(seen == set(definitions), f"{report} lists an acceptance test without a result")


def verify(root, unit, providers, packages_receipt, packed_consumer_log, commit, tree):
    manifest = read_json(root / CATALOG)
    required = required_cases(manifest)
    passed = set()
    for lane, directory, filename in (
        ("unit", unit, "ci-checkout.json"),
        ("providers", providers, "ci-providers-checkout.json"),
    ):
        verify_receipt(directory / ".codex-run" / filename, commit, tree)
        for report in sorted((directory / "TestResults").rglob("*.trx")):
            passed.update(passed_cases(report, lane, required))
    missing = required - passed
    require(not missing, "missing compiled passing cases:\n" +
            "\n".join(f"  {lane}: {cls}.{method}{row}" for lane, _, cls, method, row in sorted(missing)))
    verify_receipt(packages_receipt, commit, tree)
    lines = packed_consumer_log.read_text(encoding="utf-8-sig").splitlines()
    for marker in PACKED_JOURNEYS:
        require(lines.count(marker) == 1, f"the package lane did not report exactly one completion for: {marker}")
    return len(required)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--unit", type=Path, required=True)
    parser.add_argument("--providers", type=Path, required=True)
    parser.add_argument("--packages-receipt", type=Path, required=True)
    parser.add_argument("--packed-consumer-log", type=Path, required=True)
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[2]
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
    tree = subprocess.check_output(["git", "rev-parse", "HEAD^{tree}"], cwd=root, text=True).strip()
    rows = verify(root, args.unit, args.providers, args.packages_receipt, args.packed_consumer_log, commit, tree)
    print(f"Task 8.10 passed: {len(CRITERIA)} criteria, {rows} compiled test rows and both packed journeys at {commit} ({tree}).")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, TypeError, OSError, ET.ParseError) as error:
        print(f"Task 8.10 verification failed: {error}", file=sys.stderr)
        sys.exit(1)
