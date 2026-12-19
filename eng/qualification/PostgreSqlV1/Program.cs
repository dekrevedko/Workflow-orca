using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

var minutes = int.Parse(Environment.GetEnvironmentVariable("ORCA_V1_SOAK_MINUTES") ?? "0");
Pilot.Require(minutes is >= 0 and <= 720, "Invalid soak duration.");
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(minutes + 8));
try
{
    if (args is ["--fence-child", var key])
    {
        PilotFence.Execute(key, () =>
        {
            Console.WriteLine("INSIDE");
            Console.ReadLine();
            return new StepResult.Completed();
        });
        return 0;
    }
    if (args is ["--check-fence"])
    {
        await PilotFence.VerifyAsync(deadline.Token);
        return 0;
    }

    var database = new PilotDatabase(RequiredEnvironment("ORCA_V1_POSTGRES"), RequiredEnvironment("ORCA_V1_CONTAINER"));
    await using var sink = new EffectSink(database.Sink);
    if (args is ["--worker"])
    {
        await using var runtime = new PilotRuntime(RequiredEnvironment("ORCA_V1_WORKER_CONNECTION"), PilotDatabase.Schema, sink);
        await runtime.RunWorkerAsync(deadline.Token);
        return 0;
    }

    Pilot.Require(args.Length == 0, "Unexpected pilot arguments.");
    await new Pilot(database, sink, deadline.Token).RunAsync(TimeSpan.FromMinutes(minutes));
    Console.WriteLine("PILOT PASS");
    return 0;
}
catch (Exception failure)
{
    Console.Error.WriteLine(failure);
    return 1;
}

static string RequiredEnvironment(string key) => Environment.GetEnvironmentVariable(key)
    ?? throw new InvalidOperationException($"Missing pilot environment variable {key}.");

internal sealed class Pilot(PilotDatabase database, EffectSink sink, CancellationToken token)
{
    private const int WarmWaves = 2;
    private const int LoadWaves = 4;
    private const int PerKind = 6;
    private const int Capacity = 2;
    private const int RestoreTargetSeconds = 60;
    private readonly List<Observation> expectedEffects = [];
    private long maximumOutboxBacklog;
    private long maximumObservers;
    private int maximumReserved;
    private int next = 1;
    private int accepted;
    private int duplicates;
    private readonly Dictionary<string, Held> releasedInputs = new(StringComparer.Ordinal);
    private readonly HashSet<string> confirmed = new(StringComparer.Ordinal);

    internal async Task RunAsync(TimeSpan minimumLoad)
    {
        Record("runtime", new { dotnet = Environment.Version.ToString(), stopwatchFrequency = Stopwatch.Frequency });
        await database.InitializeAsync(token);
        await sink.InitializeAsync(token);
        await using var live = new PilotRuntime(database.Live, PilotDatabase.Schema, sink);
        await using var liveIngress = Ingress(database.Live);
        var ingress = liveIngress.GetRequiredService<IWorkflowEventIngress>();
        using var first = await Worker.StartAsync(database.Live, token);
        using var second = await Worker.StartAsync(database.Live, token);
        int[] livePids = [first.Pid, second.Pid];
        Require(first.Alive && second.Alive && first.Pid != second.Pid, "Expected two live source workers.");

        for (var wave = 1; wave <= WarmWaves; wave++)
            await RunWaveAsync(live, ingress, first, second, wave, warm: true);
        var retained = await SampleAsync(live);
        Require(expectedEffects.Count == 24 && retained.StreamEventCount >= 200 &&
            retained.CheckpointCount >= 24 && retained.DagRunCheckpointCount == 12, "Retained warm-up history missed its target.");
        Record("retained", new { events = retained.StreamEventCount, dagEvents = retained.DagRunStreamEventCount,
            checkpoints = retained.CheckpointCount, dagCheckpoints = retained.DagRunCheckpointCount, effects = expectedEffects.Count });

        var started = Stopwatch.GetTimestamp();
        var windows = 0;
        List<int> missedWindows = [];
        do
        {
            // Measure recovery after a verified drain even if a timing target was missed.
            if (!await MeasureWindowAsync(live, ingress, first, second, livePids))
                missedWindows.Add(windows + 1);
            windows++;
            Record("window", new { windows, elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds,
                first = first.Memory(), second = second.Memory(), controller = Environment.WorkingSet });
        } while (Stopwatch.GetElapsedTime(started) < minimumLoad);

        await RehearseRestoreAsync(live, ingress, first, second, livePids);
#if FIRST_RELEASE_ADVISORIES
        if (missedWindows.Count > 0) Record("loadAdvisory", new { missedWindows });
#else
        Require(missedWindows.Count == 0,
            $"Reference load missed its throughput or p95 target in windows {string.Join(", ", missedWindows)}.");
#endif
    }

    private async Task<bool> MeasureWindowAsync(PilotRuntime live, IWorkflowEventIngress ingress, Worker first, Worker second, int[] livePids)
    {
        maximumOutboxBacklog = maximumObservers = maximumReserved = 0;
        accepted = duplicates = 0;
        var wall = Stopwatch.GetTimestamp();
        List<Latency> measured = [];
        for (var wave = 1; wave <= LoadWaves; wave++)
            measured.AddRange(await RunWaveAsync(live, ingress, first, second, wave, warm: false));
        var seconds = Stopwatch.GetElapsedTime(wall).TotalSeconds;
        var dag = measured.Where(x => x.IsDag).ToArray();
        var ordinary = measured.Where(x => !x.IsDag).ToArray();
        var throughput = measured.Count / seconds;
        var dagP95 = P95(dag);
        var ordinaryP95 = P95(ordinary);
        Record("load", new { processes = livePids, samples = measured.Count, seconds, throughput, dagP95, ordinaryP95,
            accepted, duplicates, projectionReads = ordinary.Sum(x => x.ProjectionReads), maximumObservers,
            maximumReserved, maximumOutboxBacklog });
        Require(dag.Length == 24 && ordinary.Length == 24 && accepted == 48 && duplicates == 48,
            "Expected 48 measured outputs, admissions and duplicate deliveries.");
        return throughput >= 0.5 && dagP95 <= 25 && ordinaryP95 <= 25;
    }

    private async Task<Latency[]> RunWaveAsync(PilotRuntime runtime, IWorkflowEventIngress ingress,
        Worker first, Worker second, int wave, bool warm)
    {
        var dags = Task.WhenAll(Enumerable.Range(next, PerKind).Select(n => StartDagAsync(runtime, n)));
        next += PerKind;
        var workflows = Task.WhenAll(Enumerable.Range(next, PerKind).Select(n => StartOrdinaryAsync(runtime, n)));
        next += PerKind;
        await Task.WhenAll(dags, workflows);
        var d = await dags;
        var w = await workflows;
        await first.WatchAsync(d.Select(x => x.Handle.RunId.Value.ToString()), token);
        var results = w.Select(x => runtime.ObserveOutputAsync(x.Handle, token)).ToArray();
        var parked = await WaitForAdmissionAsync(runtime, d, w, requireObservers: true);
        Require(first.Alive && second.Alive, "A load worker was lost before the parked barrier.");
        await Task.WhenAll(w.Select(x => AcceptAsync(ingress, Envelope(x.Number, x.Handle.InstanceId))));

        var issued = await ReleaseDagsAsync(runtime, ingress, d, second);
        var joined = await CollectAsync(runtime, first, second);
        var completed = await Task.WhenAll(results);
        VerifyResults(joined, d.Select(x => x.Number));
        VerifyResults(completed, w.Select(x => x.Number));
        var sourcePids = new[] { first.Pid, second.Pid };
        Require(joined.All(o => o.GuardedChild == issued[o.Output.Number].Child.Value.ToString() &&
            o.Output.EnteredPid == issued[o.Output.Number].EnteredPid && sourcePids.Contains(o.Output.ResumedPid)) &&
            completed.Zip(w).All(pair => pair.First.Origin == pair.Second.Handle.InstanceId.Value.ToString() &&
                pair.First.ProjectionReads > 0 && pair.First.Output.EnteredPid == 0 && sourcePids.Contains(pair.First.Output.ResumedPid)),
            "A source result lost its execution or output wait evidence.");

        expectedEffects.AddRange(joined.Concat(completed));
        var effects = await WaitForDrainAsync(runtime, second, expectedEffects);
        var starts = d.Select(x => (x.Number, x.Start)).Concat(w.Select(x => (x.Number, x.Start))).ToDictionary();
        var latencies = joined.Select(x => Measure(x, starts[x.Output.Number], isDag: true))
            .Concat(completed.Select(x => Measure(x, starts[x.Output.Number], isDag: false))).ToArray();
        Record("wave", new { wave, warm, workers = sourcePids, parked, latencies,
            effects = effects.Where(e => starts.ContainsKey(e.Output.Number)).ToArray() });
        return latencies;
    }

    private async Task RehearseRestoreAsync(PilotRuntime live, IWorkflowEventIngress ingress, Worker first, Worker second, int[] oldPids)
    {
        var sourceDags = await Task.WhenAll(Enumerable.Range(next, Capacity + 1).Select(n => StartDagAsync(live, n)));
        var publication = await StartOrdinaryAsync(live, EffectSink.ReplayNumber);
        var beforeStop = await WaitForAdmissionAsync(live, sourceDags, [publication], requireObservers: false);
        var preCutEvent = Envelope(publication.Number, publication.Handle.InstanceId);
        await AcceptAsync(ingress, preCutEvent);
        var published = await live.ObserveOutputAsync(publication.Handle, token);
        VerifyResults([published], [publication.Number]);
        expectedEffects.Add(published);
        await UntilAsync("effect committed with retryable acknowledgement", async () =>
        {
            var pressure = await SampleAsync(live);
            return pressure.ExternalOutboxRetryableCount == 1 &&
                (await sink.ReadAsync(token)).Any(e => e.Output.Number == publication.Number) ? pressure : null;
        });

        await Task.WhenAll(first.StopAsync(token), second.StopAsync(token));
        Require(!first.Alive && !second.Alive, "Both source writers must stop before the dump.");
        var cut = await SampleAsync(live);
        var cutDags = await Task.WhenAll(sourceDags.Select(d => d.Handle.GetSnapshotAsync(token).AsTask()));
        var cutHolds = await ReadHoldsAsync(live, sourceDags);
        var cutPool = await ReadPoolAsync(live);
        var cutEffects = await sink.ReadAsync(token);
        VerifyEffects(cutEffects, expectedEffects);
        var before = cutEffects.Single(e => e.Output.Number == publication.Number);
        Require(cut.ExternalOutboxRetryableCount == 1 && cut.ExternalOutboxPendingCount == 0 && cut.ExternalOutboxClaimedCount == 0 &&
            cutPool.ReservedUnits == Capacity && cutPool.QueuedRequestCount == 1 && cutHolds.SequenceEqual(beforeStop.Held),
            "The stopped source does not contain the expected restore cut.");
        Record("cut", new { stoppedWorkers = oldPids, runs = sourceDags.Select((d,i) => new
        {
            d.Number, runId = d.Handle.RunId.Value, child = cutDags[i].Nodes[0].ChildInstanceId?.Value
        }), held = cutHolds, queued = cutPool.QueuedRequestCount, retryableOutbox = cut.ExternalOutboxRetryableCount,
            ordinaryInstance = publication.Handle.InstanceId.Value, preCutEvent = preCutEvent.EventId.Value, effect = before, events = cut.StreamEventCount,
            dagEvents = cut.DagRunStreamEventCount });

        await database.DumpAsync(token);
        var cutoffProbe = Envelope(cutHolds[0].Number, cutHolds[0].Child);
        Require(await ingress.AcceptAsync(cutoffProbe, token) is WorkflowEventAcceptanceResult.Accepted,
            "The source-only post-backup release was not accepted.");
        var restoreClock = Stopwatch.GetTimestamp();
        await database.RestoreAsync(token);
        var restoredArchiveSeconds = Stopwatch.GetElapsedTime(restoreClock).TotalSeconds;

        await using var restored = new PilotRuntime(database.Restored, PilotDatabase.Schema, sink);
        await using var restoreIngress = Ingress(database.Restored);
        var ingress2 = restoreIngress.GetRequiredService<IWorkflowEventIngress>();
        var restoredCut = await SampleAsync(restored);
        Require(cut.StreamEventCount == restoredCut.StreamEventCount && cut.DagRunStreamEventCount == restoredCut.DagRunStreamEventCount &&
            cut.CheckpointCount == restoredCut.CheckpointCount && cut.DagRunCheckpointCount == restoredCut.DagRunCheckpointCount &&
            restoredCut.ExternalOutboxRetryableCount == 1, "Restored workflow, DAG or outbox history differs from the cut.");
        var reopened = await Task.WhenAll(sourceDags.Select(async d =>
        {
            var handle = await restored.Dag.GetRunAsync(d.Handle.RunId, token);
            var replay = await restored.Dag.StartOrGetAsync(d.Number, PilotRuntime.Key(d.Number), token);
            Require(Equals(replay.GetHandleOrThrow().RunId, handle.RunId), "A restored DAG replay changed its run identity.");
            return d with { Handle = handle };
        }));
        var restoredDags = await Task.WhenAll(reopened.Select(d => d.Handle.GetSnapshotAsync(token).AsTask()));
        Require(cutDags.Select(d => d.Nodes[0].ChildInstanceId).SequenceEqual(restoredDags.Select(d => d.Nodes[0].ChildInstanceId)),
            "Restored DAG child identities changed.");
        Require((await ReadHoldsAsync(restored, reopened)).SequenceEqual(cutHolds), "Restored waits, ownership or tickets changed.");
        var restoredPool = await ReadPoolAsync(restored);
        Require(restoredPool.ReservedUnits == Capacity && restoredPool.QueuedRequestCount == 1, "Restored pool lost held or queued work.");

        var replayedPublication = (await restored.Ordinary.StartOrGetAsync(publication.Number, PilotRuntime.Key(publication.Number), token))
            .GetHandleOrThrow();
        Require(replayedPublication.InstanceId.Equals(publication.Handle.InstanceId) &&
            await replayedPublication.WaitForOutputAsync(token) == published.Output &&
            await ingress2.AcceptAsync(preCutEvent, token) is WorkflowEventAcceptanceResult.Duplicate,
            "Restored ordinary workflow or pre-cut ingress identity changed.");
        Require((await sink.ReadAsync(token)).SequenceEqual(cutEffects), "The sink changed before restoring any worker.");

        await sink.AllowAcknowledgementAsync(token);
        using var recoveredA = await Worker.StartAsync(database.Restored, token);
        using var recoveredB = await Worker.StartAsync(database.Restored, token);
        int[] newPids = [recoveredA.Pid, recoveredB.Pid];
        Require(recoveredA.Alive && recoveredB.Alive && newPids.Distinct().Count() == 2 &&
            !newPids.Intersect(oldPids).Any(), "Expected two fresh restore workers.");
        await recoveredA.WatchAsync(reopened.Select(d => d.Handle.RunId.Value.ToString()), token);
        var completedHolds = await ReleaseDagsAsync(restored, ingress2, reopened, recoveredB, cutoffProbe);
        var output = await CollectAsync(restored, recoveredA, recoveredB);
        VerifyResults(output, reopened.Select(d => d.Number));
        var continued = output.Where(o => cutHolds.Any(h => h.Number == o.Output.Number)).ToArray();
        var promoted = output.Single(o => !cutHolds.Any(h => h.Number == o.Output.Number));
        Require(output.All(o => o.GuardedChild == completedHolds[o.Output.Number].Child.Value.ToString()) &&
            continued.Length == Capacity && continued.All(o => o.Output.EnteredPid == cutHolds.Single(h => h.Number == o.Output.Number).EnteredPid &&
            oldPids.Contains(o.Output.EnteredPid) && newPids.Contains(o.Output.ResumedPid)) && newPids.Contains(promoted.Output.EnteredPid) &&
            newPids.Contains(promoted.Output.ResumedPid) && cutHolds.All(h => h.Ticket != completedHolds[promoted.Output.Number].Ticket) &&
            completedHolds.Values.Select(h => h.Ticket).Distinct().Count() == reopened.Length,
            "Restored work did not resume the protected owners and admit the queued successor with a new ticket.");

        expectedEffects.AddRange(output);
        var restoredEffects = await WaitForDrainAsync(restored, recoveredB, expectedEffects);
        var after = restoredEffects.Single(e => e.Output.Number == publication.Number);
        Require(after.Attempts > before.Attempts && (after with { Attempts = before.Attempts }) == before &&
            cutEffects.Where(e => e.EventId != before.EventId).All(restoredEffects.Contains),
            "Restored outbox did not redeliver the same effect or redispatched a settled event.");
        var restoreSeconds = Stopwatch.GetElapsedTime(restoreClock).TotalSeconds;
        Record("restored", new { archiveSeconds = restoredArchiveSeconds, restoreSeconds, workers = newPids,
            sourceOnlyEvent = cutoffProbe.EventId.Value, sourceOnlyEventAcceptedOnRestore = true,
            priorIngressDeduplicated = true, held = completedHolds.Values, outputs = output.Select(o => o.Output),
            effectBefore = before, effectAfter = after, effects = restoredEffects.Count });
#if FIRST_RELEASE_ADVISORIES
        if (restoreSeconds > RestoreTargetSeconds) Record("restoreAdvisory", new { restoreSeconds });
#else
        Require(restoreSeconds <= RestoreTargetSeconds, "Restore-to-drain exceeded 60 seconds.");
#endif
        await Task.WhenAll(recoveredA.StopAsync(token), recoveredB.StopAsync(token));
    }

    private async Task<Admission> WaitForAdmissionAsync(PilotRuntime runtime, DagStart[] dags, OrdinaryStart[] ordinary, bool requireObservers) =>
        await UntilAsync("parked wave with admitted children, waiters and queued leases", async () =>
        {
            var pool = await ReadPoolAsync(runtime);
            if (pool.ReservedUnits != Capacity || pool.QueuedRequestCount != dags.Length - Capacity) return null;
            var held = await ReadHoldsAsync(runtime, dags);
            if (held.Length != Capacity) return null;
            var ordinarySnapshots = await Task.WhenAll(ordinary.Select(o => o.Handle.GetSnapshotAsync(token).AsTask()));
            var p = await SampleAsync(runtime);
            if (p.ActiveDagRunCount != dags.Length || (requireObservers && p.ActiveDagObserverCount < dags.Length)) return null;
            var ordinaryWaiting = ordinarySnapshots.Count(s => s.Status == WorkflowInstanceStatus.Waiting &&
                s.ActiveWaits.Count == 1 && s.ActiveWaits[0].EventContract.Equals(PilotRuntime.Release));
            return ordinaryWaiting == ordinary.Length
                ? new Admission(held, pool.ReservedUnits, pool.QueuedRequestCount, ordinaryWaiting, p) : null;
        });

    private async Task<Dictionary<int, Held>> ReleaseDagsAsync(PilotRuntime runtime, IWorkflowEventIngress ingress,
        DagStart[] dags, Worker operatorWorker, WorkflowInboundEvent<int>? cutoffProbe = null)
    {
        Dictionary<int, Held> issued = [];
        while (issued.Count != dags.Length)
        {
            var waitingSince = Stopwatch.GetTimestamp();
            var current = await UntilAsync("next protected child wait", async () =>
            {
                var held = await ReadHoldsAsync(runtime, dags.Where(d => !issued.ContainsKey(d.Number)).ToArray());
                await SampleAsync(runtime);
                if (held.Length == 0 && issued.Count != 0 && Stopwatch.GetElapsedTime(waitingSince).TotalSeconds >= 3)
                    await ResolveQuarantinesAsync(runtime, operatorWorker);
                return held.Length != 0 ? held : null;
            });
            foreach (var h in current)
            {
                issued.Add(h.Number, h);
                releasedInputs.Add(h.Token, h);
            }
            await Task.WhenAll(current.Select(h => AcceptAsync(ingress,
                cutoffProbe?.EventId.Equals(ReleaseId(h.Number)) == true ? cutoffProbe : Envelope(h.Number, h.Child))));
        }
        return issued;
    }

    private async Task<Held[]> ReadHoldsAsync(PilotRuntime runtime, DagStart[] dags)
    {
        var found = await Task.WhenAll(dags.Select(async d =>
        {
            var snapshot = await d.Handle.GetSnapshotAsync(token);
            Require(snapshot.Status == DagRunStatus.Running, $"DAG {d.Number} left running state before release: {snapshot.Status}.");
            if (snapshot.Nodes[0].ChildInstanceId is not { } childId) return null;
            WorkflowInstanceHandle<Output> child;
            try { child = await runtime.Guarded.GetInstanceAsync(childId, token); }
            catch (WorkflowInstanceNotFoundException) { return null; }
            var view = await child.GetSnapshotAsync(token);
            var wait = view.ActiveWaits.SingleOrDefault(w => w.EventContract.Equals(PilotRuntime.Release));
            if (wait is null) return null;
            var state = await child.GetStateAsync<State>(token);
            var lease = await runtime.Leases.GetAsync(LeaseProtectionToken.Parse(state.Token), token);
            if (state.Number != d.Number || state.EnteredPid <= 0 || state.ResumedPid != 0 ||
                !wait.CorrelationId.Equals(PilotRuntime.Correlation(d.Number)) || lease is not { Status: DurableResourceLeaseObligationStatus.Held or DurableResourceLeaseObligationStatus.AmbiguousHeld } ||
                !lease.InstanceId.Equals(childId) || lease.Tickets is not [{ Units: 1 }] || !lease.Tickets[0].Pool.Equals(PilotRuntime.Pool))
            {
                // Preserve the original failure even when a second diagnostic read is consistent.
                object Describe(DurableResourceLeaseObligationSnapshot? sample) => new
                {
                    status = sample?.Status.ToString(), childMatches = sample?.InstanceId.Equals(childId),
                    tickets = sample?.Tickets.Select(t => new { t.Units, poolMatches = t.Pool.Equals(PilotRuntime.Pool) })
                };
                Record("holdFailure", new { expected = d.Number, state.Number, state.EnteredPid, state.ResumedPid,
                    correlationMatches = wait.CorrelationId.Equals(PilotRuntime.Correlation(d.Number)), lease = Describe(lease) });
                Record("holdRecheck", Describe(await runtime.Leases.GetAsync(LeaseProtectionToken.Parse(state.Token), token)));
                throw new InvalidOperationException("A parked DAG child lost its exact lease ticket or application wait.");
            }
            if (lease.Status == DurableResourceLeaseObligationStatus.AmbiguousHeld)
                Record("ambiguous", new { d.Number, child = childId.Value, lease.Tickets.Single().TicketId });
            var ticket = lease.Tickets.Single();
            return new Held(d.Number, childId, wait.WaitId.Value.ToString()!, lease.ProtectionToken.Value, ticket.TicketId,
                ticket.ProviderGeneration, state.EnteredPid);
        }));
        var holds = found.OfType<Held>().OrderBy(x => x.Number).ToArray();
        Require(holds.Length <= Capacity && holds.Select(h => h.Ticket).Distinct().Count() == holds.Length, "Sampled too many or duplicate held tickets.");
        return holds;
    }

    private async Task<Observation[]> CollectAsync(PilotRuntime runtime, Worker worker, Worker operatorWorker)
    {
        var results = worker.CollectAsync(token);
        while (await Task.WhenAny(results, Task.Delay(TimeSpan.FromSeconds(3), token)) != results)
        {
            token.ThrowIfCancellationRequested();
            await ResolveQuarantinesAsync(runtime, operatorWorker);
        }
        return await results;
    }

    private async Task ResolveQuarantinesAsync(PilotRuntime runtime, Worker operatorWorker)
    {
        await foreach (var lease in runtime.Leases.EnumerateOutstandingAsync(token))
        {
            if (lease.Status != DurableResourceLeaseObligationStatus.Quarantined) continue;
            var key = lease.ProtectionToken.Value;
            if (!releasedInputs.TryGetValue(key, out var released) || !released.Child.Equals(lease.InstanceId) ||
                lease.Tickets is not [{ Units: 1 } ticket] || ticket.TicketId != released.Ticket ||
                ticket.ProviderGeneration != released.Generation || !ticket.Pool.Equals(PilotRuntime.Pool) ||
                !confirmed.Add(key) || (await ReadPoolAsync(runtime)).ReservedUnits < 1)
                throw new InvalidOperationException("Unexpected quarantine or lost ticket.");
            PilotFence.Seal(key);
            await operatorWorker.ConfirmAsync(key, released.Number, token);
            Record("fenced", new { released.Number, child = lease.InstanceId.Value, ticket.TicketId, released.Generation,
                confirmedBy = operatorWorker.Pid });
        }
    }

    private async Task<IReadOnlyList<Effect>> WaitForDrainAsync(PilotRuntime runtime, Worker operatorWorker, IReadOnlyList<Observation> expected) =>
        await UntilAsync<IReadOnlyList<Effect>>("drained outbox, effects and lease obligations", async () =>
        {
            var p = await SampleAsync(runtime);
            var pool = await ReadPoolAsync(runtime);
            if (pool.ReservedUnits != 0)
                await ResolveQuarantinesAsync(runtime, operatorWorker);
            if (Backlog(p) != 0 || p.ActiveDagRunCount != 0 || p.ActiveInstanceCount != 0 ||
                pool.ReservedUnits != 0 || pool.QueuedRequestCount != 0) return null;
            var effects = await sink.ReadAsync(token);
            VerifyEffects(effects, expected);
            await foreach (var obligation in runtime.Leases.EnumerateOutstandingAsync(token))
                throw new InvalidOperationException($"Unexpected outstanding lease {obligation.Status}.");
            Record("drained", new { effects = effects.Count, dispatchAttempts = effects.Sum(e => e.Attempts),
                reservations = pool.ReservedUnits, queued = pool.QueuedRequestCount, outstanding = 0,
                externalOutboxBacklog = Backlog(p), activeInstances = p.ActiveInstanceCount, activeDags = p.ActiveDagRunCount });
            return effects;
        });

    private async Task<WorkflowOperationalPressure> SampleAsync(PilotRuntime runtime)
    {
        var value = (await runtime.Operations.GetOperatorStatisticsAsync(token)).Pressure;
        maximumOutboxBacklog = Math.Max(maximumOutboxBacklog, Backlog(value));
        maximumObservers = Math.Max(maximumObservers, value.ActiveDagObserverCount);
        Require(value.ExternalOutboxPoisonedCount == 0 && value.InternalDagPoisonedCount == 0 &&
            value.DagObserverPoisonedCount == 0 && value.ContinuationPoisonedCount == 0,
            "Observed poisoned outbox work.");
        return value;
    }

    private async Task<DurableResourcePoolSnapshot> ReadPoolAsync(PilotRuntime runtime)
    {
        var pool = await runtime.Pools.GetAsync(PilotRuntime.Pool, token);
        Require(pool.ConfiguredCapacity == Capacity && pool.ReservedUnits is >= 0 and <= Capacity && pool.ResizeDebt == 0,
            "The observed pool was over-reserved or changed capacity.");
        maximumReserved = Math.Max(maximumReserved, pool.ReservedUnits);
        return pool;
    }

    private async Task<DagStart> StartDagAsync(PilotRuntime runtime, int number)
    {
        var start = Stopwatch.GetTimestamp();
        return new DagStart(number, (await runtime.Dag.StartOrGetAsync(number, PilotRuntime.Key(number), token)).GetHandleOrThrow(), start);
    }

    private async Task<OrdinaryStart> StartOrdinaryAsync(PilotRuntime runtime, int number)
    {
        var start = Stopwatch.GetTimestamp();
        return new OrdinaryStart(number, (await runtime.Ordinary.StartOrGetAsync(number, PilotRuntime.Key(number), token)).GetHandleOrThrow(), start);
    }

    private async Task AcceptAsync(IWorkflowEventIngress ingress, WorkflowInboundEvent<int> envelope)
    {
        var first = await ingress.AcceptAsync(envelope, token);
        Require(first is WorkflowEventAcceptanceResult.Accepted, $"Release {envelope.EventId.Value} returned {first.GetType().Name}.");
        Interlocked.Increment(ref accepted);
        Require(await ingress.AcceptAsync(envelope, token) is WorkflowEventAcceptanceResult.Duplicate, "Repeated release was not deduplicated.");
        Interlocked.Increment(ref duplicates);
    }

    private async Task<T> UntilAsync<T>(string boundary, Func<Task<T?>> read) where T : class
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            while (true)
            {
                limit.Token.ThrowIfCancellationRequested();
                if (await read().WaitAsync(limit.Token) is { } found) return found;
                await Task.Delay(100, limit.Token);
            }
        }
        catch (OperationCanceledException e) when (limit.IsCancellationRequested)
        {
            throw new TimeoutException($"Pilot timed out awaiting {boundary}.", e);
        }
    }

    private static ServiceProvider Ingress(string connection) => new ServiceCollection()
        .AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(connection, PilotDatabase.Schema))
        .AddOrcaCoreDurableEventIngress().BuildServiceProvider();

    private static EventId ReleaseId(int n) => EventId.Create($"v1-release-{n}");
    private static WorkflowInboundEvent<int> Envelope(int n, InstanceId child) => WorkflowInboundEvent<int>.Create(
        PilotRuntime.Release, ReleaseId(n), PilotRuntime.Correlation(n), null, DateTimeOffset.UtcNow,
        new WorkflowEventRoute.Direct(child), n);

    private static long Backlog(WorkflowOperationalPressure p) => p.ExternalOutboxPendingCount +
        p.ExternalOutboxRetryableCount + p.ExternalOutboxClaimedCount;

    private static double P95(Latency[] samples) => samples.OrderBy(x => x.Seconds).ElementAt((int)Math.Ceiling(samples.Length * 0.95) - 1).Seconds;

    private static Latency Measure(Observation o, long start, bool isDag)
    {
        var seconds = Stopwatch.GetElapsedTime(start, o.Timestamp).TotalSeconds;
        Require(seconds > 0, "Expected a shared monotonic clock on this machine.");
        return new Latency(o.Output.Number, isDag, seconds, o.ProjectionReads);
    }

    private static void VerifyResults(Observation[] outputs, IEnumerable<int> expected) =>
        Require(outputs.Select(o => o.Output.Number).SequenceEqual(expected) &&
            outputs.All(o => o.Output.Value == o.Output.Number + 2), "Typed results did not match the submitted run identities.");

    private static void VerifyEffects(IReadOnlyList<Effect> effects, IReadOnlyList<Observation> expected) =>
        Require(effects.Count == expected.Count && effects.Select(e => e.Output.Number).Distinct().Count() == expected.Count &&
            effects.All(e => e.Attempts > 0) && effects.Select(e => (e.Output, e.Origin)).ToHashSet()
                .SetEquals(expected.Select(o => (o.Output, o.Origin))),
            "Missing, duplicated or unexpected committed sink effect.");

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static void Record(string stage, object observations) =>
        Console.WriteLine("PILOT " + JsonSerializer.Serialize(new { stage, observations }));

    private sealed record DagStart(int Number, DagRunHandle Handle, long Start);
    private sealed record OrdinaryStart(int Number, WorkflowInstanceHandle<Output> Handle, long Start);
    private sealed record Held(int Number, InstanceId Child, string Wait, string Token, string Ticket, long Generation, int EnteredPid);
    private sealed record Admission(Held[] Held, int Reserved, int Queued, int OrdinaryWaiting, WorkflowOperationalPressure Pressure);
    private sealed record Latency(int Number, bool IsDag, double Seconds, int ProjectionReads);
}
