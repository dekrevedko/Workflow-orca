using OrcaCore;
using OrcaCore.Dag;

internal sealed class DocumentWorkflows
{
    public DefinitionId SubscriberId { get; } = DefinitionId.New();
    public DurableWorkflowDefinition<Job, Verdict> Review { get; }
    public DurableWorkflowDefinition<Decision, Decision> FinalizeDocument { get; }
    public DurableWorkflowDefinition<Subscription, Subscription> Subscriber { get; }

    public DocumentWorkflows()
    {
        Review = Workflow.Durable<Verdict>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Job>(j => new Verdict(j, false))
            .CompleteWithin(TimeSpan.FromMinutes(3))
            .Publish(Events.Requested, s => CorrelationId.Create(s.Value.Job.Key), s => s.Value.Job)
            .Wait(Events.Completed, s => CorrelationId.Create(s.Value.Job.Key)).Then<ReadReview>()
            .End(s => s.Value).Build();
        FinalizeDocument = Workflow.Durable<Decision>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Decision>(d => d)
            .Publish(Events.Decided, s => CorrelationId.Create($"document-{s.Value.Id}"), s => s.Value)
            .End(s => s.Value).Build();
        Subscriber = Workflow.Durable<Subscription>(SubscriberId, DefinitionVersion.Initial)
            .Init<Subscription>(s => s)
            .Wait(Events.Activate, s => Events.Subscriber(s.Value))
            .Wait(Events.Summary, s => Events.Batch(s.Value.Batch))
            .Then<ReadSummary>().End(s => s.Value).Build();
    }

    public DagDefinitionHandle<Document> Register(IDagDefinitionRegistry registry, out DagNodeRef<Decision> end)
    {
        var graph = OrcaCore.Dag.Dag.Define<Document>(DefinitionId.New(), DefinitionVersion.Initial);
        var manager = graph.Node(DagNodeId.Create("manager"), Review.Reference).MapInput(c => new Job(c.RunInput, "manager"));
        var compliance = graph.Node(DagNodeId.Create("compliance"), Review.Reference).MapInput(c => new Job(c.RunInput, "compliance"));
        var signature = graph.Node(DagNodeId.Create("signature"), Review.Reference).MapInput(c => new Job(c.RunInput, "signature"));
        end = graph.Node(DagNodeId.Create("decision"), FinalizeDocument.Reference)
            .DependsOn(manager, compliance, signature).MapInput(c =>
                Decision.Join(c.RunInput, c.OutputOf(manager), c.OutputOf(compliance), c.OutputOf(signature)));
        return registry.Register(graph.Build()).GetHandleOrThrow();
    }
}
