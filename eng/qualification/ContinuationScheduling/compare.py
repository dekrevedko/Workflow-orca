"""Compare pinned source exports with disposable databases. Run from the repository root."""
import argparse
import io
import json
import math
import os
from pathlib import Path
import subprocess
import zipfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
BASE = "e3cbc5980d5c5ed810179cfc6893f2f5dd58e233"
CANDIDATE = "cd2b955470eeb120d7f77e6f313aaafbe51d845a"
SAMPLE = "76fa666dd80801afac6cfce0fce7ffb1ebf63988"
INVOICES = "samples/OrcaCore.BusinessWorkflows"
PROFILES = ("0/5/delay/1/1", "11500/5/delay/1/1", "11500/3/delay/1/1",
            "11500/5/zero/1/1", "11500/5/delay/1/1", "6000/5/delay/2/6")


def export(dest, revision, *paths):
    data = subprocess.check_output(["git", "archive", "--format=zip", revision, "--", *paths], cwd=ROOT)
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        archive.extractall(dest)


def prepare(dest, revision, probes):
    export(dest, revision, "src", "Directory.Build.props", "Directory.Packages.props",
           "global.json", "README.md", "LICENSE")
    for probe in probes:
        if probe == "Invoice":
            export(dest, SAMPLE, INVOICES)
            pilot = dest / INVOICES / "InvoicePilot.cs"
            text = pilot.read_text(encoding="utf-8")
            anchor = "builder.Services.AddSingleton<IWorkflowEventDispatcher>(receipts)"
            if text.count(anchor) != 1:
                raise ValueError("Expected a single invoice event dispatcher")
            pilot.write_text(text.replace(anchor, anchor + ".AddOrcaCoreEventWriter(InvoiceWorkflows.Posted)"),
                             encoding="utf-8")
            continue
        folder = dest / probe
        folder.mkdir()
        (folder / "Program.cs").write_bytes((HERE / (probe + ".cs")).read_bytes())
        packages = ["Microsoft.Extensions.Hosting", "Testcontainers.PostgreSql", "Npgsql"]
        projects = ["OrcaCore.Durable.Hosting", "OrcaCore.Providers.PostgreSql"]
        if probe == "Mixed":
            packages.append("Testcontainers.MsSql")
            projects.append("OrcaCore.Providers.SqlServer")
        refs = [f'<PackageReference Include="{p}" />' for p in packages]
        refs += [f'<ProjectReference Include="../src/{p}/{p}.csproj" />' for p in projects]
        (folder / (probe + ".csproj")).write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
            '</PropertyGroup><ItemGroup>' + "".join(refs) + '</ItemGroup></Project>', encoding="utf-8")


def invoke(root, name, *args):
    log = root / (name + ".log")
    print(name, flush=True)
    with log.open("xb") as stream:
        subprocess.run(["dotnet", *args], cwd=root, check=True, stdout=stream, stderr=subprocess.STDOUT)
    return log.read_text(encoding="utf-8-sig").splitlines()


def rows(lines, prefix):
    return [json.loads(line[len(prefix):]) for line in lines if line.startswith(prefix)]


def percentiles(values):
    ordered = sorted(values)
    return [round(ordered[math.ceil(q * len(ordered)) - 1]) for q in (0.50, 0.95)] if ordered else []


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="Fresh directory under your scratch root")
    parser.add_argument("--probes", nargs="+", choices=["Retry", "Load", "Mixed", "Invoice"],
                        default=["Retry", "Load", "Mixed", "Invoice"])
    parser.add_argument("--build-only", action="store_true")
    args = parser.parse_args()
    os.environ["DOTNET_PROCESSOR_COUNT"] = "5"
    root = args.output.resolve()
    root.mkdir(parents=True, exist_ok=False)
    for flavor, revision in [("baseline", BASE), ("candidate", CANDIDATE)]:
        prepare(root / flavor, revision, args.probes)
    for probe in args.probes:
        for flavor in ("baseline", "candidate"):
            project = root / flavor / (INVOICES if probe == "Invoice" else probe)
            extra = ["-p:WarningsNotAsErrors=CS8602"] if probe == "Invoice" else []
            invoke(root, flavor + "-" + probe + "-build", "build", str(project), "-c", "Release", *extra)
            if args.build_only or probe == "Mixed":
                continue
            params = {"Retry": PROFILES, "Load": (), "Invoice": ("Dag", "6", "0")}[probe]
            lines = invoke(root, flavor + "-" + probe, "run", "--project", str(project),
                           "--no-build", "-c", "Release", *extra, "--", *params)
            if probe == "Retry":
                cases = rows(lines, "DATA ")
                good = sum(r["ok"] and r["identity"] and r["attempts"] == 2 and
                           r["terminal"] == 1 and r["blockEntries"] == 1 for r in cases)
                times = [r["secondMs"] for r in cases if r["secondMs"] is not None]
                print(good, "passed of", len(cases), "second entries", len(times), percentiles(times))
                contested = [r for r in cases if int(r["spec"].split("/", 1)[0]) > 0]
                early = sum(r["secondBeforeRelease"] for r in contested)
                print(early, "second entries before blocker release of", len(contested), "contested")
                if len(cases) != 11 or len(contested) != 10 or (flavor == "candidate" and good != 11):
                    raise ValueError("Unexpected retry results")
                if flavor == "candidate" and early != len(contested):
                    raise ValueError("Contested retry failed to enter before blocker release")
            if probe == "Load":
                loads = rows(lines, "PERF ")
                if len(loads) != 2 or any(r["remaining"] for r in loads):
                    raise ValueError("Incomplete load or unsettled claims")
                for r in loads:
                    print("outage", r["outage"], "requests", r["Requests"], "entry", percentiles(r["entry"]),
                          "age", percentiles(r["Age"]), "CPU ms", r["cpuMs"])
            if probe == "Invoice":
                results = rows(lines, "BUSINESS ")
                if (sum(r["stage"] == "invoice" for r in results) != 24 or results[-1]["stage"] != "passed"
                        or not any(r["stage"] == "released" and r["ReservedUnits"] == r["QueuedRequestCount"] == 0
                                   for r in results)):
                    raise ValueError("Incomplete invoices or unreleased capacity")
        if probe == "Mixed" and not args.build_only:
            for provider in ("PostgreSql", "SqlServer"):
                lines = invoke(root, "mixed-" + provider, "candidate/Mixed/bin/Release/net10.0/Mixed.dll",
                               "series", provider)
                if len(rows(lines, "PASS ")) != 3:
                    raise ValueError("Missing handover case")


if __name__ == "__main__":
    main()
