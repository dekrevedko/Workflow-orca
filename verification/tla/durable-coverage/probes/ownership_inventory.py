"""Apply only reviewed ownership-era source changes to frozen D01–D06 test inventories."""
import hashlib
import json
from pathlib import Path
import sys

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[3]
PREFIX = HERE.relative_to(ROOT)
SUCCESSOR_SHA256 = "1b1f16a31bd6845d93132b24103656953bcfa01388ae37566148518c33803dea"


def checked(path, expected):
    data = path.read_bytes().replace(b"\r\n", b"\n")
    if hashlib.sha256(data).hexdigest() != expected:
        raise RuntimeError(f"Reviewed inventory or source changed: {path}")
    return data


SUCCESSOR = json.loads(checked(HERE / "ownership-source-successor.json", SUCCESSOR_SHA256))


def current_suites(case, repo=ROOT):
    """The reviewed project, test filters, case counts and fixture paths are fixed."""
    digest = SUCCESSOR["registries"][case]
    return json.loads(checked(repo / PREFIX / case / "runtime-suites.json", digest))


def current_expectation(relative_path, repo=ROOT):
    """Return the pinned names and verified current source set for one exact suite."""
    path = Path(relative_path).as_posix()
    fixture = json.loads(checked(repo / path, SUCCESSOR["fixtures"][path]))
    case = Path(path).parent.name
    registry = current_suites(case, repo)
    if path != (PREFIX / "D04/expected-process.json").as_posix():
        suite = next(s for s in registry["suites"] if s["expectation"] == path)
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
    print(json.dumps(current_expectation(sys.argv[1])))
