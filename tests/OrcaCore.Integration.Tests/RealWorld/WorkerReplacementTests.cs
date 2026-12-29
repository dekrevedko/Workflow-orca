using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Examples;
using OrcaCore.Hosting;
using OrcaCore.TestSupport;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class WorkerReplacementTests(JobDatabase database) : IClassFixture<JobDatabase>
{
    [Fact]
    public async Task DeliverySignatureArrivesWhileWorkerIsOffline()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = budget.Token;
        var definition = DeliveryProof.Delivery();
        var key = StartIdempotencyKey.Create("dispatch-17");
        InstanceId id;
        using (var first = database.Worker())
        {
            await first.StartAsync(ct);
            try
            {
                var workflow = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
                var parcel = (await workflow.StartOrGetAsync("box-17", key, ct)).GetHandleOrThrow();
                var parked = await DurableObservation.ReadUntilAsync(parcel,
                    snapshot => snapshot.Status == WorkflowInstanceStatus.Waiting, ct);
                Assert.Equal(WorkflowInstanceStatus.Waiting, parked.Status);
                var wait = Assert.Single(parked.ActiveWaits);
                Assert.Equal(DeliveryProof.Signed, wait.EventContract);
                Assert.Equal(CorrelationId.Create("box-17"), wait.CorrelationId);
                id = parcel.InstanceId;
            }
            finally { await first.StopAsync(CancellationToken.None); }
        }

        var callback = database.Builder();
        callback.Services.AddOrcaCoreEventReader(DeliveryProof.Signed);
        callback.Services.AddOrcaCoreDurableEventIngress();
        using (var receiver = callback.Build())
        {
            await receiver.StartAsync(ct);
            try
            {
                var ingress = receiver.Services.GetRequiredService<IWorkflowEventIngress>();
                var proof = WorkflowInboundEvent<DeliveryProof.Signature>.Create(
                    DeliveryProof.Signed, EventId.Create("signature-17"), CorrelationId.Create("box-17"), null,
                    DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(id), new DeliveryProof.Signature("Ali"));
                Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(proof, ct));
                Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(proof, ct));
            }
            finally { await receiver.StopAsync(CancellationToken.None); }
        }

        using var replacement = database.Worker();
        await replacement.StartAsync(ct);
        try
        {
            var workflow = replacement.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
            var resumed = await workflow.GetInstanceAsync(id, ct);
            Assert.Equal(new DeliveryProof.Shipment("box-17", "Ali"), await resumed.WaitForOutputAsync(ct));
            var replay = await workflow.StartOrGetAsync("box-17", key, ct);
            Assert.Equal(id, replay.GetHandleOrThrow().InstanceId);
            Assert.Equal(WorkflowOutcomeName.Create("delivered"), (await resumed.GetSnapshotAsync(ct)).Outcome);
        }
        finally { await replacement.StopAsync(CancellationToken.None); }
    }
}
