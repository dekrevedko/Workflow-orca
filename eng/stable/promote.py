"""Read-only gates for the one stable release. Never build, tag or publish."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import zipfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools/ephemeral-native-assessment/support_v2"))
from release_gate import validate_jobs

RECORD = ROOT / "docs/releases/1.0.0"
REPO = "dekrevedko/Workflow-orca"
WORKFLOW = ".github/workflows/ephemeral-native-support.yml"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def approval(record, digest):
    path = record / "promotion.json"
    require(re.fullmatch("[a-f0-9]{64}", digest) and sha(path) == digest, "Unapproved promotion record")
    decision = json.loads(path.read_bytes())
    require(decision["version"] == "1.0.0" and decision["decision"] == "approved",
            "Expected approved 1.0.0 decision")
    for name in ("build.json", "SHA256SUMS", "independent-review.md", "release-notes.md"):
        file = record / name
        require(file.read_bytes().strip() and decision["sha256"][name] == sha(file), "Changed " + name)
    build = json.loads((record / "build.json").read_bytes())
    for field in ("source", "tree"):
        require(re.fullmatch("[a-f0-9]{40}", build[field]), "Invalid " + field)
    for field in ("run", "artifact"):
        require(type(build[field]) is int and build[field] > 0, "Invalid " + field)
    require(re.fullmatch("[a-f0-9]{64}", build["archiveSha256"]), "Invalid archive digest")
    return build


def check_origin(build, run, artifact, jobs):
    require(run["id"] == build["run"] and run["repository"]["full_name"] == REPO
            and run["event"] == "workflow_dispatch" and run["path"] == WORKFLOW
            and run["head_branch"] == "master" and run["head_sha"] == build["source"]
            and run["status"] == "completed" and run["conclusion"] == "success"
            and run["run_attempt"] == 1, "Wrong qualification run or attempt")
    require(artifact["id"] == build["artifact"] and artifact["name"] == "orcacore-packages"
            and artifact["expired"] is False and artifact["workflow_run"]["id"] == run["id"]
            and artifact["workflow_run"]["head_sha"] == build["source"]
            and artifact["digest"] == "sha256:" + build["archiveSha256"], "Wrong qualification artifact")
    validate_jobs(jobs)
    for name in ("build + unit tests", "container + integration tests", "pack + clean consumer",
                 "One exact candidate feed"):
        results = [(job["status"], job["conclusion"]) for job in jobs["jobs"]
                   if job["name"].rsplit(" / ", 1)[-1] == name]
        require(results == [("completed", "success")], "Missing or unsuccessful " + name)


def unpack(build, archive, output):
    require(sha(archive) == build["archiveSha256"], "Archive digest mismatch")
    contract = json.loads((ROOT / "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/v1-public-contract.json").read_bytes())
    expected = {p["id"] + ".1.0.0.nupkg" for p in contract["packages"]} | {"SHA256SUMS"}
    with zipfile.ZipFile(archive) as feed:
        require(len(expected) == 13 and sorted(feed.namelist()) == sorted(expected), "Wrong artifact inventory")
        output.mkdir()
        for name in expected:
            (output / name).write_bytes(feed.read(name))


def check_feed(record, output, build, source):
    require(build["source"] == source, "Release tag/source mismatch")
    require((record / "SHA256SUMS").read_bytes() == (output / "SHA256SUMS").read_bytes(),
            "Feed differs from approved manifest")


def api(path):
    return json.loads(subprocess.check_output(["gh", "api", f"repos/{REPO}/actions/{path}"]))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("validate", "download", "registry"))
    args = parser.parse_args()
    env = os.environ
    require(env["GITHUB_REPOSITORY"] == REPO and env["GITHUB_EVENT_NAME"] == "workflow_dispatch"
            and env["GITHUB_REF"] == "refs/heads/master" and env["PACKAGE_VERSION"] == "1.0.0",
            "Only a manual master dispatch may promote 1.0.0")
    build = approval(RECORD, env["PROMOTION_SHA256"])
    source = build["source"]
    subprocess.run(["git", "merge-base", "--is-ancestor", source, env["GITHUB_SHA"]], check=True)
    tree = subprocess.check_output(["git", "rev-parse", source + "^{tree}"], text=True).strip()
    require(tree == build["tree"], "Source tree mismatch")
    if args.mode == "validate":
        print(source)
        return
    packages = Path("packages")
    if args.mode == "download":
        run = f"runs/{build['run']}"
        artifact = f"artifacts/{build['artifact']}"
        check_origin(build, api(run), api(artifact), api(run + "/jobs?per_page=100"))
        archive = Path("qualified-feed.zip")
        with archive.open("xb") as stream:
            subprocess.run(["gh", "api", f"repos/{REPO}/actions/{artifact}/zip"], stdout=stream, check=True)
        unpack(build, archive, packages)
    check_feed(RECORD, packages, build, env["SOURCE_COMMIT"])


if __name__ == "__main__":
    main()
