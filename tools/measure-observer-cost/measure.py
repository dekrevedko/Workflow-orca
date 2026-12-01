"""Exercise the shipped provider ports in isolated copies of the certification fixtures."""
import argparse
from collections import Counter
import json
import math
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
BASE = "ed1caad9de2a0af3f74abbedd7661f8d9c0f6671"
PROVIDERS = ("PostgreSql", "SqlServer")


def run():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True, help="A new output directory")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--revision", default=BASE, help="Product revision for a clean benchmark or wake qualification")
    parser.add_argument("--variant", choices=("baseline", "skip"), default="baseline")
    parser.add_argument("--races", action="store_true", help="Run wake certification and renewal controls")
    parser.add_argument("--profile", action="store_true", help="Measure UPDATE calls in an instrumented build")
    parser.add_argument("--provider", choices=PROVIDERS, action="append")
    args = parser.parse_args()
    if args.races and args.profile:
        parser.error("Race qualification uses an uninstrumented build")
    dotnet = shutil.which(args.dotnet)
    if not dotnet:
        parser.error("Cannot locate .NET SDK")
    repo = HERE.parents[1]
    revision = subprocess.check_output(
        ["git", "rev-parse", "--verify", "--end-of-options", f"{args.revision}^{{commit}}"], cwd=repo, text=True
    ).strip()
    if revision != BASE and (args.profile or args.variant == "skip"):
        parser.error("The instrumentation and prototype patches are calibrated for the original benchmark revision")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    env = os.environ.copy()
    env["DOTNET_ROOT"] = str(Path(dotnet).resolve().parent)
    env["PATH"] = env["DOTNET_ROOT"] + os.pathsep + env["PATH"]
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    providers = args.provider or list(PROVIDERS)
    with tempfile.TemporaryDirectory(prefix="orca-observer-cost-") as scratch:
        checkout = Path(scratch) / "src"
        subprocess.run(["git", "clone", "--quiet", "--local", "--shared", "--no-checkout", "-c", "core.longpaths=true",
                        str(repo), str(checkout)], check=True)
        def command(argv):
            subprocess.run(argv, cwd=checkout, env=env, check=True)
        command(["git", "checkout", "--quiet", "--detach", revision])
        if args.profile:
            command(["git", "apply", str(HERE / "timing.patch")])
        if args.variant == "skip":
            command(["git", "apply", str(HERE / "skip.patch")])
        sdk = subprocess.check_output([dotnet, "--version"], cwd=checkout, env=env, text=True).strip()
        metadata = dict(revision=revision, sdk=sdk, providers=providers, variant=args.variant, profile=args.profile, races=args.races)
        (output / "environment.json").write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8")
        common = checkout / "tests/OrcaCore.ProviderCertification"
        def exercise(project, label, target, expected_count):
            command([dotnet, "test", str(project), "-c", "Release", "--filter", target,
                     "--logger", f"trx;LogFileName={label}.trx", "--results-directory", str(output)])
            tests = ET.parse(output / f"{label}.trx").findall(".//{*}UnitTestResult")
            if len(tests) != expected_count or any(t.get("outcome") != "Passed" for t in tests):
                raise RuntimeError(f"Incomplete {label} qualification")
            return sorted(t.get("testName") for t in tests)

        race_filter = "FullyQualifiedName~DagFirstUsableWake|FullyQualifiedName~DagObservers_"
        if args.races:
            controls = HERE / "controls"
            shutil.copyfile(controls / "SubscriptionPersistenceControl.cs", common / "SubscriptionPersistenceControl.cs")
            outcomes = {"InMemory": exercise(common, "InMemory", race_filter, 6)}
        else:
            shutil.copyfile(HERE / "DagCost.cs", common / "DagCost.cs")
        for provider in providers:
            project = checkout / f"tests/OrcaCore.Providers.{provider}.Tests"
            fixture = project / f"{provider}ProviderCertificationTests.cs"
            source = fixture.read_text(encoding="utf-8-sig")
            decl = f"public sealed class {provider}ProviderCertificationTests"
            if source.count(decl) != 1:
                raise ValueError(f"Cannot uniquely locate {decl}")
            fixture.write_text(source.replace(decl, decl.replace("sealed class", "sealed partial class")), encoding="utf-8")
            if args.races:
                shutil.copyfile(controls / f"Subscription{provider}.cs", project / "SubscriptionControl.cs")
                outcomes[provider] = exercise(project, provider, race_filter + "|FullyQualifiedName~DagObserverCost_ExpiryOnly", 9)
                continue
            shutil.copyfile(HERE / f"{provider}.cs", project / "ObserverCost.cs")
            filename = output / f"{provider}.jsonl"
            env["ORCA_COST_OUTPUT"] = str(filename)
            target = "FullyQualifiedName~MeasureObserverCost"
            if not args.profile:
                target += "|FullyQualifiedName~MeasureTargetTerminal"
            expected = Counter((n, False, terminal) for n in (0, 1, 10, 100, 1000) for terminal in (False, True))
            expected[(10, True, False)] = 1
            if not args.profile:
                expected[(100, False, True)] += 10
            exercise(project, provider, target, sum(expected.values()))
            rows = [json.loads(row) for row in filename.read_text(encoding="utf-8").splitlines()]
            cases = Counter((r["observers"], r["drainPeers"], r["terminal"]) for r in rows)
            if cases != expected:
                raise RuntimeError(f"Incomplete {provider} measurement")
            for row in rows:
                counts = Counter(s["Operation"] for s in row["samples"])
                expected_ops = Counter(acquire=1, first=1, release=1)
                if row["terminal"]:
                    expected_ops["terminal"] = 1
                    if row["observers"]:
                        expected_ops["recipientClaimAndRead"] = 1
                else:
                    expected_ops.update(acquire=20, release=20, repeat=20)
                if counts != expected_ops:
                    raise RuntimeError(f"Incomplete operation series: {counts}")
                for sample in row["samples"]:
                    if not math.isfinite(sample["ElapsedMs"]) or sample["ElapsedMs"] < 0:
                        raise RuntimeError(f"Invalid operation timing: {sample}")
                    if sample["Operation"] == "recipientClaimAndRead":
                        continue
                    if args.profile:
                        if sample["OwnedMs"] is None or not 0 <= sample["UpdateMs"] <= sample["OwnedMs"] <= sample["ElapsedMs"]:
                            raise RuntimeError(f"Invalid UPDATE timing: {sample}")
                        n = row["observers"] if args.variant == "baseline" else 0
                        if (sample["Updates"], sample["Rows"], sample["UnchangedRows"]) != (n, n, n):
                            raise RuntimeError(f"Unexpected UPDATE counts at {row['observers']}: {sample}")
                    elif sample["Updates"] is not None:
                        raise RuntimeError("Timing cohort has diagnostic instrumentation")
        if args.races:
            (output / "cases.json").write_text(json.dumps(outcomes, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    run()
