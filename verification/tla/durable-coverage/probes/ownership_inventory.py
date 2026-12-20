"""Project reviewed source and case changes onto frozen D01–D06 inventories."""
import hashlib
import json
from pathlib import Path
import sys

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[3]
PREFIX = HERE.relative_to(ROOT)
SUCCESSOR_SHA256 = "b317d4746efe25036bd157748305c5ecdff9fe5bbe6bf3d5dfd19747652ba026"


def checked(path, expected):
    data = path.read_bytes().replace(b"\r\n", b"\n")
    if hashlib.sha256(data).hexdigest() != expected:
        raise RuntimeError(f"Reviewed inventory or source changed: {path}")
    return data


SUCCESSOR = json.loads(checked(HERE / "ownership-source-successor.json", SUCCESSOR_SHA256))


def schedule(path):
    matches = [change for change in SUCCESSOR["schedules"] if path in change["fixtures"]]
    if len(matches) > 1:
        raise RuntimeError(f"Duplicate schedule projection: {path}")
    return matches[0] if matches else None


def current_suites(case, repo=ROOT):
    """Keep the original projects and fixture paths. Apply only pinned count and filter changes."""
    digest = SUCCESSOR["registries"][case]
    registry = json.loads(checked(repo / PREFIX / case / "runtime-suites.json", digest))
    for suite in registry["suites"]:
        change = schedule(suite["expectation"])
        if change is None:
            continue
        suite["count"] = change["count"]
        if "selector" in change:
            selector = change["selector"]
            filters = suite["filter"].split("|")
            old = "FullyQualifiedName~" + selector["old"]
            if filters.count(old) != 1:
                raise RuntimeError(f"Wrong predecessor filter: {case}")
            filters[filters.index(old)] = "FullyQualifiedName~" + selector["new"]
            suite["filter"] = "|".join(filters)
    return registry


def current_expectation(relative_path, repo=ROOT):
    """Return the pinned names and verified current source set for one exact suite."""
    path = Path(relative_path).as_posix()
    fixture = json.loads(checked(repo / path, SUCCESSOR["fixtures"][path]))
    case = Path(path).parent.name
    registry = current_suites(case, repo)
    if path != (PREFIX / "D04/expected-process.json").as_posix():
        suite = next(s for s in registry["suites"] if s["expectation"] == path)
        change = schedule(path)
        if change is not None:
            names = fixture["names"]
            if len(names) != fixture["expectedCount"] or len(set(names)) != len(names):
                raise RuntimeError(f"Wrong predecessor inventory: {path}")
            for old, successors in change["replacements"].items():
                if names.count(old) != 1 or not successors:
                    raise RuntimeError(f"Missing required case: {old}")
                names.remove(old)
                names.extend(successors)
            names.extend(change["additions"])
            fixture["expectedCount"] = change["count"]
        if suite["count"] != len(set(fixture["names"])) or len(fixture["names"]) != suite["count"]:
            raise RuntimeError(f"Different runtime case inventory: {path}")

    def reviewed(source, historical):
        change = SUCCESSOR["replacements"].get(source)
        if change is not None:
            if historical != change["historical"]:
                raise RuntimeError(f"Wrong predecessor: {source}")
            historical = change["current"]
        checked(repo / source, historical)
        return historical

    if "sourceTestPath" in fixture:
        fixture["sourceTestSha256"] = reviewed(fixture["sourceTestPath"], fixture["sourceTestSha256"])
    for row in fixture.get("sourceInputs", []):
        row["sha256"] = reviewed(row["path"], row["sha256"])
    for source, entry in SUCCESSOR["additionalInputs"].items():
        if path in entry["fixtures"]:
            checked(repo / source, entry["sha256"])
            fixture["sourceInputs"].append({"path": source, "sha256": entry["sha256"]})
    fixture["successorSha256"] = SUCCESSOR_SHA256
    return fixture


if __name__ == "__main__":
    result = current_suites(sys.argv[2]) if sys.argv[1] == "--suites" else current_expectation(sys.argv[1])
    print(json.dumps(result))
