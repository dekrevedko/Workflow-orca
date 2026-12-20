"""Mutate only disposable git archive sources. Run from the repo root with Python 3.12+."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
import tempfile
import time

E = "src/OrcaCore.Engine.Ephemeral/Execution/"
W = E + "WorkflowInstance.cs"
P = "src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs"
INPUTS = ("src", "verification/engines", "Directory.Build.props", "Directory.Packages.props", "global.json",
          "tests/OrcaCore.ProviderCertification", "tests/OrcaCore.Hosting.Tests/DagEventStoreProbe.cs",
          "tests/OrcaCore.TestSupport", "tests/OrcaCore.DeveloperSurface.BehaviorContracts")


def stale_disposition(state):
    # Bypass only the caller's attempt at this one disposition. Keep the state and expiry checks.
    claim = "CurrentClaim(outboxRecordId, dispatchAttempt)"
    site = (f"if ({claim} is {{ }} record)\n"
            "            {\n"
            "                outbox[outboxRecordId] = record with\n"
            "                {\n"
            f"                    State = {state},")
    live = ("dispatchAttempt > 0 && outbox.TryGetValue(outboxRecordId, out var latest) && "
            "CurrentClaim(outboxRecordId, latest.Write.DispatchAttempt)")
    return [(site, site.replace(claim, live))]


# Name, relative source, ordered single replacements, probe, optional mode, required diagnostic.
CASES = [
    ("duplicate", W, [("correlationIndex is not null && activeWaits.Any",
                       "correlationIndex is null && activeWaits.Any")],
     "WaitProperties", "", "registration was accepted for an occupied key"),
    ("dedup", W, [("if (HasSeen(envelope.EventId))", "if (HasSeen(envelope.EventId) && Lifetime.IsTerminal)")],
     "WaitProperties", "", "continuation deliveries differ"),
    ("rollback", W, [("if (removedPendingEvent &&", "if (!removedPendingEvent &&")],
     "WaitProperties", "--rollback", "Successful retry did not consume the original buffered event exactly once"),
    ("wait-identity", E+"RuntimeWaitRecord.cs", [("Guid.CreateVersion7().ToString()",
      'Guid.Parse("0190f57c-6e62-7a10-8234-220ad176aaaf").ToString()')],
     "WaitProperties", "", "reused a wait ID for a new occurrence"),
    ("pin", E+"EphemeralInstanceLifetime.cs",
     [("IsPhysicallySettled && pins == 0", "IsPhysicallySettled"),
      ("!terminal || owned != 0 || pins != 0", "!terminal || owned != 0")],
     "RetentionProperties", "", "expected cleanup"),
    ("stream-version", P, [("if (actualVersion != batch.ExpectedVersion)",
                              "if (actualVersion.Value < batch.ExpectedVersion.Value)")],
     "AppendProperties", "", "expected concurrency conflict"),
    ("stale-mark", P, stale_disposition("state"),
     "LeaseProperties", "", r"(RetryOld|DispatchOld).*returned True"),
    ("stale-release", P, stale_disposition("OutboxRecordState.Retryable"),
     "LeaseProperties", "", "ReleaseOld.*returned True"),
    ("timer-loss", P, [("foreach (var timer in batch.TimerSchedules)",
                         "foreach (var timer in batch.TimerSchedules.Take(0))")],
     "RecoveryProperties", "", "persisted retry timer was not claimable"),
    ("early-timer", "src/OrcaCore.Provider.Abstractions/IFencedTimerScheduler.cs",
     [("timer.Request.FireAt <= now", "timer.Request.FireAt <= now.AddSeconds(1)")],
     "RecoveryProperties", "", "claimable before its due time"),
    ("lane", E+"InstanceExecutionLane.cs", [("var workItem = new LaneWorkItem<T>",
      "if (!control && !cancellationToken.CanBeCanceled) return await operation(false, cancellationToken);\n        var workItem = new LaneWorkItem<T>")],
     "CoyoteProbe", "lane", "Concurrent same-instance execution"),
    ("capacity", "src/OrcaCore.Engine.Ephemeral/Governance/ResourceGovernanceCoordinator.cs",
     [("Volatile.Read(ref disposalTransferred) == 0", "Volatile.Read(ref disposalTransferred) >= 0")],
     "CoyoteProbe", "capacity", "Logical disposal released capacity before physical completion"),
    ("terminal", E+"YieldContinuationScheduler.cs",
     [("if (instance.Lifetime.IsTerminal) return instance.ToSnapshot();", "")],
     "CoyoteProbe", "shutdown", "A continuation ran after the terminal fence"),
]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("scratch", type=Path)
    args = parser.parse_args()
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
    args.scratch.mkdir(exist_ok=True, parents=True)
    run = Path(tempfile.mkdtemp(prefix="mutations-", dir=args.scratch.resolve()))
    print(run, flush=True)
    source = run / "source"
    source.mkdir()
    with (run / "inputs.tar").open("wb") as archive:
        subprocess.run(["git", "archive", revision, *INPUTS], stdout=archive, check=True)
    with tarfile.open(run / "inputs.tar") as archive:
        archive.extractall(source, filter="data")

    def execute(label, command, cwd=source, expect_failure=False):
        result = subprocess.run(command, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                timeout=180, text=True, encoding="utf8", errors="replace")
        (run / (label+".log")).write_text(result.stdout, encoding="utf8")
        if not expect_failure and result.returncode:
            raise RuntimeError(f"{label}: {result.stdout[-1200:]}")
        return result

    cli = run / "tools" / ("coyote.exe" if os.name == "nt" else "coyote")
    os.environ["COYOTE_CLI_TELEMETRY_OPTOUT"] = "1"
    os.environ["DOTNET_ROLL_FORWARD"] = "Major"
    execute("install", ["dotnet", "tool", "install", "Microsoft.Coyote.CLI", "--version", "1.7.11",
                        "--tool-path", str(cli.parent)])

    def test(label, project, mode, mutant):
        path = source / "verification/engines" / project
        execute(label+"-build", ["dotnet", "build", str(path), "-c", "Release", "-v:q"])
        if project == "CoyoteProbe":
            copy = run / label
            shutil.copytree(path/"bin/Release/net10.0", copy)
            dll = "OrcaCore.Engine.Ephemeral.Tests.dll"
            for assembly in (dll, "OrcaCore.Engine.Ephemeral.dll"):
                execute(label+"-"+assembly, [str(cli), "rewrite", assembly], copy)
            return execute(label, ["dotnet", dll, mode], copy, mutant)
        return execute(label, ["dotnet", "run", "-c", "Release", "--project", str(path),
                                "--no-build", "--", *([mode] if mode else [])], source, mutant)

    report = {"revision": revision, "inputs": INPUTS,
              "runner": hashlib.sha256(Path(__file__).read_bytes()).hexdigest(), "results": []}
    for name, file, changes, project, mode, signature in CASES:
        started = time.monotonic()
        target = source/file
        original = target.read_bytes()
        modified = original.decode("utf8").replace("\r\n", "\n")
        for old, new in changes:
            if modified.count(old) != 1:
                raise ValueError(f"{name}: expected one mutation site for {old}")
            modified = modified.replace(old, new)
        baseline = test(name+"-baseline", project, mode, False)
        controlled = project == "CoyoteProbe"
        if ("Found 0 bugs." if controlled else "Ok, passed 500 tests.") not in baseline.stdout:
            raise RuntimeError(f"{name}: baseline did not complete")
        try:
            target.write_bytes(modified.encode("utf8"))
            result = test(name, project, mode, True)
        finally:
            target.write_bytes(original)
        if controlled:
            detected = ("Found 1 bug." in result.stdout and "uncontrolled invocation" not in result.stdout
                        and re.search("AssertionFailureException: .*("+signature+")", result.stdout, re.I))
        else:
            detected = (result.returncode == 1 and "Falsifiable," in result.stdout and
                        re.search("^Label of failing property: .*("+signature+")", result.stdout, re.I | re.M))
        status = "detected" if result.returncode and detected else "unexpected"
        report["results"].append(dict(name=name, file=file, project=project, mode=mode, status=status,
            original=hashlib.sha256(original).hexdigest(), mutated=hashlib.sha256(modified.encode()).hexdigest(),
            seconds=round(time.monotonic()-started, 2)))
        (run/"results.json").write_text(json.dumps(report, indent=2), encoding="utf8")
        print(name, status, flush=True)
    if any(row["status"] != "detected" for row in report["results"]):
        raise SystemExit(1)


if __name__ == "__main__":
    main()
