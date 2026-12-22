"""Compare negotiated one-row and grouped continuation reads in one source export."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess

from compare import HERE, ROOT, export, invoke, rows

PROVIDERS = ("InMemory", "PostgreSql", "SqlServer")
MODES = ("disabled", "grouped")


def prepare(root, revision):
    export(root, revision, "src", "Directory.Build.props", "Directory.Packages.props",
           "global.json", "README.md", "LICENSE")
    project = root / "Grouping"
    project.mkdir()
    hashes = {}
    for name in ("Grouping.csproj.in", "Program.cs", "ContinuationMeter.cs"):
        source = (HERE / "Grouping" / name).read_bytes()
        hashes[name] = hashlib.sha256(source).hexdigest()
        (project / name.removesuffix(".in")).write_bytes(source)

    # Both modes count one visit at the same point, including completed revisits.
    pump = root / "src/OrcaCore.Engine.Durable/Driver/DurableContinuationPump.cs"
    anchor = "var before = await aggregateLoader.LoadAsync(instanceId, cancellationToken).ConfigureAwait(false);"
    text = pump.read_text(encoding="utf-8")
    if text.count(anchor) != 1:
        raise ValueError("Recheck the continuation visit instrumentation against this revision")
    text = text.replace(anchor, anchor + "\n            VisitCounter.Record(before.Status);")
    text += """
internal static class VisitCounter
{
    internal static int Visits, Completed;
    internal static void Record(WorkflowStatus? status)
    {
        Interlocked.Increment(ref Visits);
        if (status == WorkflowStatus.Completed) Interlocked.Increment(ref Completed);
    }
}
"""
    pump.write_text(text, encoding="utf-8")
    hashes["instrumentedPump"] = hashlib.sha256(pump.read_bytes()).hexdigest()
    manifest = dict(revision=revision, sources=hashes, processors=os.environ["DOTNET_PROCESSOR_COUNT"],
                    sdk=subprocess.check_output(["dotnet", "--version"], cwd=root, text=True).strip())
    (root / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    invoke(root, "build", "build", "Grouping", "-c", "Release", "-m:3")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="New directory outside the repository")
    parser.add_argument("--revision", default="HEAD")
    parser.add_argument("--providers", nargs="+", choices=PROVIDERS, default=PROVIDERS)
    parser.add_argument("--starts", type=int, default=3)
    parser.add_argument("--rounds", type=int, default=1)
    args = parser.parse_args()
    root = args.output.resolve()
    if root.is_relative_to(ROOT) or args.starts < 2 or args.rounds < 1:
        parser.error("Use a fresh external directory, at least two starts and at least one round")
    if len(args.providers) != len(set(args.providers)):
        parser.error("Specify each provider once")
    revision = subprocess.check_output(
        ["git", "rev-parse", "--verify", "--end-of-options", args.revision + "^{commit}"],
        cwd=ROOT, text=True).strip()
    os.environ["DOTNET_PROCESSOR_COUNT"] = "3"
    root.mkdir(parents=True, exist_ok=False)
    prepare(root, revision)
    binary = "Grouping/bin/Release/net10.0/OrcaCore.ProviderCertification.dll"
    results = []
    for provider in args.providers:
        order = [mode for i in range(args.rounds) for mode in (MODES if i % 2 == 0 else MODES[::-1])]
        samples = rows(invoke(root, provider, binary, provider, str(args.starts), *order), "PERF ")
        if len(samples) != len(order):
            raise ValueError(f"{provider} returned an incomplete sample set")
        for index, (mode, sample) in enumerate(zip(order, samples)):
            if (sample["provider"], sample["mode"], sample["starts"]) != (provider, mode, args.starts):
                raise ValueError(f"Unexpected {provider} result at position {index + 1}")
            extras = sample["claims"]["extras"]
            if (mode == "disabled" and extras != 0) or (mode == "grouped" and extras <= 0):
                raise ValueError(f"{provider} {mode} returned {extras} supplemental records")
            results.append(dict(revision=revision, round=index // 2 + 1, **sample))
            print(provider, mode, "requests", sample["claims"]["requests"], "rows", sample["claims"]["rows"],
                  "extras", sample["claims"]["extras"], "visits", sample["visits"], "cpu ms", sample["cpuMs"])
    (root / "results.json").write_text(json.dumps(results, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
