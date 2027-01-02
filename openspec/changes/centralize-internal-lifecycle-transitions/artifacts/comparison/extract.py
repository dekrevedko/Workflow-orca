"""Reconstruct the frozen reference functions and inputs from the reviewed source."""
from pathlib import Path
import sys
repo = Path(sys.argv[1]).resolve()
lab = Path(sys.argv[2]).resolve()
here = Path(__file__).resolve().parent
def read(path):
    return (repo / 'src' / path).read_text(encoding='utf-8-sig')
def segment(text, start, end):
    i = text.index(start)
    return text[i:text.index(end, i)]
core = read('OrcaCore.Core/Lifecycle/LifecycleMachine.cs')
repair = read('OrcaCore.Engine.Durable/Driver/LeaseConfirmationTransitions.cs')
election = read('OrcaCore.Core/Concurrency/InstanceDecisionOrder.cs')
status = read('OrcaCore.Abstractions/Facades/WorkflowFacadeContracts.cs')
outbox = read('OrcaCore.Provider.Abstractions/ProviderCommitContracts.cs')
def enum(s, name):
    i=s.index('enum '+name)
    return s[i:s.index('}',i)+1]+'\n'
common = 'using System.Collections.Frozen;\n' + enum(status, 'WorkflowInstanceStatus') + enum(outbox, 'OutboxRecordState')
common += enum(read('OrcaCore.Core/Lifecycle/LifecycleTrigger.cs'),'LifecycleTrigger')
common += enum(repair,'ConfirmationSignal')+enum(repair,'ConfirmationState')
common += enum(read('OrcaCore.Engine.Durable/Driver/DurableLeaseObligationPhase.cs'),'DurableLeaseObligationPhase')
common += election[election.index('internal enum InstanceDecision'):] + '\n'
ref = 'readonly record struct LifecycleTransition(WorkflowInstanceStatus Current,LifecycleTrigger Trigger);\nstatic class Reference {\n'
ref += segment(core,'    public static readonly FrozenDictionary','    public static readonly FrozenSet').replace('global::OrcaCore.','')
ref += segment(repair,'    internal static bool CanTransition','    // A retry') + '}\n'
for name in ['Control','A','B','C']:
    dest=lab/name
    dest.mkdir(parents=True,exist_ok=True)
    for src in here.glob('*.txt'):
        if not src.name.endswith(('.cs.txt','.csproj.txt')): continue
        if src.name[0:2] in ('A.','B.','C.') and not src.name.startswith(name+'.'): continue
        (dest/src.stem).write_bytes(src.read_bytes())
    (dest/'Reference.cs').write_text(common+ref,encoding='utf8')
