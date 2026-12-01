"""Verify database-observed statement and row counts on an unmodified production binary."""
import argparse
from collections import Counter
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET


def replace(source, old, new):
    if source.count(old) != 1:
        raise ValueError(f"Failed to locate unique harness line {old}")
    return source.replace(old, new)


def prepare(root, harness):
    common = root / "tests/OrcaCore.ProviderCertification"
    shutil.copyfile(Path(__file__).with_name("ObserverUpdateAudit.cs"), common / "ObserverUpdateAudit.cs")
    code = (harness / "DagCost.cs").read_text(encoding="utf-8-sig")
    code = replace(code, "Task> seed, CancellationToken token)", "Task> seed, CancellationToken token, ObserverUpdateAudit audit)")
    code = replace(code, 'using var activity = new Activity("observer-cost").Start();',
                   'var before = await audit.ReadAsync(token);\n            using var activity = new Activity("observer-cost").Start();')
    code = replace(code, "return result;", "await audit.CheckAsync(name, observers, before, token);\n            return result;")
    code = replace(code, "await seed(slow, peers, observers - 1, token);", """await seed(slow, peers, observers - 1, token);
            var before = await audit.ReadAsync(token);
            var refreshed = await writer.SubscribeDagRunAsync(slow with { LeaseDuration = TimeSpan.FromSeconds(28) }, token);
            refreshed.Outcome.Should().Be(DagRunSubscribeOutcomeV1.Subscribed);
            await audit.CheckAsync("expiryRenewal", observers, before, token);""")
    code = replace(code, "var row = new { provider", "await audit.EmitAsync(observers, drainPeers, terminal, token);\n        var row = new { provider")
    (common / "DagCost.cs").write_text(code, encoding="utf-8")
    for name in ("PostgreSql", "SqlServer"):
        target = root / f"tests/OrcaCore.Providers.{name}.Tests"
        fixture = target / f"{name}ProviderCertificationTests.cs"
        decl = f"public sealed class {name}ProviderCertificationTests"
        fixture.write_text(replace(fixture.read_text(encoding="utf-8-sig"), decl, decl.replace("sealed class", "sealed partial class")), encoding="utf-8")
        project = (harness / f"{name}.cs").read_text(encoding="utf-8-sig")
        if name == "PostgreSql":
            monitor = 'await using var monitor = new NpgsqlConnection(container.GetConnectionString());\n        var audit = await ObserverUpdateAudit.InstallAsync(monitor, "public.", true, token);'
        else:
            monitor = """await using var monitor = new SqlConnection(container.ConnectionString);
        var prefix = "[" + certificationDocuments!.Schema.Replace("]", "]]", StringComparison.Ordinal) + "].";
        var audit = await ObserverUpdateAudit.InstallAsync(monitor, prefix, false, token);"""
        project = replace(project, "await DagRunCertification.MeasureObserverCostAsync(", monitor + "\n        await DagRunCertification.MeasureObserverCostAsync(")
        project = replace(project, "now, SeedRemaining, token);", "now, SeedRemaining, token, audit);")
        (target / "ObserverCost.cs").write_text(project, encoding="utf-8")


def validate(output, provider):
    fixture = f"OrcaCore.Providers.{provider}.Tests.{provider}ProviderCertificationTests.MeasureObserverCost"
    shapes = [(n, False, t) for n in (0, 1, 10, 100, 1000) for t in (False, True)] + [(10, True, False)]
    expected = Counter(f"{fixture}(observers: {n}, drainPeers: {d}, terminal: {t})" for n, d, t in shapes)
    tests = ET.parse(output / (provider + ".trx")).findall(".//{*}UnitTestResult")
    if Counter(test.attrib["testName"] for test in tests) != expected or any(test.attrib["outcome"] != "Passed" for test in tests):
        raise ValueError(f"Unexpected TRX set for {provider}")
    rows = [json.loads(line) for line in (output / (provider + ".counts.jsonl")).read_text().splitlines()]
    if Counter((r["observers"], r["drainPeers"], r["terminal"]) for r in rows) != Counter(shapes):
        raise ValueError("Missing native audit shapes")
    for r in rows:
        n = r["observers"]
        sequence = (["expiryRenewal"] if n else []) + ["acquire", "first", "release"]
        sequence += (["terminal"] + (["recipientClaimAndRead"] if n else [])) if r["terminal"] else ["acquire", "repeat", "release"] * 20
        assert r["provider"] == provider and sequence == [s["Operation"] for s in r["observations"]]
        for s in r["observations"]:
            changed = int(s["Operation"] == "expiryRenewal")
            count = 0 if s["Operation"] == "recipientClaimAndRead" else changed if provider == "PostgreSql" else n
            assert s["Counts"] == {"Statements": count, "Affected": count, "Changed": changed}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runner", type=Path, required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--dotnet", required=True)
    parser.add_argument("--prepare-only", action="store_true")
    args = parser.parse_args()
    runner, output = args.runner.resolve(), args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, DOTNET_ROOT=str(Path(args.dotnet).resolve().parent), DOTNET_CLI_TELEMETRY_OPTOUT="1")
    with tempfile.TemporaryDirectory(prefix="orca-postgres-unchanged-native-") as directory:
        root = Path(directory) / "src"
        subprocess.run(["git", "clone", "--local", "--shared", "--quiet", "--no-checkout", "-c", "core.longpaths=true", str(runner), str(root)], check=True)
        revision = subprocess.check_output(["git", "rev-parse", "--verify", args.revision + "^{commit}"], cwd=root, text=True).strip()
        subprocess.run(["git", "checkout", "--quiet", "--detach", revision], cwd=root, check=True)
        prepare(root, runner / "tools/measure-observer-cost")
        if subprocess.check_output(["git", "diff", "--name-only", "--", "src"], cwd=root).strip():
            raise ValueError("Production sources changed")
        if args.prepare_only:
            return
        (output / "metadata.json").write_text(json.dumps(dict(revision=revision, mode="database-update-triggers", timing=False), indent=2) + "\n", encoding="utf-8")
        for p in ("PostgreSql", "SqlServer"):
            env["OBS_NATIVE_COUNTS"] = str(output / (p + ".counts.jsonl"))
            env["ORCA_COST_OUTPUT"] = str(output / (p + ".instrumented.jsonl"))
            subprocess.run([args.dotnet, "test", str(root / f"tests/OrcaCore.Providers.{p}.Tests"), "-c", "Release", "-warnaserror",
                            "--filter", "FullyQualifiedName~MeasureObserverCost", "--logger", f"trx;LogFileName={p}.trx",
                            "--results-directory", str(output)], cwd=root, env=env, check=True)
            validate(output, p)


if __name__ == "__main__":
    main()
