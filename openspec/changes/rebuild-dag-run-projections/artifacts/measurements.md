# DAG history and InMemory repair costs

At `d6a7e0fb`, the largest **InMemory** example repaired 99,999 nodes in **9.20 seconds** under the default 10-second gate budget. A fresh inspection verified the repaired projection. This was one attempt with three records and no child streams. It leaves little margin for slower hardware, more evidence or concurrent load. The separate **99,999-record** example measured the fold only.

These development measurements cover the [verification plan](verification.md). Relational execution has its own transaction and delivery costs. See the [operator procedure](../../../../docs/developers/dag-repair.md) for the operational boundary.

## Timings

Release x64 on Windows 11 build 26300, AMD Ryzen 9 9950X, .NET SDK 10.0.403 and runtime 10.0.14. The testhost reported five logical processors available and workstation GC. Tiered compilation was disabled. This was a shared machine. The samples do not establish a service level or a maximum supported graph size.

All times below are milliseconds in the opt-in build. Values are medians. Parentheses give the largest observed verify or apply call. The final row is a single observation in a fresh testhost. A dash means the operation was omitted.

| Case | Nodes | Records | Read | Prepared fold | Verify (max) | Apply (max) |
|---|---:|---:|---:|---:|---:|---:|
| Short | 2 | 9 | 0.040 | 0.227 | 0.265 (0.478) | 0.574 (2.577) |
| Wide | 2,048 | 9 | 18.235 | 63.494 | 82.894 (103.163) | 179.535 (189.831) |
| Dependency chain | 256 | 513 | 2.353 | 14.006 | 18.787 (33.245) | 40.250 (56.348) |
| Long | 2 | 2,049 | 0.049 | 21.164 | 32.983 (34.443) | 72.627 (86.766) |
| Near record limit | 2 | 99,999 | — | 1,035.391 | — | — |
| Near node limit | 99,999 | 3 | 949.746 | 3,524.923 | 4,231.818 | 9,201.089 |

- **Read** calls the ordinary `LoadDagRunCheckpointAsync` path, including checkpoint validation and cloning. **Prepared fold** starts with encoded rows and checks the history, receipts, final closure and digest through `Complete`. It excludes row construction, provider access and live comparison.
- **Verify** compares a healthy projection and an earlier immutable image under the store gate. **Apply** starts with both projections damaged and a checked mismatch plan. It includes the locked recheck, detached replacement and locked readback. The probe excludes baseline capture, damage injection, dry-run planning and a final independent inspection from apply time. All applied cases returned `repaired` and then `Verified`.
- The provider calls run synchronously against an uncontended store. Their elapsed times include gate entry and exit, and for verification and apply, the reflection wrappers used in certification. These times give **upper estimates of gate occupancy**. The fold column takes no provider lock.
- Each history starts with creation, alternates integrity faults and poison reconciliation, and ends with cancellation and terminal closure sharing a receipt. The chain gives every node after the first one predecessor. Other cases have independent roots. This isolates graph and history size without executing workflows. The 99,999-record case uses prepared certification rows only, avoiding repeated copies of the growing InMemory dictionaries during setup. Every other case uses real fenced appends and releases after creation.
- The first four cases use three warmups per operation. Read counts are 101 each except 31 for wide. Fold, verify and apply use 31 samples for short and nine each for wide, chain and long. The prepared near-limit fold uses one warmup and three samples. The separate near-node run has no warmup.

## Memory

History bytes sum serialized record and receipt lengths for each row, including the repeated receipt of the last group. Image bytes measure the protected evidence array. It contains the inventory and history identity. Each other size column uses MiB (1,048,576 bytes).

| Case | History bytes | Checkpoint bytes | Image bytes | Read MiB | Fold MiB | Verify MiB | Apply MiB | Host peak MiB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Short | 7,370 | 1,784 | 10,554 | 0.032 | 0.216 | 0.309 | 0.659 | 79.8 |
| Wide | 1,451,522 | 1,003,058 | 581,229 | 16.931 | 48.627 | 62.413 | 142.323 | 129.3 |
| Dependency chain | 465,495 | 120,212 | 655,199 | 2.205 | 16.110 | 21.725 | 46.093 | 129.3 |
| Long | 1,211,870 | 1,790 | 2,338,472 | 0.032 | 32.641 | 48.459 | 98.493 | 141.4 |
| Near record limit | 59,329,295 | 1,792 | — | — | 1,587.486 | — | — | 221.1 |
| Near node limit | 71,157,313 | 49,366,996 | 28,180,709 | 827.659 | 2,462.222 | 3,179.994 | 7,215.284 | 2,402.6 |

The operation columns report median **cumulative managed allocations on the calling thread** from `GC.GetAllocatedBytesForCurrentThread`. They include temporary copies and exclude setup and other threads. The last column is the **whole testhost peak working set** reported by `Process.PeakWorkingSet64` through the end of each case, including fixture construction, prior cases, framework and runtime memory. The first five rows share a testhost in table order. The final row ran separately. Peak working set and cumulative allocation can differ substantially as the GC recycles memory. In the last case apply allocated 7,565,774,104 bytes cumulatively with a 28,180,709-byte evidence image. The encoded size limits cannot bound the heap to 128 MiB.

## Ordinary read comparison

Two ordinary builds used identical current certification fixtures. For the baseline only, MSBuild linked the InMemory provider to [DagRunStoreRules.cs](../../../../src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunStoreRules.cs) from `63cd4ae8`, before extraction of the checkpoint node validator. The provider's [ordinary read method](../../../../src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.Dag.cs) is unchanged across these revisions. This isolates the changed rules in a current build. It does not reproduce a historical release or compare package versions.

Run order was baseline, current, current, baseline in separate processes. The two values in each time column are per-process medians in milliseconds. Allocations are median bytes per call and repeated exactly in both processes of each build.

| Case | Baseline ms | Current ms | Baseline bytes | Current bytes |
|---|---:|---:|---:|---:|
| Short | 0.0377 / 0.0390 | 0.0396 / 0.0394 | 33,928 | 34,008 |
| Wide | 18.0399 / 18.0468 | 19.4146 / 18.6202 | 17,565,824 | 17,745,952 |
| Dependency chain | 2.2340 / 2.2087 | 2.6299 / 2.6050 | 2,289,384 | 2,311,816 |
| Long | 0.0317 / 0.0314 | 0.0340 / 0.0522 | 33,984 | 34,064 |

Current read allocations increased by 80 bytes on each two-node case, 180,128 bytes on wide and 22,432 on the chain. The latter two increases are about 1%. Current medians were slower in this sample, most consistently by about 0.4 ms for the chain. The two-node reads still have similar allocation costs across 9 and 2,049 versions. The ordinary path consumes the current checkpoint without iterating the retained history. Two process pairs are insufficient to separate the timing effects of the implementation, JIT and machine load.

## Refusals and limits

- The [verifier](../../../../src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunHistoryVerifier.cs) allows at most 100,000 versions, 100,000 reduced nodes and 128 MiB of accumulated record and receipt bytes. It also checks the final serialized checkpoint against 128 MiB. The probe observed `history-limit` for a declared head of 100,001 and for a 128 MiB dummy payload plus a nonempty receipt. The latter tests rejection before decoding. It does not demonstrate a successful 128 MiB history.
- [InMemory verification](../../../../src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.DagVerification.cs) and [repair](../../../../src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.DagRepair.cs) impose separate inventory limits, including store-wide collection checks, and check evidence image size **after** serialization. The 10-second budget covers gate acquisition and subsequent checks. A large synchronous serialization or scheduler delay can exceed a check interval. On the short case, with the gate held on another thread and the internal test budget shortened to 50 ms, five measured apply calls took a median 61.022 ms and maximum 63.083 ms. The last call returned `verification-timeout` with no plan.
- The largest measured real rebuild has almost no history and the longest measured history has just two nodes. Their costs cannot be combined to predict a safe two-dimensional limit. Additional child evidence, outbox data and provider-wide scans can make a smaller run ineligible. Rehearse the actual isolated store with its operational evidence. Preserve the original and stop if verification or replacement cannot complete under the existing limits.

## Reproduce the measurements

Use SDK 10.0.403 from the repository root with the production and test sources at `d6a7e0fb2a38e70a12a5a9c4464699dff18be46d`. Keep this report available at `$report` if checking out the earlier source. The baseline needs Git object `63cd4ae85d7dfac4a03bda85c67cdff32b95be4d`. The PowerShell below extracts the probe to a fresh scratch directory, adds it to just the certification project for these builds and stores each run's sample summary there. The boundary run uses a separate testhost and needs substantial free memory.

```powershell
$report = 'openspec/changes/rebuild-dag-run-projections/artifacts/measurements.md'
$env:TEMP = $env:TMP = $env:TMPDIR = 'C:/codex_scratch/tmp'
$env:DOTNET_PROCESSOR_COUNT = '5'
$env:DOTNET_TieredCompilation = '0'
$env:UseSharedCompilation = 'false'
$env:MSBUILDDISABLENODEREUSE = '1'
$s = "C:/codex_scratch/workflow-orca/local-execution/fold/$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $s | Out-Null
$doc = Get-Content -Raw -LiteralPath $report
foreach ($pair in @{'xml'='Probe.targets';'csharp'='Probe.cs'}.GetEnumerator()) {
    $pattern = '(?ms)^```' + $pair.Key + '\r?\n(.*?)^```'
    $source = [regex]::Match($doc,$pattern).Groups[1].Value
    if (!$source) { throw "Missing probe $($pair.Key)" }
    [IO.File]::WriteAllText("$s/$($pair.Value)", $source)
}
git show 63cd4ae8:src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunStoreRules.cs |
    Set-Content "$s/Before.cs" -Encoding utf8NoBOM
if ($LASTEXITCODE) { throw 'Baseline unavailable' }
foreach ($tag in 'before-a','ordinary-a','ordinary-b','before-b','opt-boundary','opt-final') {
    $mode = ($tag -split '-')[0]
    $env:DAG_LOG = "$s/$tag.txt"
    $env:DAG_WIDTH = if ($tag -eq 'opt-boundary') { '99999' } else { '' }
    dotnet test tests/OrcaCore.ProviderCertification -c Release -m:4 `
        -p:CustomAfterMicrosoftCommonTargets="$s/Probe.targets" -p:ArtifactsPath="$s/measure-$mode" `
        -p:DagMaintenance="$($mode -eq 'opt')" -p:MeasureBefore="$($mode -eq 'before')" `
        --filter FullyQualifiedName~ProjectionCost
    if ($LASTEXITCODE) { throw "Probe stopped on $tag" }
    Get-Content $env:DAG_LOG
}
```

<details>
<summary>Scratch probe source and MSBuild import</summary>

The timing rows contain case, operation, measured calls, median milliseconds, median allocated bytes and maximum milliseconds. Other sizes are bytes. The test only checks correctness. It has no latency pass threshold.

```xml
<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)'=='OrcaCore.ProviderCertification'">
    <Compile Include="$(MSBuildThisFileDirectory)Probe.cs" />
  </ItemGroup>
  <ItemGroup Condition="'$(MSBuildProjectName)'=='OrcaCore.Providers.InMemory' and '$(MeasureBefore)'=='true'">
    <Compile Remove="..\OrcaCore.Provider.Abstractions\Dag\Internal\DagRunStoreRules.cs" />
    <Compile Include="$(MSBuildThisFileDirectory)Before.cs" />
  </ItemGroup>
</Project>
```

```csharp
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;
public static partial class DagRunCertification
{
    public sealed partial class DagHistoryTests
    {
        [Fact]
        public async Task ProjectionCost()
        {
            var file = Environment.GetEnvironmentVariable("DAG_LOG")!;
            void Log(string s) => File.AppendAllText(file, s + "\n");
            Log($"{Environment.Version} cpu={Environment.ProcessorCount} serverGC={System.Runtime.GCSettings.IsServerGC}");
            if (int.TryParse(Environment.GetEnvironmentVariable("DAG_WIDTH"), out var width))
            {
                await Case("boundary", width, 3);
                return;
            }
            await Case("short", 2, 9);
            await Case("wide", 2048, 9);
            await Case("chain", 256, 513);
            await Case("long", 2, 2049);
#if ORCACORE_DAG_MAINTENANCE
            await Case("near", 2, 99999);
#endif
            async Task Case(string name, int n, int count)
            {
                var near = name == "near";
                var edge = name == "boundary";
                void Peak() { using var p = Process.GetCurrentProcess(); Log($"{name} peak={p.PeakWorkingSet64}"); }
                var token = TestContext.Current.CancellationToken;
                await using var sp = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
                var store = sp.GetRequiredService<IWorkflowEventStore>();
                var initial = Initial() with { CreatedAt = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch };
                var ids = Enumerable.Range(0,n).ToArray();
                bool Dep(int i) => name == "chain" && i > 0;
                var s = initial with {
                    Graph = initial.Graph with { Nodes = ids.Select(i => initial.Graph.Nodes[0] with {
                        Ordinal = i, NodeId = $"n{i}", DirectDependencies = Dep(i) ? [i-1] : [] }).ToArray() },
                    Nodes = ids.Select(i => initial.Nodes[0] with { Ordinal = i,
                        State = Dep(i) ? DagNodeStateV1.Pending : DagNodeStateV1.Ready,
                        ReadyAt = Dep(i) ? null : initial.CreatedAt }).ToArray() };
                var id = s.RunId;
                var batch = Creation(s);
                var rows = new List<DagHistoryRow>(count);
                for (int v = 1; v < count; v++)
                {
                    if (v > 1)
                    {
                        var end = v == count-1;
                        var at = s.UpdatedAt.AddTicks(1);
                        var op = Guid.NewGuid();
                        var (kind,state) = end
                            ? (DagRunRecordKindV1.CancellationRequested,DagRunStateV1.CancellationRequested)
                            : v%2==0 ? (DagRunRecordKindV1.IntegrityFaulted,DagRunStateV1.IntegrityFault)
                            : (DagRunRecordKindV1.PoisonReconciled,DagRunStateV1.Running);
                        var delta = end ? s.Nodes.Select(x => new DagRunNodeChangeV1(x.Ordinal,
                            DagNodeStateV1.Cancelled,null,null,null,null,x.ReadyAt,null,at)).ToArray() : [];
                        var r = new DagRunRecordV1(1,kind,id,op,new(v),state,null,delta,at,null);
                        s = DagRunStateReducer.Apply(s,r);
                        DagRunRecordV1[] group = [r];
                        if (end)
                        {
                            group = [r,new(1,DagRunRecordKindV1.Terminal,id,op,new(count),
                                DagRunStateV1.Cancelled,null,[],at,at)];
                            s = DagRunStateReducer.Apply(s,group[1]);
                        }
                        batch = Batch(s,group,null,[]);
                    }
                    if (!near) await Commit(store,batch,token);
                    rows.AddRange(Rows(batch));
                }
                var head = batch.DagRun!.Checkpoint;
                Log($"{name} rows={rows.Count} bytes={rows.Sum(r=>r.Payload.LongLength+r.ReceiptPayload.Length)} checkpoint={head.Payload.Length}");
                void Time(string phase, int repeats, Action run, Action? prepare=null)
                {
                    var samples = new List<(double ms,long bytes)>();
                    if (edge) repeats=1;
                    for (int i = edge ? 0 : near ? -1 : -3; i < repeats; i++)
                    {
                        prepare?.Invoke();
                        long start = GC.GetAllocatedBytesForCurrentThread();
                        var t = Stopwatch.GetTimestamp();
                        run();
                        var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                        var bytes = GC.GetAllocatedBytesForCurrentThread()-start;
                        if (i>=0) samples.Add((ms,bytes));
                    }
                    Log(FormattableString.Invariant($"{name} {phase} {repeats} {samples.Select(p=>p.ms).Order().ElementAt(repeats/2):F5} {samples.Select(p=>p.bytes).Order().ElementAt(repeats/2)} {samples.Max(p=>p.ms):F5}"));
                }
                if (!near) Time("read", n>1000 ? 31 : 101, () =>
                {
                    var read = store.LoadDagRunCheckpointAsync(batch.StreamId,token);
                    if (!read.IsCompletedSuccessfully || read.GetAwaiter().GetResult().Value.Sha256 != head.Sha256)
                        throw new InvalidDataException();
                });
#if ORCACORE_DAG_MAINTENANCE
                var reps = name=="short" ? 31 : near ? 3 : 9;
                Time("fold",reps,() =>
                {
                    using var f = new DagRunHistoryVerifier(id,count,head.Sha256,false);
                    foreach (var r in rows) if (!f.Add(r)) throw new InvalidDataException();
                    if (f.Complete(count-1).Status != DagVerificationStatus.Verified) throw new InvalidDataException();
                });
                if (near)
                {
                    using var many = new DagRunHistoryVerifier(id,100001,head.Sha256,false);
                    Log($"over-count {many.Complete(0).Reason}");
                    using var huge = new DagRunHistoryVerifier(id,count,head.Sha256,false);
                    huge.Add(rows[0] with { Payload = new byte[128*1024*1024] });
                    Log($"over-bytes {huge.Complete(0).Reason}");
                    Peak();
                    return;
                }
                var image = Capture(store,id);
                Log($"{name} image={((byte[])image.GetType().GetField("evidence",Private)!.GetValue(image)!).Length}");
                Time("verify",reps,() =>
                {
                    if (Inspect(store,id,image).Status != DagVerificationStatus.Verified) throw new InvalidDataException();
                });
                string? plan = null;
                DagVerificationReport? result = null;
                Time("apply",reps,() =>
                {
                    result = Apply(store,id,image,plan);
                    if (!edge && result.Reason!="repaired") throw new InvalidDataException(result.Reason);
                },() =>
                {
                    Damage(Run(store,id));
                    plan = Inspect(store,id,image).Plan ?? throw new InvalidDataException();
                });
                Log($"{name} result={result!.Reason} post={Inspect(store,id,image).Status}");
                if (name == "short")
                {
                    var gate = (Lock)store.GetType().GetField("gate",Private)!.GetValue(store)!;
                    using var release = new ManualResetEventSlim();
                    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var blocker = Task.Run(() => { lock (gate) { held.SetResult(); release.Wait(TimeSpan.FromSeconds(5),token); } },token);
                    try
                    {
                        await held.Task;
                        Set(store,"DagVerificationTimeout",TimeSpan.FromMilliseconds(50));
                        Time("contended",5,() => result = Apply(store,id,image,plan));
                        Log($"contended result={result.Reason} no-plan={result.Plan is null}");
                    }
                    finally { release.Set(); await blocker; }
                }
#endif
                Peak();
            }
        }
    }
}
```

</details>
