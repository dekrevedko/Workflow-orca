using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class ProtectedStepLeaseRecoveryTests
{
    private sealed record Admission(Guid Instance, string Lease, string Operation, int Attempt, int Pid);
    private sealed class ProtectedStep(Func<Admission, Task> run, Action? onEntry = null) : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            onEntry?.Invoke();
            // This submitter deliberately ignores its workflow cancellation token.
            Assert.NotNull(context.ResourceLease);
            var admission = new Admission(context.Execution.WorkflowInstanceId.Value, context.ResourceLease.ProtectionToken.Value,
                context.Execution.OperationId.Value, context.Execution.AttemptNumber, Environment.ProcessId);
            await run(admission);
            context.ReplaceState(99);
            return new StepResult.Completed();
        }
    }

    private static DurableWorkflowDefinition<int, int> Definition() =>
        Workflow.Durable<int>(DefinitionId.Parse("d5634778-ee93-46e7-b90a-c7ac984b317b"), DefinitionVersion.Initial)
            .Init<int>(value => value)
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)), lease => lease.Then<ProtectedStep>())
            .End(state => state.Value).Build();

    private static async Task<ServiceProvider> HostAsync(string provider, string connection, ProtectedStep step,
        DurableWorkflowDefinition<int, int> definition, CancellationToken token, DagEventStoreProbe? probe = null)
    {
        var services = new ServiceCollection();
        Type options;
        if (provider == "PostgreSql")
        {
            services.AddOrcaCorePostgreSqlDurableProvider(new(connection, "public"));
            options = typeof(PostgreSqlDurableProviderOptions);
        }
        else
        {
            Assert.Equal("SqlServer", provider);
            services.AddOrcaCoreSqlServerDurableProvider(new(connection, "protected_step"));
            options = typeof(SqlServerDurableProviderOptions);
        }
        if (probe is not null)
        {
            var port = services.Single(descriptor => descriptor.ServiceType == typeof(IWorkflowEventStore));
            services.AddSingleton<IWorkflowEventStore>(sp =>
            {
                probe.Inner = (IWorkflowEventStore)port.ImplementationFactory!(sp);
                return probe;
            });
        }
        services.AddSingleton(step);
        services.AddOrcaCoreEventReader(WorkflowEventContract.Create(
            EventName.Create("ResourcePoolGranted"), EventContractVersion.Initial));
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions { PartitionId = Partition,
                Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromHours(1))] }
        }).AddWorkflow(definition);
        var host = services.BuildServiceProvider();
        // Facade drives only. No other executor can submit for the stopped owner after the worker exits.
        await host.GetServices<IHostedService>().Single(service => service.GetType().Assembly == options.Assembly).StartAsync(token);
        return host;
    }

    public static bool IsOwnerWorker => Environment.GetEnvironmentVariable("ORCA_PROTECTED_STEP_DIRECTORY") is not null;

    [Fact(Explicit = true, SkipUnless = nameof(IsOwnerWorker), Skip = "Invoked by the protected-step overlap controller.")]
    public async Task OwnerWorker()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        var directory = Environment.GetEnvironmentVariable("ORCA_PROTECTED_STEP_DIRECTORY")!;
        var provider = Environment.GetEnvironmentVariable("ORCA_PROTECTED_STEP_PROVIDER")!;
        var connection = Environment.GetEnvironmentVariable("ORCA_PROTECTED_STEP_CONNECTION")!;
        if (Environment.GetEnvironmentVariable("ORCA_PROTECTED_STEP_CUT") is { } cut)
        {
            await SeedMissingObligationAsync(provider, connection, directory, cut, token);
            return;
        }

        var resource = new JobResource(provider, connection);
        Admission? entered = null;
        Task? submission = null;
        async Task SubmitWhenReleasedAsync(Admission admission)
        {
            while (!File.Exists(Path.Combine(directory, "submit")))
                await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
            await resource.SubmitAsync(admission, token);
        }

        var step = new ProtectedStep(async admission =>
        {
            Assert.Null(entered);
            entered = admission;
            submission = SubmitWhenReleasedAsync(admission);
            var path = Path.Combine(directory, "admitted.json");
            await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(admission), token);
            File.Move(path + ".tmp", path);
            // The worker can return from the step before an already-issued
            // external request arrives. Its process still owns that request.
            while (!File.Exists(Path.Combine(directory, "return-step")))
                await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
        });
        var definition = Definition();
        // A bounded drive can stop before user admission. A fresh facade re-drives the same key.
        do
        {
            await using var host = await HostAsync(provider, connection, step, definition, token);
            var handle = host.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
            var started = (await handle.StartOrGetAsync(1, StartIdempotencyKey.Create("owner"), token)).GetHandleOrThrow();
            if (entered is not null)
            {
                Assert.Equal(entered.Instance, started.InstanceId.Value);
                // A forced stop can release the drive before the physical body returns.
                // Keep the real provider alive through the late return acknowledgement.
                var store = host.GetRequiredService<IWorkflowEventStore>();
                while (!await ProviderCertification.PhysicalActivityProbe.HasReturnedAsync(
                    store, entered.Instance, entered.Operation, entered.Attempt, token))
                    await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
            }
        } while (entered is null);
        await File.WriteAllTextAsync(Path.Combine(directory, "step-returned"), "", token);
        await submission!;
        await File.WriteAllTextAsync(Path.Combine(directory, "returned.json"), JsonSerializer.Serialize(entered), token);
    }

    private sealed class OwnerProcess : IAsyncDisposable
    {
        private readonly Process process;
        private readonly string directory;
        private readonly Task<string> output;
        private readonly Task<string> errors;
        internal OwnerProcess(string provider, string connection, string directory, string? cut = null)
        {
            this.directory = directory;
            var info = new ProcessStartInfo("dotnet")
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            var type = typeof(ProtectedStepLeaseRecoveryTests);
            foreach (var argument in new[] { type.Assembly.Location, "-explicit", "only", "-method", $"{type.FullName}.{nameof(OwnerWorker)}" })
                info.ArgumentList.Add(argument);
            info.Environment["ORCA_PROTECTED_STEP_DIRECTORY"] = directory;
            info.Environment["ORCA_PROTECTED_STEP_PROVIDER"] = provider;
            info.Environment["ORCA_PROTECTED_STEP_CONNECTION"] = connection;
            if (cut is not null) info.Environment["ORCA_PROTECTED_STEP_CUT"] = cut;
            process = Process.Start(info)!;
            output = process.StandardOutput.ReadToEndAsync();
            errors = process.StandardError.ReadToEndAsync();
        }

        internal async Task<Admission> AtGateAsync(CancellationToken token)
        {
            var path = await WaitForFileAsync("admitted.json", token);
            var admission = JsonSerializer.Deserialize<Admission>(await File.ReadAllTextAsync(path, token))!;
            Assert.Equal(process.Id, admission.Pid);
            Assert.NotEqual(Environment.ProcessId, process.Id);
            return admission;
        }

        internal int Id => process.Id;

        internal async Task<string> WaitForFileAsync(string name, CancellationToken token)
        {
            var path = Path.Combine(directory, name);
            while (!File.Exists(path))
            {
                if (process.HasExited) throw new InvalidOperationException($"Worker exited before gate: {await output} {await errors}");
                await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
            }
            return path;
        }

        internal async Task ReturnStepAsync(CancellationToken token)
        {
            Assert.False(process.HasExited);
            await File.WriteAllTextAsync(Path.Combine(directory, "return-step"), "", token);
            await WaitForFileAsync("step-returned", token);
        }

        internal async Task ResumeAndJoinAsync(Admission admission, CancellationToken token)
        {
            Assert.False(process.HasExited);
            await File.WriteAllTextAsync(Path.Combine(directory, "submit"), "", token);
            await process.WaitForExitAsync(token);
            Assert.True(process.ExitCode == 0, $"{await output} {await errors}");
            Assert.Equal(admission, JsonSerializer.Deserialize<Admission>(
                await File.ReadAllTextAsync(Path.Combine(directory, "returned.json"), token)));
        }

        internal async Task KillAndJoinAsync()
        {
            Assert.False(process.HasExited);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            Assert.NotEqual(0, process.ExitCode);
        }

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited)
                await KillAndJoinAsync();
            process.Dispose();
        }
    }
}
