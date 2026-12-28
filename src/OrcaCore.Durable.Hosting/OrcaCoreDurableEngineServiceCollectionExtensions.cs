using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Diagnostics;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Engine.Durable.Outbox;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting.Services;
using OrcaCore.Hosting.Diagnostics;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Engine.Durable.Dag;
using OrcaCore.Durable.Hosting.Dag;

namespace OrcaCore.Hosting;

/// <summary>Registers the durable engine and callback-only ingress roles.</summary>
public static class OrcaCoreDurableEngineServiceCollectionExtensions
{
    /// <summary>Declares a trusted payloadless reader on a durable host.</summary>
    public static IServiceCollection AddOrcaCoreEventReader(this IServiceCollection services, WorkflowEventContract contract) =>
        AddMapping(services, contract, false, null);

    /// <summary>Declares a trusted typed reader on a durable host.</summary>
    public static IServiceCollection AddOrcaCoreEventReader<T>(this IServiceCollection services, WorkflowEventContract<T> contract) =>
        AddMapping(services, contract, false, typeof(T));

    /// <summary>Declares a payloadless event mapping for external dispatch.</summary>
    public static IServiceCollection AddOrcaCoreEventWriter(this IServiceCollection services, WorkflowEventContract contract) =>
        AddMapping(services, contract, true, null);

    /// <summary>Declares a typed event mapping for external dispatch.</summary>
    public static IServiceCollection AddOrcaCoreEventWriter<T>(this IServiceCollection services, WorkflowEventContract<T> contract) =>
        AddMapping(services, contract, true, typeof(T));

    private static IServiceCollection AddMapping(IServiceCollection services, WorkflowEventContract contract,
        bool writer, Type? payloadType)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(contract);
        if (payloadType is null && contract.GetType() != typeof(WorkflowEventContract))
            throw new ArgumentException("Use the typed mapping overload.", nameof(contract));
        return services.AddSingleton(new EventAdapterMapping(contract, writer, payloadType));
    }

    /// <summary>Registers one durable engine role using one complete provider role set.</summary>
    public static OrcaCoreDurableEngineBuilder AddOrcaCoreDurableEngine(
        this IServiceCollection services,
        DurableEngineHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        var copied = options.ValidateAndCopy();
        RequireProviderRole(services);
        if (RequireAvailableOrSame(services, "durable-engine", copied))
        {
            return new OrcaCoreDurableEngineBuilder(services);
        }

        AddCommonServices(services);
        services.TryAddSingleton<ScopedReservationPromotionQueue>();
        services.TryAddSingleton<ScopedReservationPromotionPump>();
        services.TryAddSingleton(provider =>
            new SerializedResourceGovernanceAggregate(
                provider.GetRequiredService<IDurableResourceGovernanceStore>(),
                new DurableResourcePoolOptions
                {
                    PartitionId = copied.PartitionId,
                    Pools = copied.ResourcePools.Values
                        .OrderBy(pool => pool.Name.Value, StringComparer.Ordinal)
                        .ToArray()
                }, provider.GetRequiredService<IWorkflowEventStore>(), provider.GetRequiredService<TimeProvider>(),
                provider.GetService<IDurableResourceLeaseCertificationGate>(),
                provider.GetRequiredService<ScopedReservationPromotionQueue>(), ResolveAuthority(provider)));
        services.Replace(ServiceDescriptor.Singleton<IResourcePoolStore>(provider =>
            provider.GetRequiredService<SerializedResourceGovernanceAggregate>()));
        // Seed first, including before any pre-existing internal configure delegates.
        // Startup validation must see conflicting overrides regardless of their order.
        services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<DurableHostedServiceOptions>>(
            new ConfigureOptions<DurableHostedServiceOptions>(value =>
            {
                value.Policy = copied.OperatingPolicy;
                value.Grouping = copied.Grouping;
            })));
        services.AddOptions<DurableHostedServiceOptions>()
            .Validate(value => value.Matches(copied), "Hosted settings must match the registered worker.");
        // ValidateOnStart normally resolves IOptionsMonitor. Resolve the exact
        // service input once, including any direct IOptions replacement.
        services.AddOptions<WorkerStartup>()
            .Validate<IOptions<DurableHostedServiceOptions>>((_, actual) => actual.Value.Matches(copied),
                "Injected hosted settings must match the registered worker.")
            .ValidateOnStart();
        services.TryAddSingleton(provider =>
            new DurableDefinitionRegistry(copied.StructuredExecution, provider)
            {
                Contracts = provider.GetRequiredService<DurableContractBindings>(),
                Partition = copied.PartitionId.Value,
                DistributedResources = copied.ExecutionResources,
                WorkflowEventFailureLimit = copied.WorkflowEventFailureLimit,
                WorkflowEventDestination = WorkflowEventMessageDispatcher.DestinationOf(
                    provider.GetService<IWorkflowEventDispatcher>()),
                InstallCatalog = () => provider.GetRequiredService<DurableWorkflowDefinitionRegistry>()
                    .EnsureCatalogInstalled()
            });
        AddDurableCommandServices(services, copied.PartitionId.Value);
        services.TryAddSingleton(provider => new DurableWorkflowRuntime(
            provider.GetRequiredService<DurableCommandProcessor>(),
            provider.GetRequiredService<DurableDefinitionRegistry>(),
            provider.GetRequiredService<TimeProvider>(),
            new DurableDriverBudget(copied.OperatingPolicy.MaxCommandsPerSegment, copied.OperatingPolicy.MaxSegmentDuration),
            provider.GetRequiredService<IWorkflowProjectionStore>(),
            provider.GetService<IDurableDriverObserver>()));
        services.TryAddSingleton(provider =>
        {
            var registry = new DurableWorkflowDefinitionRegistry(
                provider.GetRequiredService<DurableWorkflowRuntime>(),
                provider.GetRequiredService<IWorkflowProjectionStore>(),
                provider.GetRequiredService<IWorkflowEventStore>(),
                provider.GetRequiredService<DurableCommandProcessor>(),
                provider.GetRequiredService<DurableFacadeNotificationHub>(),
                provider.GetRequiredService<TimeProvider>(),
                copied.ResourcePools.Values.Select(pool => pool.Name),
                provider.GetService<IWorkflowEventDispatcher>() is not null);
            var staged = provider.GetServices<IDurableStagedWorkflowDefinition>();
            if (provider.GetRequiredService<IDurableProviderRole>().IsDevelopmentOnly)
                registry.InstallStagedBatch(staged);
            else
                registry.StageCatalog(staged);
            return registry;
        });
        services.TryAddSingleton<IWorkflowDefinitionRegistry>(provider =>
            provider.GetRequiredService<DurableWorkflowDefinitionRegistry>());
        services.TryAddSingleton<IWorkflowEventIngress>(provider =>
            new DurableWorkflowEventIngress(
                provider.GetRequiredService<DurableWorkflowRuntime>(),
                provider.GetRequiredService<IWorkflowProjectionStore>(),
                provider.GetRequiredService<IWorkflowInboxStore>()));
        services.TryAddSingleton(provider => new DurableInboxContinuationPump(
            provider.GetRequiredService<IWorkflowInboxStore>(),
            provider.GetRequiredService<IWorkflowProjectionStore>(),
            provider.GetRequiredService<DurableWorkflowRuntime>(),
            provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<DurableContinuationWake>();
        services.TryAddSingleton(provider => new DurableContinuationPump(
            provider.GetRequiredService<IWorkflowOutboxStore>(),
            provider.GetRequiredService<DurableWorkflowRuntime>(),
            provider.GetRequiredService<DurableCommandProcessor>(),
            provider.GetRequiredService<TimeProvider>(),
            maxDriveAttemptsBeforePark: copied.OperatingPolicy.ContinuationMaxDriveAttemptsBeforePark,
            initialFailureBackoff: copied.OperatingPolicy.ContinuationInitialFailureBackoff,
            maxDegreeOfParallelism: copied.Grouping.ContinuationWorkerConcurrency,
            grouping: copied.Grouping,
            observer: provider.GetService<IDurableDriverObserver>(),
            inboxStore: provider.GetRequiredService<IWorkflowInboxStore>()));
        services.TryAddSingleton<IDurableResourcePoolManagement>(provider =>
            new DurableResourcePoolManagement(
                provider.GetRequiredService<SerializedResourceGovernanceAggregate>()));
        services.TryAddSingleton(provider =>
            new DurableResourceLeaseRecovery(
                provider.GetRequiredService<DurableCommandProcessor>(),
                provider.GetRequiredService<IWorkflowProjectionStore>(),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetService<Func<InstanceId[], CancellationToken, Task<CheckpointWrite[]>>>()));
        services.TryAddSingleton(provider =>
            new DurableResourceLeaseDiagnostics(
                provider.GetRequiredService<DurableCommandProcessor>(),
                provider.GetRequiredService<IWorkflowProjectionStore>(),
                provider.GetService<Func<InstanceId[], CancellationToken, Task<CheckpointWrite[]>>>()));
        services.TryAddSingleton<IDurableResourceLeaseRecovery, HostedDurableResourceLeaseRecovery>();
        services.TryAddSingleton<IDurableResourceLeaseDiagnostics, HostedDurableResourceLeaseDiagnostics>();
        services.TryAddSingleton<IProtectedSettlementDiagnostics, ProtectedSettlementDiagnostics>();

        services.TryAddSingleton<WorkerBacklogDiagnostics>();
        AddProgressionLoops(services);
        services.AddSingleton(new DurableEngineRoleRegistration("durable-engine", copied));
        return new OrcaCoreDurableEngineBuilder(services);
    }

    /// <summary>
    /// Registers definition-less durable event ingress using one complete provider role set.
    /// </summary>
    public static IServiceCollection AddOrcaCoreDurableEventIngress(
        this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        RequireProviderRole(services);
        if (RequireAvailableOrSame(services, "durable-event-ingress", null))
        {
            return services;
        }

        AddCommonServices(services);
        AddDurableCommandServices(services);
        services.TryAddSingleton(provider =>
        {
            var bindings = provider.GetRequiredService<DurableContractBindings>();
            bindings.InstallReaders();
            return new DurableDefinitionRegistry { Contracts = bindings };
        });
        services.TryAddSingleton<IWorkflowEventIngress>(provider =>
        {
            var definitions = provider.GetRequiredService<DurableDefinitionRegistry>();
            var runtime = new DurableWorkflowRuntime(
                provider.GetRequiredService<DurableCommandProcessor>(),
                definitions,
                provider.GetRequiredService<TimeProvider>(),
                DurableDriverBudget.Default,
                provider.GetRequiredService<IWorkflowProjectionStore>());
            return new DurableWorkflowEventIngress(
                runtime,
                provider.GetRequiredService<IWorkflowProjectionStore>(),
                provider.GetRequiredService<IWorkflowInboxStore>(),
                driveAfterAcceptance: false);
        });
        services.AddSingleton<IHostedService, DurableCallbackReadiness>();
        services.AddSingleton(new DurableEngineRoleRegistration("durable-event-ingress", null));
        return services;
    }

    private static IInstanceAuthorityStore ResolveAuthority(IServiceProvider provider) =>
        provider.GetRequiredService<IWorkflowEventStore>() as IInstanceAuthorityStore
        ?? provider.GetService<IWorkflowStartIdempotencyStore>() as IInstanceAuthorityStore
        ?? provider.GetService<IWorkflowOutboxStore>() as IInstanceAuthorityStore
        ?? provider.GetService<IWorkflowInboxStore>() as IInstanceAuthorityStore
        ?? throw new NotSupportedException("Durable execution requires a provider with instance authority.");

    private static void AddCommonServices(IServiceCollection services)
    {
        services.TryAddSingleton<IWorkflowContractCatalog>(provider =>
            provider.GetRequiredService<IWorkflowEventStore>() as IWorkflowContractCatalog
                ?? throw new NotSupportedException("A durable provider must implement the contract catalog."));
        services.TryAddSingleton(provider => new DurableContractBindings(
            provider.GetRequiredService<IWorkflowContractCatalog>(),
            provider.GetServices<EventAdapterMapping>(),
            provider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IWorkflowEventDispatcher)),
            new ProtectedExecutionPolicies(provider.GetServices<ProtectedEffectPolicy>().Select(p => p.ToInternal()),
                provider.GetServices<IProtectedEffectReader>().Select(r => new ProtectedEffectReaderAdapter(r)))));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ILoggerFactory>(_ => NullLoggerFactory.Instance);
        services.TryAddSingleton(typeof(ILogger<>), typeof(Logger<>));
    }

    private static void AddDurableCommandServices(IServiceCollection services, string? partition = null)
    {
        services.TryAddSingleton(provider => new DurableFacadeNotificationHub(
            provider.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None));
        services.TryAddSingleton<DurableRuntimeTelemetryObserver>();
        services.TryAddSingleton<IWorkflowRuntimeObserver>(provider =>
            new CompositeWorkflowRuntimeObserver(
                provider.GetRequiredService<DurableFacadeNotificationHub>(),
                provider.GetRequiredService<DurableRuntimeTelemetryObserver>()));
        services.TryAddSingleton<IOutboxPumpObserver>(provider =>
            provider.GetRequiredService<DurableRuntimeTelemetryObserver>());
        services.TryAddSingleton<IDurableDriverObserver>(provider =>
            provider.GetRequiredService<DurableRuntimeTelemetryObserver>());
        services.TryAddSingleton(provider => new DurableCommandRuntime(
            provider.GetRequiredService<IWorkflowEventStore>(),
            provider.GetService<IResourcePoolStore>())
        {
            Partition = partition,
            ContinuationWake = provider.GetService<DurableContinuationWake>(),
            // An event-store decorator must not silently disable distributed fencing.
            AuthorityPort = ResolveAuthority(provider)
        });
        services.TryAddSingleton(provider => new DurableCommandProcessor(
            provider.GetRequiredService<DurableCommandRuntime>(),
            provider.GetRequiredService<IWorkflowRuntimeObserver>())
        {
            // Host clocks schedule observations. The provider decides durable deadlines,
            // even when an application has replaced TimeProvider for its own code.
            DeadlineClock = TimeProvider.System,
            Definitions = provider.GetService<DurableDefinitionRegistry>(),
            TryEnterActivity = provider.GetService<Func<InstanceId, Action<Exception?>, CancellationToken, ValueTask<IAsyncDisposable?>>>(),
            LeaseCertificationGate = provider.GetService<IDurableResourceLeaseCertificationGate>() ?? NullDurableResourceLeaseCertificationGate.Instance
        });
    }

    private static void AddProgressionLoops(IServiceCollection services)
    {
        services.TryAddSingleton<DurableDagHostIdentity>();
        services.TryAddSingleton<DurableDagRunInputCatalog>();
        services.TryAddSingleton(provider =>
        {
            _ = provider.GetRequiredService<IWorkflowDefinitionRegistry>();
            return new DurableDagRunStore(provider.GetRequiredService<IWorkflowEventStore>(),
                provider.GetRequiredService<DurableDefinitionRegistry>(),
                provider.GetRequiredService<DurableDagRunInputCatalog>(), provider.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton(provider => new DurableDagMappingReader(
            provider.GetRequiredService<DurableDagRunStore>(), provider.GetRequiredService<DurableDagRunInputCatalog>(),
            provider.GetRequiredService<DurableDefinitionRegistry>()));
        services.TryAddSingleton(provider => new DurableDagRunCancellation(
            provider.GetRequiredService<IWorkflowEventStore>(), provider.GetRequiredService<DurableDagRunStore>(),
            provider.GetRequiredService<DurableDagRunTurns>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(provider => new DurableDagAdmission(
            provider.GetRequiredService<IWorkflowEventStore>(), provider.GetRequiredService<DurableDagRunStore>(),
            provider.GetRequiredService<DurableDagMappingReader>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(provider => new DurableDagNotifications(
            provider.GetRequiredService<IWorkflowEventStore>(), provider.GetRequiredService<DurableDagRunStore>(),
            provider.GetRequiredService<DurableDagHostIdentity>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(provider => new DurableDagIntegrity(
            provider.GetRequiredService<IWorkflowEventStore>(), provider.GetRequiredService<DurableDagRunStore>(),
            provider.GetRequiredService<DurableDagChildEngine>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(provider => new DurableDagRunBridge(
            provider.GetRequiredService<DurableDagRunStore>(), provider.GetRequiredService<DurableDagRunInputCatalog>(),
            provider.GetRequiredService<DurableDagMappingReader>(), provider.GetRequiredService<DurableDagAdmission>(),
            provider.GetRequiredService<DurableDagRunTurns>(), provider.GetRequiredService<DurableDagRunCancellation>(),
            provider.GetRequiredService<DurableDagNotifications>(), provider.GetRequiredService<DurableDagChildEngine>(),
            provider.GetRequiredService<DurableFacadeNotificationHub>(), provider.GetRequiredService<DurableDagChildCoordinator>(),
            provider.GetRequiredService<DurableDagIntegrity>()));
        services.TryAddSingleton<IDurableDagRunBridgeV1>(provider => provider.GetRequiredService<DurableDagRunBridge>());
        services.TryAddSingleton(provider => new DurableDagFacade(
            provider.GetRequiredService<DurableDagRunStore>(), provider.GetRequiredService<DurableDagRunInputCatalog>(),
            provider.GetRequiredService<DurableDagNotifications>(), provider.GetRequiredService<DurableDagRunCancellation>()));
        services.TryAddSingleton(provider => new DurableDagRunTurns(
            provider.GetRequiredService<IWorkflowEventStore>(), provider.GetRequiredService<DurableDagHostIdentity>(),
            provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(provider =>
        {
            _ = provider.GetRequiredService<IWorkflowDefinitionRegistry>(); // Install the staged catalog before child work.
            return new DurableDagChildEngine(provider.GetRequiredService<IWorkflowEventStore>(),
                provider.GetRequiredService<DurableDefinitionRegistry>(), provider.GetRequiredService<DurableCommandProcessor>(),
                provider.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton(provider => new DurableDagChildCoordinator(
            provider.GetRequiredService<IWorkflowEventStore>(), provider.GetRequiredService<DurableDagChildEngine>(),
            provider.GetRequiredService<DurableDagRunTurns>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IDurableDagChildHandler>(provider => provider.GetRequiredService<DurableDagChildCoordinator>());
        services.TryAddSingleton(provider => new DurableDagChildPump(provider.GetRequiredService<IWorkflowOutboxStore>(),
            provider.GetRequiredService<IDurableDagChildHandler>(), provider.GetService<IOutboxPumpObserver>()));
        services.TryAddSingleton(provider => new DurableDagReadyPump(provider.GetRequiredService<IWorkflowEventStore>(),
            provider.GetRequiredService<IWorkflowOutboxStore>(), provider.GetRequiredService<DurableDagHostIdentity>(),
            provider.GetService<IDurableDagReadySinkV1>(), provider.GetRequiredService<DurableDagNotifications>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DurableDagPumpHostedService>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, OrcaCoreDurableWorkflowCatalogReadinessHostedService>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, OrcaCoreContinuationPumpHostedService>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, OrcaCoreTimerHostedService>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, OrcaCoreOperationalSweepHostedService>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, OrcaCoreWorkflowEventOutboxPumpHostedService>());

        if (services.Any(descriptor => descriptor.ServiceType == typeof(IMessageDispatcher)))
        {
            services.TryAddSingleton(provider => new DurableOutboxPump(
                provider.GetRequiredService<IWorkflowOutboxStore>(),
                provider.GetRequiredService<IMessageDispatcher>(),
                provider.GetService<IOutboxPumpObserver>(),
                provider.GetRequiredService<TimeProvider>()));
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, OrcaCoreOutboxPumpHostedService>());
        }
    }

    private static IDurableProviderRole RequireProviderRole(IServiceCollection services)
    {
        var roles = services
            .Where(descriptor => descriptor.ServiceType == typeof(IDurableProviderRole))
            .Select(descriptor => descriptor.ImplementationInstance as IDurableProviderRole)
            .Where(role => role is not null)
            .Cast<IDurableProviderRole>()
            .ToArray();
        return roles.Length switch
        {
            1 => roles[0],
            0 => throw new InvalidOperationException(
                "A complete durable provider role must be registered before the durable host role."),
            _ => throw new InvalidOperationException(
                "Exactly one complete durable provider role may be registered.")
        };
    }

    private static bool RequireAvailableOrSame(
        IServiceCollection services,
        string requestedRole,
        ValidatedDurableEngineHostOptions? options)
    {
        if (services.Any(descriptor =>
                descriptor.ServiceType.FullName == "OrcaCore.Hosting.EngineRoleRegistration"))
        {
            throw new InvalidOperationException(
                $"OrcaCore engine role 'ephemeral-engine' is already registered; '{requestedRole}' cannot be combined with it.");
        }

        var existing = services
            .Where(descriptor => descriptor.ServiceType == typeof(DurableEngineRoleRegistration))
            .Select(descriptor => descriptor.ImplementationInstance as DurableEngineRoleRegistration)
            .FirstOrDefault(marker => marker is not null);
        if (existing is null)
        {
            return false;
        }

        if (string.Equals(existing.Role, requestedRole, StringComparison.Ordinal) &&
            SameProfile(existing.Options, options))
        {
            return true;
        }

        throw new InvalidOperationException(
            $"OrcaCore durable role '{existing.Role}' is already registered; '{requestedRole}' cannot be combined with it.");
    }

    private sealed class WorkerStartup;

    private static bool SameProfile(ValidatedDurableEngineHostOptions? left, ValidatedDurableEngineHostOptions? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return DurableDefinitionRegistry.SameResources(left.ExecutionResources, right.ExecutionResources) &&
            left.WorkflowEventFailureLimit == right.WorkflowEventFailureLimit &&
            left.Grouping == right.Grouping && left.OperatingPolicy == right.OperatingPolicy &&
            left.StructuredExecution.MaxConcurrentExecutionPathsPerInstance == right.StructuredExecution.MaxConcurrentExecutionPathsPerInstance &&
            string.Equals(left.PartitionId.Value, right.PartitionId.Value, StringComparison.Ordinal) &&
            left.StructuredExecution.StepThrottles.Count == right.StructuredExecution.StepThrottles.Count &&
            left.StructuredExecution.StepThrottles.All(throttle => right.StructuredExecution.StepThrottles.Any(candidate =>
                candidate.StepType == throttle.StepType && candidate.MaxConcurrency == throttle.MaxConcurrency)) &&
            left.ResourcePools.Count == right.ResourcePools.Count &&
            left.ResourcePools.All(pair => right.ResourcePools.TryGetValue(pair.Key, out var pool) &&
                pool.Capacity == pair.Value.Capacity && pool.ReviewAfter == pair.Value.ReviewAfter);
    }
}

/// <summary>Stages immutable durable definitions for one engine host.</summary>
public sealed class OrcaCoreDurableEngineBuilder
{
    private readonly IServiceCollection services;

    internal OrcaCoreDurableEngineBuilder(IServiceCollection services)
    {
        this.services = services ?? throw new ArgumentNullException(nameof(services));
    }

    public OrcaCoreDurableEngineBuilder AddWorkflow<TInput>(
        DurableWorkflowDefinition<TInput> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        services.AddSingleton<IDurableStagedWorkflowDefinition>(
            new DurableStagedWorkflowDefinition<TInput>(definition));
        return this;
    }

    public OrcaCoreDurableEngineBuilder AddWorkflow<TInput, TOutput>(
        DurableWorkflowDefinition<TInput, TOutput> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        services.AddSingleton<IDurableStagedWorkflowDefinition>(
            new DurableStagedWorkflowDefinition<TInput, TOutput>(definition));
        return this;
    }
}

internal sealed class OrcaCoreDurableWorkflowCatalogReadinessHostedService : IHostedLifecycleService
{
    private readonly IWorkflowDefinitionRegistry registry;
    private readonly IDurableProviderRole providerRole;
    private readonly IWorkflowContractCatalog catalog;
    private readonly ILogger<OrcaCoreDurableWorkflowCatalogReadinessHostedService> logger;
    private readonly IHostEnvironment? environment;

    public OrcaCoreDurableWorkflowCatalogReadinessHostedService(
        IWorkflowDefinitionRegistry registry,
        IDurableProviderRole providerRole,
        IWorkflowContractCatalog catalog,
        ILogger<OrcaCoreDurableWorkflowCatalogReadinessHostedService> logger,
        IHostEnvironment? environment = null)
    {
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        this.providerRole = providerRole;
        this.catalog = catalog;
        this.logger = logger;
        this.environment = environment;
    }

    // The lifecycle phase precedes every worker, even with concurrent starts.
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RecoveryRules.RequireProvider(catalog);
        await catalog.InitializeAsync(cancellationToken).ConfigureAwait(false);
        (registry as DurableWorkflowDefinitionRegistry)?.EnsureCatalogInstalled();
    }

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var isExplicitDevelopmentOrTest = environment is not null &&
            (environment.IsDevelopment() || environment.IsEnvironment("Test") || environment.IsEnvironment("Testing"));
        if (providerRole.IsDevelopmentOnly && !isExplicitDevelopmentOrTest)
            OrcaCoreHostedServiceLog.DevelopmentOnlyProviderUsed(logger, providerRole.Name);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed record DurableEngineRoleRegistration(
    string Role,
    ValidatedDurableEngineHostOptions? Options);

internal sealed class DurableCallbackReadiness(IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var catalog = services.GetRequiredService<IWorkflowContractCatalog>();
        RecoveryRules.RequireProvider(catalog);
        await catalog.InitializeAsync(cancellationToken).ConfigureAwait(false);
        _ = services.GetRequiredService<IWorkflowEventIngress>();
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
