"""Wire candidate C into an isolated archive of e28dca03. No public or store changes."""
from pathlib import Path
import sys
root=Path(sys.argv[1]).resolve()
here=Path(__file__).resolve().parent
assert not (root/'.git').exists() and root.name=='lab' and not (root/'Shared.cs').exists()
def get(path):return path.read_text(encoding='utf8')
def put(path,s):path.write_text(s,encoding='utf8',newline='\n')
def replace(path,a,b):
    f=root/'src'/path
    s=get(f)
    assert s.count(a)==1, a
    put(f,s.replace(a,b))
def part(s,a,b):
    i=s.index(a)
    return s[i:s.index(b,i)]
domain=get(here/'Domain.cs.txt')
matcher=get(here/'C.cs.txt')
declarations=part(domain,'enum Kind','sealed class Engine')
common=matcher[:matcher.index('// Restricted')]+'''
#if ORCACORE_CORE_CODEC_COPY
namespace TrialCore;
#else
namespace TrialProvider;
#endif
'''+declarations+'enum Signal { Reconcile }\n'+matcher[matcher.index('// Restricted'):]
put(root/'Shared.cs',common)
for assembly in ['OrcaCore.Core','OrcaCore.Provider.Abstractions']:
    replace(assembly+'/'+assembly+'.csproj','</Project>','  <ItemGroup><Compile Include="../../Shared.cs" Link="Trial/Shared.cs" /></ItemGroup>\n</Project>')
core='OrcaCore.Core/Lifecycle/LifecycleMachine.cs'
replace(core,'using System.Collections.Frozen;', 'using System.Collections.Frozen;\nusing TrialCore;\nusing S=OrcaCore.WorkflowInstanceStatus;')
replace(core,'    public static Result<','''    private static readonly Matcher<S,LifecycleTrigger,byte> Rules = new(Transitions.Select(kv =>
        new Rule<S,LifecycleTrigger,byte>(kv.Key.Current,kv.Key.Trigger,Decision<S>.Move(kv.Value,Reason.Trigger))).ToArray());
    public static Result<''')
replace(core,'        var transition = new LifecycleTransition(current, trigger);\n        if (Transitions.TryGetValue(transition, out var target))','        if (Rules.Decide(current,trigger,0).Target is { } target)')
dur='OrcaCore.Engine.Durable/Driver/'
file=dur+'LeaseConfirmationTransitions.cs'
replace(file,'using OrcaCore.Runtime.Protocol.ResourceGovernance;', '''using OrcaCore.Runtime.Protocol.ResourceGovernance;
using TrialCore;
using P=OrcaCore.Engine.Durable.Driver.ConfirmationState;
using Q=OrcaCore.Engine.Durable.Driver.ConfirmationSignal;
using L=OrcaCore.Engine.Durable.Driver.DurableLeaseObligationPhase;''')
fields=part(domain,'    readonly Matcher<P,Q,byte>', '    readonly Matcher<O,ActionId,Claim>').replace('    readonly Matcher','    private static readonly Matcher')
replace(file,'    internal static bool CanTransition',fields+'''
    internal static bool CanPublish(bool verified) =>
        lease.Decide(L.Quarantined, Signal.Reconcile, verified ? Proof.Exact : Proof.Foreign).Allowed;
    internal static bool CanTransition''')
replace(file,part(get(root/'src'/file),'        ConfirmationState? target','        next ='), '        var target = confirmation.Decide(state,signal,0).Target;\n')
replace(dur+'DurableResourceLeaseRecovery.cs','receipt.ConfirmationId is not null && MatchesRelease(instanceId, obligation, workflowTickets, receipt);','LeaseConfirmationTransitions.CanPublish(receipt.ConfirmationId is not null && MatchesRelease(instanceId, obligation, workflowTickets, receipt));')
outbox=part(domain,'    readonly Matcher<O,ActionId,Claim>','    internal Decision<S> Workflow').replace('    readonly Matcher','    private static readonly Matcher')
put(root/'src/OrcaCore.Provider.Abstractions/PublicationGate.cs','''using O=OrcaCore.Abstractions.Providers.OutboxRecordState;
namespace TrialProvider;
internal static class PublicationGate
{
'''+outbox+'''
    // The existing CurrentClaim checks current attempt, lease and worker inside the gate.
    internal static bool Permit(O state, bool entered) {
        ActionId? op=state switch {
            O.Dispatched=>ActionId.Mark, O.Retryable=>ActionId.Retry, O.Poisoned=>ActionId.Poison, _=>null
        };
        return op is { } valid && outbox.Decide(O.Claimed,valid,new(true,true,true,entered,true)).Allowed;
    }
}
''')
for path in ('OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs','OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStateEngine.cs'):
    replace(path,'''(record.Write.EnteredAttempt != dispatchAttempt ||
                     state is not (OutboxRecordState.Dispatched or OutboxRecordState.Retryable or OutboxRecordState.Poisoned))''',
        '!TrialProvider.PublicationGate.Permit(state,record.Write.EnteredAttempt == dispatchAttempt)')
