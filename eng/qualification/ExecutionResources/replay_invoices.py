"""Run the unpaced six-batch #76 control against a local package feed."""

import argparse
import json
from pathlib import Path
import subprocess
from build_consumer import HERE, ROOT, build, destination


REVISION = "76fa666dd80801afac6cfce0fce7ffb1ebf63988"
SAMPLE = "samples/OrcaCore.BusinessWorkflows"


def original(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("output", type=Path, help="New directory outside the checkout")
    parser.add_argument("--version", default="0.0.0-phase0")
    options = parser.parse_args()
    feed, out = destination(options.feed, options.output, options.version)
    files = original("ls-tree", "-r", "--name-only", REVISION, "--", SAMPLE).decode().splitlines()
    for name in files:
        if name.endswith(".cs"):
            (out / Path(name).name).write_bytes(original("show", f"{REVISION}:{name}"))
    (out / "Pilot.csproj").write_bytes(
        original("show", f"{REVISION}:eng/qualification/BusinessWorkflows/Pilot.csproj"))
    subprocess.run(["git", "apply", "--no-index", "--unidiff-zero", HERE / "invoice76.patch"],
                   cwd=out, check=True)
    env = build("Pilot", feed, out, options.version)
    log = out / "invoices.log"
    with log.open("w", encoding="utf-8") as stream:
        subprocess.run(["dotnet", "bin/Release/net10.0/Pilot.dll", "Dag", "6", "0"],
                       cwd=out, env=env, stdout=stream, stderr=subprocess.STDOUT, check=True)
    rows = [json.loads(line[9:]) for line in log.read_text(encoding="utf-8").splitlines()
            if line.startswith("BUSINESS {")]
    check(rows)
    print(f"Six batches passed. Raw results in {log}")


def check(rows):
    def stage(name):
        return [row for row in rows if row["stage"] == name]

    invoices = stage("invoice")
    if (len(invoices) != 24 or {row["id"] for row in invoices} != set(range(1, 25))
            or len({row["eventId"] for row in invoices}) != 24
            or [row["batch"] for row in stage("batch")] != list(range(1, 7))
            or [row["id"] for row in stage("independent")] != list(range(1, 25, 4))
            or not stage("drain") or stage("drain")[-1]["counts"] != [0, 0, 0, 0, 78]
            or not stage("released") or not stage("passed")):
        raise RuntimeError("Missing, repeated or undrained invoice work")


if __name__ == "__main__":
    main()
