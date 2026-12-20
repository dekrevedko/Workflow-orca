using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using Dispatch = OrcaCore.Abstractions.Providers.OutboxRecordState;

namespace CommitRecovery;

internal static class Takeover
{
    private sealed record Request(string Provider, string Connection, Guid Id);

    // Hold the caller timestamp fixed. Only provider time can expire a lease.
    private static readonly OutboxClaimRequest RequestLease =
        new(2, DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(5))
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue)
        };

    private static async Task ClaimFirstAsync(IWorkflowOutboxStore store, Guid id, CancellationToken token)
    {
        CertificationClaimAdapter.SetProviderTime(store, DateTimeOffset.UnixEpoch);
        var row = (await store.ClaimAsync(RequestLease, token)).Single();
        Verify(row, id, 1);
    }

    private static void Verify(OutboxWrite row, Guid id, int attempt)
    {
        if (row.OutboxRecordId != new OutboxRecordId(id) || row.DispatchAttempt != attempt ||
            row.Kind != OutboxKinds.Continue || !row.Payload.SequenceEqual(id.ToByteArray()))
            throw new InvalidDataException($"Wrong continuation or generation {attempt}");
    }

    internal static async Task ChildAsync(CancellationToken token)
    {
        var request = JsonSerializer.Deserialize<Request>((await Console.In.ReadLineAsync(token))!)!;
        await using var services = Database.Open(request.Provider, request.Connection);
        await ClaimFirstAsync(services.GetRequiredService<IWorkflowOutboxStore>(), request.Id, token);
        Console.WriteLine(request.Id);
        await Console.Out.FlushAsync(token);
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }

    private static async Task KillOwnerAsync(Request request, CancellationToken token)
    {
        using var worker = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Assembly.GetExecutingAssembly().Location, "--claim" },
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false
        }) ?? throw new InvalidOperationException("Could not start owner");
        try
        {
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
            worker.StandardInput.Close();
            var line = await worker.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromMinutes(1), token);
            if (line != request.Id.ToString() || worker.HasExited) throw new InvalidDataException("Owner missed claim");
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    internal static async Task RunAsync(IServiceProvider first, IServiceProvider second,
        CancellationToken token, string? provider = null, string? connection = null)
    {
        foreach (bool poison in new[] { false, true })
        {
            var id = Guid.NewGuid();
            var instance = InstanceId.Parse(id.ToString());
            var record = new OutboxRecordId(id);
            var seed = await first.GetRequiredService<IWorkflowEventStore>().AppendAsync(new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(instance), ExpectedVersion = StreamVersion.Empty,
                Events = [new WorkflowStartedEvent
                {
                    EventId = EventId.Create(id.ToString()), InstanceId = instance, CommandId = new(id),
                    CausationId = new(id), DefinitionId = DefinitionId.Parse(id.ToString()),
                    DefinitionVersion = DefinitionVersion.Initial, OccurredAt = DateTimeOffset.UnixEpoch
                }],
                OutboxRecords = [new OutboxWrite(record, OutboxKinds.Continue, id.ToByteArray())]
            }, token);
            if (seed.IsFailure) throw seed.Error;
            var a = first.GetRequiredService<IWorkflowOutboxStore>();
            var b = second.GetRequiredService<IWorkflowOutboxStore>();
            if (provider == null) await ClaimFirstAsync(a, id, token);
            else await KillOwnerAsync(new(provider, connection!, id), token);
            CertificationClaimAdapter.SetProviderTime(b, DateTimeOffset.UnixEpoch.AddMilliseconds(4999));
            if ((await b.ClaimAsync(RequestLease, token)).Count != 0)
                throw new InvalidDataException("Early takeover");
            // Two independent clients contend at the exact lease boundary.
            var boundary = DateTimeOffset.UnixEpoch.AddSeconds(5);
            CertificationClaimAdapter.SetProviderTime(a, boundary);
            CertificationClaimAdapter.SetProviderTime(b, boundary);
            var left = Task.Run(() => a.ClaimAsync(RequestLease, token), token);
            var right = Task.Run(() => b.ClaimAsync(RequestLease, token), token);
            var claims = await Task.WhenAll(left, right);
            Verify(claims.SelectMany(rows => rows).Single(), id, 2);
            var owner = claims[0].Count == 1 ? a : b;
            var next = claims[0].Count == 1 ? b : a;
            if (!await owner.MarkAsync(record, 2, Dispatch.Retryable, token))
                throw new InvalidDataException("Replacement retry rejected");
            CertificationClaimAdapter.SetProviderTime(next, boundary.AddMilliseconds(1));
            Verify((await next.ClaimAsync(RequestLease, token)).Single(), id, 3);
            for (var old = 1; old <= 2; old++)
            {
                if (await owner.ReleaseAsync(record, old, token) ||
                    await owner.MarkAsync(record, old, Dispatch.Retryable, token) ||
                    await owner.MarkAsync(record, old, Dispatch.Dispatched, token) ||
                    await owner.MarkPoisonedAsync(record, old, "stale", "late", token) ||
                    (await next.GetStateAsync(record, token)).Value != Dispatch.Claimed)
                    throw new InvalidDataException($"Stale disposition accepted from {old}");
            }
            bool applied = poison
                ? await next.MarkPoisonedAsync(record, 3, "terminal", "retained", token)
                : await next.MarkAsync(record, 3, Dispatch.Dispatched, token);
            CertificationClaimAdapter.SetProviderTime(owner, DateTimeOffset.UnixEpoch.AddSeconds(20));
            if (!applied || await owner.ReleaseAsync(record, 3, token) ||
                await owner.MarkPoisonedAsync(record, 3, "overwrite", null, token) ||
                (await owner.ClaimAsync(RequestLease, token)).Count != 0)
                throw new InvalidDataException("Terminal disposition changed");
            var snapshot = (await owner.GetDispatchSnapshotAsync(record, token)).Value;
            if (snapshot.State != (poison ? Dispatch.Poisoned : Dispatch.Dispatched) ||
                snapshot.PoisonCode != (poison ? "terminal" : null) || snapshot.PoisonDetail != (poison ? "retained" : null))
                throw new InvalidDataException("Terminal evidence changed");
            Console.WriteLine($"Three generations fenced, terminal {snapshot.State}");
        }
    }
}
