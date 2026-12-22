"""Run the storage protocol against an exact Git revision in a fresh export with Testcontainers."""
import argparse
import json
import math
import os
from pathlib import Path
import subprocess
import sys

os.environ["DOTNET_PROCESSOR_COUNT"] = "3"
sys.path.insert(0, str(Path.cwd()/"eng/qualification/ContinuationScheduling"))
from compare_grouping import prepare, ROOT

args = argparse.ArgumentParser(description=__doc__)
args.add_argument("output", type=Path)
args.add_argument("provider", choices=["InMemory", "PostgreSql", "SqlServer"])
args.add_argument("--revision", default="HEAD")
args.add_argument("--smoke", action="store_true")
a = args.parse_args()
dest = a.output.resolve()
if dest.exists() or dest.is_relative_to(ROOT.resolve()):
    raise ValueError("Use a fresh scratch directory outside the checkout.")
revision = subprocess.check_output(["git", "rev-parse", "--verify", "--end-of-options", a.revision+"^{commit}"], text=True).strip()
dest.mkdir(parents=True)
prepare(dest, revision)
program = dest/"Grouping/Program.cs"
observer = program.with_name("ContinuationMeter.cs")

def once(text, anchor, value):
    if text.count(anchor) != 1:
        raise ValueError("Recheck benchmark instrumentation for " + anchor)
    return text.replace(anchor, value)

s = program.read_text(encoding="utf-8-sig")
s = once(s, "ContinuationExtraRecordLimit = disabled", "ContinuationWorkerConcurrency = 8,\n        ContinuationExtraRecordLimit = disabled")
s = once(s, 'if (mode is not ("disabled" or "grouped"))', 'if (mode is not ("disabled" or "grouped" or "flow"))')
s = once(s, """    var submissions = Task.WhenAll(inputs.Select(async input =>
        (await workflow.StartOrGetAsync(input, StartIdempotencyKey.Create($"num{input}"), token)).GetHandleOrThrow()));""",
"""    var ungated = mode == "flow";
    AppDomain.CurrentDomain.SetData("ungated", ungated);
    if (ungated) meter.Open();
    var latencies = new double[starts];
    var submissions = Task.WhenAll(inputs.Select(async input =>
    {
        var started = Stopwatch.GetTimestamp();
        var handle = (await workflow.StartOrGetAsync(input, StartIdempotencyKey.Create($"num{input}"), token)).GetHandleOrThrow();
        latencies[input] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return handle;
    }));""")
s = once(s, "    var handles = await submissions;", """    var submittedMs = elapsed.Elapsed.TotalMilliseconds;
    var handles = await submissions;""")
s = once(s, "provider, mode, starts, calls", "provider, mode, starts, submittedMs, latencies, calls")
program.write_text(s, encoding="utf-8")
# In flow mode the first read may run before submission has finished. Check the head bound,
# not equality with a future backlog. All claim, fairness and terminal checks still apply.
observer.write_text(once(once(observer.read_text(encoding="utf-8-sig"),
    '"The first claim failed to serve the eligible streams."',
    '$"The first claim failed to serve the eligible streams. Heads={firstHeads}, slots={firstSlots}."'),
    'if (firstSlots == 0 || firstHeads != Math.Min(expected.Length, firstSlots))',
    'if (firstSlots == 0 || (AppDomain.CurrentDomain.GetData("ungated") is true ? firstHeads > firstSlots : firstHeads != Math.Min(expected.Length, firstSlots)))'), encoding="utf-8")
with (dest/"instrumented.build").open("w") as log:
    subprocess.run(["dotnet","build","Grouping","-c","Release","--no-restore","-m:3"], cwd=dest, stdout=log, stderr=subprocess.STDOUT, check=True)

trials = [(16,"grouped")]
if not a.smoke:
    trials += [(96,k) for k in ("grouped","disabled","flow","flow","disabled","grouped")]
results = []
for i,(count,mode) in enumerate(trials):
    path = dest/f"{i}-{count}-{mode}.log"
    with path.open("w") as log:
        run = subprocess.run(["dotnet","Grouping/bin/Release/net10.0/OrcaCore.ProviderCertification.dll",
            a.provider,str(count),mode],cwd=dest,stdout=log,stderr=subprocess.STDOUT)
    lines = path.read_text(errors="replace").splitlines()
    samples = [json.loads(line[5:]) for line in lines if line.startswith("PERF ")]
    item = dict(trial=i, starts=count, mode=mode, provider=a.provider, revision=revision, exit=run.returncode)
    if not run.returncode and len(samples) == 1:
        item.update(samples[0])
        times = sorted(item["latencies"])
        for p in [95,99]:
            item[f"p{p}"] = times[math.ceil(len(times)*p/100)-1]
    else:
        item["error"] = next((l for l in lines if l.startswith("Unhandled exception.")), "Missing verified result")[:240]
    results.append(item)
    (dest/"samples.json").write_text(json.dumps(results,indent=2),encoding="utf-8")
    print(i,mode,count,item.get("error",item.get("elapsedMs")),flush=True)
if any("error" in row for row in results):
    sys.exit(1)
