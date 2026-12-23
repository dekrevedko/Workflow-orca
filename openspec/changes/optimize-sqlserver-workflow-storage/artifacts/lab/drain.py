"""AC-698 SQL Server post-stop reproduction. Run from the repository root."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys

sys.path.insert(0, str(Path.cwd() / "eng/qualification/ContinuationScheduling"))
from compare_grouping import ROOT, prepare

# Only modify the exported Grouping harness. The child shares the SQL container's
# network namespace. Its temporary database address travels on stdin.
PEER = """
var peer = Environment.GetEnvironmentVariable("DRAIN_CHILD") == "1";
await using IDatabaseContainer? db = peer ? null :
    new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
if (!peer)
{
    await db!.StartAsync();
    var address = new SqlConnectionStringBuilder(db.GetConnectionString()) { DataSource = "127.0.0.1,1433" };
    var info = new ProcessStartInfo("docker") { RedirectStandardInput = true, UseShellExecute = false };
    var binary = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    foreach (var argument in new[] {
        "run", "--rm", "-i", "--network", "container:" + db.Id, "-v", binary + ":/app:ro",
        "-w", "/app", "-e", "DOTNET_PROCESSOR_COUNT=3", "-e", "DRAIN_CHILD=1",
        "mcr.microsoft.com/dotnet/runtime:10.0", "dotnet", "OrcaCore.ProviderCertification.dll"
    }.Concat(args))
        info.ArgumentList.Add(argument);
    using var process = Process.Start(info)!;
    await process.StandardInput.WriteLineAsync(address.ConnectionString);
    process.StandardInput.Close();
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new InvalidOperationException("Grouping peer failed.");
    return;
}
var addressText = await Console.In.ReadLineAsync() ?? throw new InvalidOperationException("Missing SQL address.");
"""

# Keep the existing VerifyAsync and failure verdict. Check every persisted record,
# including IDs the observer might never have seen, on independently opened sessions.
VERIFY = """
    async Task<List<(Guid Id, Guid Stream, int State, int Attempt, long Generation, long Revision)>> SnapshotAsync()
    {
        await using var connection = new SqlConnection(
            new SqlConnectionStringBuilder(addressText) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(token);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"select record_id, instance_id, state, attempt, generation, revision " +
            $"from [{schema}].orcacore_workflow_records where family='outbox' and lane=N'continue' order by record_id";
        var rows = new List<(Guid, Guid, int, int, long, long)>();
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2),
                reader.IsDBNull(3) ? -1 : reader.GetInt32(3), reader.IsDBNull(4) ? -1 : reader.GetInt64(4),
                reader.GetInt64(5)));
        return rows;
    }
    var before = await SnapshotAsync();
    object claims;
    var clean = false;
    try { claims = await meter.VerifyAsync(ids, token); }
    finally
    {
        var after = await SnapshotAsync();
        var stable = before.SequenceEqual(after);
        var complete = after.Select(r => r.Stream).ToHashSet().SetEquals(ids);
        var unseen = after.Where(r => !meter.Observed(r.Id)).Select(r => r.Id).ToArray();
        var residual = after.Where(r => r.State != (int)OutboxRecordState.Dispatched).Select(r => new
            { r.Id, r.Stream, r.State, r.Attempt, r.Generation, r.Revision }).ToArray();
        clean = stable && complete && unseen.Length == 0 && residual.Length == 0;
        Console.WriteLine("DRAIN " + JsonSerializer.Serialize(new {
            stable, complete, unseen, residual, clean, first = before.Count, second = after.Count,
            firstStates = before.GroupBy(r => ((OutboxRecordState)r.State).ToString()).ToDictionary(g => g.Key, g => g.Count()),
            secondStates = after.GroupBy(r => ((OutboxRecordState)r.State).ToString()).ToDictionary(g => g.Key, g => g.Count()),
            observed = meter.DrainTrace()
        }));
    }
    if (!clean) throw new InvalidDataException("Residual or changing SQL continuation state after stop.");
"""

FIELDS = """
    private readonly HashSet<OutboxRecordId> late = [];
    private int seenAtDrain = -1, readsAtDrain = -1, releasesAtDrain, marksAtDrain;
    internal bool Observed(Guid id) => records.Any(r => r.Value == id);
    internal object DrainTrace() => new {
        seenAtDrain, readsAtDrain, releasesAtDrain, marksAtDrain,
        readsAfterDrain = reads.Count - readsAtDrain, final = records.Count,
        releases, marks, held = held.Count, dispatched = dispatched.Count,
        late = late.Select(id => id.Value),
        neverMarkedDispatched = records.Except(dispatched).Select(id => id.Value)
    };
"""

def once(text, anchor, replacement):
    if text.count(anchor) != 1:
        raise ValueError("Recheck harness anchor " + anchor)
    return text.replace(anchor, replacement)


def build(dest, revision, diagnostic):
    dest.mkdir()
    prepare(dest, revision)
    program = dest / "Grouping/Program.cs"
    observer = program.with_name("ContinuationMeter.cs")
    code = program.read_text(encoding="utf-8-sig")
    start = code.index("await using IDatabaseContainer? db")
    tail = code[code.index("await using var pg ="):]
    tail = tail.replace("db!.GetConnectionString()", "addressText").replace("db.GetConnectionString()", "addressText")
    tail = once(tail, "if (db != null)", 'if (provider == "SqlServer")')
    tail = once(tail, "    if (db == null) return null;\n", "")
    code = code[:start] + PEER + tail
    code = once(code, "ContinuationExtraRecordLimit = disabled", "ContinuationWorkerConcurrency = 8,\n        ContinuationExtraRecordLimit = disabled")
    code = once(code, """    var submissions = Task.WhenAll(inputs.Select(async input =>
        (await workflow.StartOrGetAsync(input, StartIdempotencyKey.Create($"num{input}"), token)).GetHandleOrThrow()));""",
                """    var latencies = new double[starts];
    var submissions = Task.WhenAll(inputs.Select(async input =>
    {
        var started = Stopwatch.GetTimestamp();
        var handle = (await workflow.StartOrGetAsync(input, StartIdempotencyKey.Create($"num{input}"), token)).GetHandleOrThrow();
        latencies[input] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return handle;
    }));""")
    code = once(code, "    var handles = await submissions;", "    var submittedMs = elapsed.Elapsed.TotalMilliseconds;\n    var handles = await submissions;")
    code = once(code, "provider, mode, starts, calls", "provider, mode, starts, submittedMs, latencies, calls")
    code = once(code, "    var sqlCalls = await CountSqlAsync(schema, token);", """
    var sqlCalls = await CountSqlAsync(schema, token);
    bool rcsi;
    await using (var probe = new SqlConnection(addressText))
    {
        await probe.OpenAsync(token);
        await using var setting = probe.CreateCommand();
        setting.CommandText = "select is_read_committed_snapshot_on from sys.databases where database_id=db_id()";
        rcsi = (bool)(await setting.ExecuteScalarAsync(token))!;
    }""")
    code = once(code, "workers = options.ContinuationWorkerConcurrency", "rcsi, workers = options.ContinuationWorkerConcurrency")
    if diagnostic:
        code = once(code, "    var claims = await meter.VerifyAsync(ids, token);", VERIFY)
        m = observer.read_text(encoding="utf-8-sig")
        anchor = "    private readonly TaskCompletionSource drained"
        m = once(m, anchor, FIELDS + anchor)
        m = once(m, "records.Add(row.OutboxRecordId);",
                 "if (drained.Task.IsCompleted) late.Add(row.OutboxRecordId);\n                    records.Add(row.OutboxRecordId);")
        m = once(m, "                    drained.TrySetResult();", """
                {
                    if (!drained.Task.IsCompleted)
                    {
                        seenAtDrain = records.Count;
                        readsAtDrain = reads.Count;
                        releasesAtDrain = releases;
                        marksAtDrain = marks;
                    }
                    drained.TrySetResult();
                }""")
        observer.write_text(m, encoding="utf-8")
    program.write_text(code, encoding="utf-8")
    with (dest / "peer.build").open("w") as log:
        subprocess.run(["dotnet", "build", "Grouping", "-c", "Release", "--no-restore", "-m:3"],
                       cwd=dest, stdout=log, stderr=subprocess.STDOUT, check=True)
    return {f.name: hashlib.sha256(f.read_bytes()).hexdigest() for f in (program, observer)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--rounds", type=int, default=1)
    args = parser.parse_args()
    root = args.output.resolve()
    if args.rounds < 1 or root.exists() or root.is_relative_to(ROOT.resolve()):
        parser.error("Supply a fresh external output path and a positive round count.")
    os.environ["DOTNET_PROCESSOR_COUNT"] = "3"
    os.environ.pop("DRAIN_CHILD", None)
    revision = subprocess.check_output(["git", "rev-parse", "--verify", "--end-of-options",
                                        args.revision + "^{commit}"], text=True).strip()
    # prepare exports product sources at the revision and reads the harness from
    # the checkout. Reject accidental local edits or a different harness revision.
    for name in ("compare.py", "compare_grouping.py", "Grouping/Program.cs",
                 "Grouping/Grouping.csproj.in", "Grouping/ContinuationMeter.cs"):
        path = "eng/qualification/ContinuationScheduling/" + name
        source = subprocess.check_output(["git", "show", revision + ":" + path])
        if source.replace(b"\r\n", b"\n") != Path(path).read_bytes().replace(b"\r\n", b"\n"):
            parser.error("Requested revision does not match local harness " + name)
    images = {image: subprocess.check_output(["docker", "image", "inspect", "--format", "{{.Id}}", image],
                                             text=True).strip() for image in
              ("mcr.microsoft.com/mssql/server:2022-latest", "mcr.microsoft.com/dotnet/runtime:10.0")}
    root.mkdir(parents=True)
    report = dict(revision=revision, images=images, sources={}, runs=[])
    for arm in ("stock", "diagnostic"):
        report["sources"][arm] = build(root / arm, revision, arm == "diagnostic")
    for i in range(args.rounds):
        for arm in (("diagnostic", "stock") if i % 2 else ("stock", "diagnostic")):
            path = root / f"{i}-{arm}.log"
            print("Running", i, arm, flush=True)
            with path.open("w") as log:
                run = subprocess.run(["dotnet", "Grouping/bin/Release/net10.0/OrcaCore.ProviderCertification.dll",
                                      "SqlServer", "96", "grouped"], cwd=root / arm,
                                     stdout=log, stderr=subprocess.STDOUT)
            lines = path.read_text(errors="replace").splitlines()
            metrics = [json.loads(s[5:]) for s in lines if s.startswith("PERF ")]
            evidence = [json.loads(s[6:]) for s in lines if s.startswith("DRAIN ")]
            row = dict(arm=arm, round=i, exit=run.returncode, diagnostics=evidence,
                       logSha256=hashlib.sha256(path.read_bytes()).hexdigest())
            if run.returncode or len(metrics) != 1 or len(evidence) != int(arm == "diagnostic"):
                row["error"] = next((s for s in lines if "Unhandled exception" in s), "Missing observation")
            else:
                row.update(metrics[0])
            report["runs"].append(row)
            (root / "results.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
            print(arm, row.get("error", row.get("elapsedMs")), flush=True)
    if any("error" in row for row in report["runs"]):
        raise SystemExit("At least one trial failed. Retain all logs.")


if __name__ == "__main__":
    main()
