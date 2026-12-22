"""Offline exact-revision two-host barriers and retained-history / active-pressure experiment."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import zipfile

HERE = Path(__file__).resolve().parent
ROOT = Path.cwd().resolve()
IMAGES = {
    "PostgreSql": ("postgres:17-alpine", "dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4"),
    "SqlServer": ("mcr.microsoft.com/mssql/server:2022-latest", "e07b9699a2b749969f19d86563ceeea22bd3a69f7f1db85a8d1ac4bdaf0c6f56")
}

def cmd(*args, cwd=ROOT):
    return subprocess.check_output(args, cwd=cwd, text=True).strip()

def export(dest, revision, overlay):
    template = "eng/qualification/ContinuationScheduling/Grouping/Grouping.csproj.in"
    archive = subprocess.check_output(["git", "archive", "--format=zip", revision, "--",
        "src", "Directory.Build.props", "Directory.Packages.props", "global.json",
        "README.md", "LICENSE", template])
    with zipfile.ZipFile(io.BytesIO(archive)) as z:
        z.extractall(dest)
    changes = {}
    if overlay:
        for args in (["diff", "--name-only", "-z", revision], ["ls-files", "-z", "--others", "--exclude-standard"]):
            for name in subprocess.check_output(["git", *args, "--", "src"]).decode("utf-8").split("\0"):
                if not name:
                    continue
                current = ROOT/name
                if not current.is_file():
                    raise ValueError("Source removal requires a committed revision: " + name)
                (dest/name).parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(current, dest/name)
                changes[name] = digest(dest/name)
    lab = dest / "StorageLab"
    lab.mkdir()
    shutil.copyfile(dest/template, lab/"StorageLab.csproj")
    for name in ("StorageLab.cs", "StoragePressure.cs"):
        shutil.copyfile(HERE/name, lab/name)
    # Observation only, in the private export. Record payload character counts at the
    # actual event decoder, including events the provider may discard before returning.
    codec = dest / "src/OrcaCore.Runtime.Protocol/Serialization/WorkflowEventCodec.cs"
    original = codec.read_text(encoding="utf-8-sig")
    start = "        return EntriesByEventType.TryGetValue(eventType, out var entry)"
    end = "\n    }\n\n    private static WorkflowEventCodecEntry FindEntry"
    if original.count(start) != 1 or original.count(end) != 1:
        raise ValueError("Review the candidate event decoder before adding the counter.")
    modified = original.replace(start, start.replace("return ", "var decoded = ")).replace(end, """
        if (AppDomain.CurrentDomain.GetData("storage_payload") is Action<Guid, int> observe)
            observe(decoded.InstanceId.Value, payload.Length);
        return decoded;""" + end)
    codec.write_text(modified, encoding="utf-8")
    return changes, dict(codec=digest(codec), **{item.name:digest(item) for item in lab.iterdir()})

def digest(file):
    return hashlib.sha256(file.read_bytes()).hexdigest()

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("provider", choices=IMAGES)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--suite", choices=["pairs","pressure","scope","all"], default="all")
    parser.add_argument("--smoke", action="store_true")
    parser.add_argument("--working-overlay", action="store_true", help="Smoke only. Also copy uncommitted src files.")
    parser.add_argument("--build-only", action="store_true")
    a = parser.parse_args()
    dest = a.output.resolve()
    if dest.exists() or dest.is_relative_to(ROOT):
        parser.error("Choose a new external output directory.")
    revision = cmd("git","rev-parse","--verify","--end-of-options",a.revision+"^{commit}")
    if a.working_overlay and (not a.smoke or revision != cmd("git","rev-parse","HEAD")):
        parser.error("Use --working-overlay only with --smoke at HEAD.")
    os.environ["DOTNET_PROCESSOR_COUNT"] = "2" if a.smoke else "3"
    os.environ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    os.environ["UseSharedCompilation"] = "false"
    os.environ["MSBUILDDISABLENODEREUSE"] = "1"
    dest.mkdir(parents=True)
    changes, sources = export(dest, revision, a.working_overlay)
    image, required = IMAGES[a.provider]
    actual = cmd("docker","image","inspect",image,"--format","{{.Id}}")
    if actual != "sha256:"+required:
        raise RuntimeError(f"Recheck {image} digest. Protocol requires sha256:{required}.")
    manifest = dict(revision=revision, gitTree=cmd("git","rev-parse",revision+"^{tree}"),
        source="scratch-overlay" if a.working_overlay else "git-archive", overlay=changes,
        hashes=sources, runner=digest(Path(__file__)), image=image, imageId=actual,
        sdk=cmd("dotnet","--version",cwd=dest), processors=int(os.environ["DOTNET_PROCESSOR_COUNT"]),
        provider=a.provider, suite=a.suite, smoke=a.smoke)
    (dest/"manifest.json").write_text(json.dumps(manifest,indent=2),encoding="utf-8")
    if manifest["sdk"] != "10.0.403":
        raise RuntimeError("Protocol requires .NET SDK 10.0.403.")
    with (dest/"build.log").open("w") as f:
        subprocess.run(["dotnet","build","StorageLab","-c","Release","-m:2"],
                       cwd=dest,stdout=f,stderr=subprocess.STDOUT,check=True)
    if a.build_only:
        return
    rows = []
    with (dest/"run.log").open("w",encoding="utf-8") as log:
        with subprocess.Popen(["dotnet","StorageLab/bin/Release/net10.0/OrcaCore.ProviderCertification.dll",
                a.provider,a.suite,"smoke" if a.smoke else "protocol"],
                cwd=dest,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,text=True) as proc:
            for line in proc.stdout:
                log.write(line)
                log.flush()
                if line.startswith("LAB "):
                    row = json.loads(line[4:])
                    rows.append(row)
                    (dest/"results.json").write_text(json.dumps(rows,indent=2),encoding="utf-8")
                    print(row["name"],row["round"],row.get("error","ok"),flush=True)
    if proc.returncode or not rows or any("error" in row for row in rows):
        raise SystemExit("One or more trials failed. See run.log and results.json in " + str(dest))

if __name__ == "__main__":
    main()
