"""R03 actual source-removal controls; run serially at a clean reviewed commit."""
if not __debug__: raise RuntimeError('Source controls require enabled Python assertions.')
from pathlib import Path
import argparse, hashlib, json, subprocess, xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
AGG = 'src/OrcaCore.Durable.Hosting/ResourceLeases/SerializedResourceGovernanceAggregate.cs'
OWN = 'src/OrcaCore.Durable.Hosting/ResourceLeases/SerializedResourceGovernanceAggregate.Ownership.cs'
PROC = 'src/OrcaCore.Engine.Durable/Execution/DurableCommandProcessor.cs'
FACT = 'src/OrcaCore.Engine.Durable/ResourceGovernance/DurableResourceLeaseCommitBarriers.cs'
INIT = 'src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Initialization.cs'
MEM = 'src/OrcaCore.Providers.InMemory/InMemoryResourceGovernanceStore.cs'
RECON = 'src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.LeaseReconciliation.cs'
NS = {'t': 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}
COUNTERS = {'total','executed','passed','failed','error','timeout','aborted','inconclusive','passedButRunAborted','notRunnable','notExecuted','disconnected','warning','completed','inProgress','pending'}

def sha(data): return hashlib.sha256(data).hexdigest()
def replace_once(source, old, new):
    assert source.count(old) == 1, (old, source.count(old))
    return source.replace(old, new)

def mutate(name, source):
    if name == 'DefaultPartition':
        return replace_once(source, 'position.PartitionId,\n                obligationId,', 'ResourceGovernancePartitionId.Create("default"),\n                obligationId,')
    if name == 'GenerationPosition':
        return replace_once(source, '                position.Version,\n                ticketFacts)', '                ticketFacts.Length == 0 ? 0 : ticketFacts.Max(t => t.ProviderGeneration),\n                ticketFacts)')
    if name == 'CallerWorkflow':
        return replace_once(source, 'originalWorkflowVersion, proof.Tickets, token, proof.Position)', '(command.ExpectedStreamVersion?.Value ?? originalWorkflowVersion), proof.Tickets, token, proof.Position)')
    if name == 'LatestReservation':
        return replace_once(source, '            return MaterializeProof(stored);', '            return MaterializeProof(stored) with { Position = new(options.PartitionId, version) };')
    if name == 'RegrantPartial':
        start = source.index('            if (request.ProtectionToken is not null && (held.Length != 0 || priorOrigin is not null) &&')
        end = source.index('            if (Satisfies(held, request.Requirements))', start)
        return source[:start] + source[end:]
    if name == 'OmitWorkflowFence':
        return replace_once(source, 'guarded.AppendIfWorkflowHeadCurrentAsync(options.PartitionId, version, [record],\n                owner.InstanceId, expectedWorkflowVersion, cancellationToken)', 'store.AppendAsync(options.PartitionId, version, [record], cancellationToken)')
    if name == 'BlindGovernanceRebase':
        old = "            if (persisted.Count != expectedVersion)\n            {\n                return ValueTask.FromResult<ResourceGovernanceAppendResult>(\n                    new ResourceGovernanceAppendResult.Conflict(persisted.Count));\n            }"
        new = "            if (persisted.Count != expectedVersion)\n            {\n                for (var index = 0; index < copy.Length; index++)\n                    copy[index] = ResourceGovernanceRecord.FromPersisted(persisted.Count + index + 1L,\n                        copy[index].FormatId, copy[index].Payload, copy[index].Checksum);\n            }"
        return replace_once(source, old, new)
    if name == 'FirstTicketOnly':
        return replace_once(source, 'left.All(t => right.Any(r => SameTicketIdentity(t, r)));', 'left.Take(1).All(t => right.Any(r => SameTicketIdentity(t, r)));')
    if name == 'BodyWithoutConfirmation':
        old = '        var result = await ownership.ConfirmOwnershipAsync(owner, workflowVersion, tickets, cancellationToken).ConfigureAwait(false);'
        # Only remove the Null-gate obligation. Keep the observed cut path operational.
        return replace_once(source, old, '        if (ReferenceEquals(LeaseCertificationGate, NullDurableResourceLeaseCertificationGate.Instance)) return true;\n' + old)
    if name == 'AppendReplay':
        return replace_once(source, '                return new(MaterializeProof(prior), false);', '                await TryAppendAsync(version, "mutated-confirmation-replay", state, cancellationToken);\n                return new(MaterializeProof(prior), false);')
    if name == 'RewriteReplay':
        return replace_once(source, '                return new(MaterializeProof(prior), false);', '                return new(MaterializeProof(prior) with { Position = new(options.PartitionId, version), WorkflowVersion = expectedWorkflowVersion }, false);')
    if name == 'MutableConstructor':
        return replace_once(source, 'private IReadOnlyList<DurableResourceLeaseTicketSnapshot> tickets = Freeze(Tickets);', 'private IReadOnlyList<DurableResourceLeaseTicketSnapshot> tickets = Tickets;')
    if name == 'MutableWith':
        return replace_once(source, 'init => tickets = Freeze(value);', 'init => tickets = value;')
    if name == 'PartialLexicalAuthority':
        return replace_once(source, '            var expected = committedTickets.Select(ToPersistedTicket).ToArray();', '            IReadOnlyList<DurableLeaseTicketState> expected = obligation.LeaseTickets.Count == 0 ? committedTickets.Select(ToPersistedTicket).ToArray() : obligation.LeaseTickets;')
    if name == 'ReportLostActivation':
        old = '        if (recovered.Outcome != DurableCommandOutcome.Committed)\n        {\n            return new SuspensionRecoveryResult('
        new = '        if (recovered.Outcome != DurableCommandOutcome.Committed)\n        {\n            foreach (var activation in activations)\n                await ReportActivationAsync(context, execution, activation.Lease, recovered.StreamVersion, activation.Proof, activation.Tickets, cancellationToken).ConfigureAwait(false);\n            return new SuspensionRecoveryResult('
        return replace_once(source, old, new)
    raise ValueError(name)

# source, selector, exact TRX name, stack oracle and named real assertion
def protocol(case, oracle, message):
    return (f'FullyQualifiedName~InMemoryResourceOwnershipTests&DisplayName~{case}',
        f'OrcaCore.ProviderCertification.InMemoryResourceOwnershipTests.ResourceOwnership_Protocol(schedule: {case})', oracle, message)
def unit(method, message):
    return (f'FullyQualifiedName~ResourceOwnershipConfirmationTests.{method}',
        f'OrcaCore.ProviderCertification.ResourceOwnershipConfirmationTests.{method}', method, message)
CASES = [
    ('DefaultPartition', PROC, unit('ReservationFact_ReportsActualPartitionAndCommittedPosition', 'R03.ActualPartition:')),
    ('GenerationPosition', PROC, unit('ReservationFact_ReportsActualPartitionAndCommittedPosition', 'R03.ActualGovernancePosition:')),
    ('CallerWorkflow', PROC, protocol('ActualAdmissionCheckpoint', 'RunSpecialAsync', 'R03.CallerVsGuardedCheckpoint:')),
    ('LatestReservation', OWN, protocol('DirectAdoptionAfterDrift', 'RunSpecialAsync', 'R03.OriginalReservationPosition:')),
    ('RegrantPartial', AGG, protocol('PreJournalMissingSecond', 'AssertHead', 'R03.NoDuplicateReservation:')),
    ('OmitWorkflowFence', OWN, protocol('JournalMovesBeforeConfirmation', 'ConfirmationRaceAsync', 'R03.ConfirmationFence:')),
    ('BlindGovernanceRebase', MEM, protocol('GovernanceChangesBeforeConfirmation', 'ConfirmationRaceAsync', 'R03.ConfirmationFence:')),
    ('FirstTicketOnly', OWN, protocol('ReplacedSecondTicket', 'RunSpecialAsync', 'R03.SecondTicketConfirmationRejected:')),
    ('BodyWithoutConfirmation', PROC, unit('NullGate_ConfirmsActiveOwnershipBeforePhysicalBodyEntry', 'R03.OwnershipConfirmationPrecedesBody:')),
    ('AppendReplay', OWN, protocol('ReviewMarkReplay', 'AssertHead', 'R03.ReadOnlyConfirmationReplay:')),
    ('RewriteReplay', OWN, protocol('ReviewMarkReplay', 'RunSpecialAsync', 'R03.OriginalConfirmationPosition:')),
    ('MutableConstructor', FACT, unit('BarrierFact_ConstructorDefendsTicketSnapshot', 'R03.ImmutableConstructor:')),
    ('MutableWith', FACT, unit('BarrierFact_WithDefendsTicketSnapshot', 'R03.ImmutableWith:')),
    ('PartialLexicalAuthority', RECON, protocol('PartialCacheMissingSecond', 'RunSpecialAsync', 'R03.FullJournalOwnsMissingPool:')),
    ('ReportLostActivation', INIT, protocol('ActivationCasLoser', 'ActivationCasLoserAsync', 'R03.NoLoserActivationFact:')),
]

def run(spec, where, negative=False):
    where.mkdir(parents=True, exist_ok=False)
    selector, expected, oracle, discriminator = spec
    with (where/'native.log').open('wb') as log:
        native = subprocess.run(['dotnet','test','tests/OrcaCore.ProviderCertification','-c','Release','-warnaserror',
            '--filter',selector,'--logger','trx;LogFileName=native.trx','--results-directory',str(where)],
            cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, timeout=180)
    trx = where/'native.trx'; assert trx.is_file(), 'No native TRX: compile/setup failure is not a kill'
    document = ET.parse(trx); rows = document.findall('.//t:UnitTestResult', NS)
    assert len(rows) == 1 and rows[0].get('testName') == expected, [(r.get('testName'),r.get('outcome')) for r in rows]
    counters = document.find('.//t:ResultSummary/t:Counters', NS).attrib; assert set(counters) == COUNTERS
    counters = {k:int(v) for k,v in counters.items()}; outcome = 'Failed' if negative else 'Passed'
    assert native.returncode == (1 if negative else 0), native.returncode
    assert rows[0].get('outcome') == outcome
    for k,v in counters.items(): assert v == (1 if k in ['total','executed',outcome.lower()] else 0), (k,v)
    if negative:
        error = rows[0].find('t:Output/t:ErrorInfo', NS)
        message = error.findtext('t:Message','',NS); stack = error.findtext('t:StackTrace','',NS)
        assert discriminator in message and oracle in stack, (message,stack)
        assert 'OperationCanceledException' not in message and 'TimeoutException' not in message
    return dict(nativeExit=native.returncode, testName=expected, outcome=outcome, counters=counters,
        trxSha256=sha(trx.read_bytes()), oracle=oracle, messageDiscriminator=discriminator)

def main():
    parser=argparse.ArgumentParser(); parser.add_argument('--output',required=True); args=parser.parse_args()
    out=Path(args.output).resolve(); out.mkdir(parents=True,exist_ok=False)
    assert not subprocess.check_output(['git','status','--porcelain=v1','-z'],cwd=ROOT).strip(), 'Clean committed target required'
    revision=subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT).decode().strip()
    tree=subprocess.check_output(['git','rev-parse','HEAD^{tree}'],cwd=ROOT).decode().strip()
    registry=ROOT/'verification/tla/resource-coverage/R03-runtime-inventory.json'
    assert sha(registry.read_bytes()) == 'bf41a577aab94ad2b861597cebeafad56c19e8a5a2829b99adf55418a171d7c4'
    for entry in json.loads(registry.read_text())['sourceInputs']:
        assert sha((ROOT/entry['path']).read_bytes()) == entry['sha256'], entry['path']
    originals={name:(ROOT/name).read_bytes() for name in {entry[1] for entry in CASES}}
    for name,data in originals.items(): assert subprocess.check_output(['git','show','HEAD:'+name],cwd=ROOT) == data
    results=[]
    try:
        for name,target,spec in CASES:
            cell=out/name; cell.mkdir(); path=ROOT/target; original=originals[target]
            before=run(spec,cell/'before'); changed=mutate(name,original.decode('utf-8')).encode('utf-8'); assert changed != original
            try:
                path.write_bytes(changed)
                patch=subprocess.check_output(['git','diff','--binary','--',target],cwd=ROOT); assert patch
                patchpath=cell/'source.patch'; patchpath.write_bytes(patch)
                reverse=subprocess.run(['git','apply','--reverse','--check',str(patchpath)],cwd=ROOT,capture_output=True)
                assert reverse.returncode == 0, reverse.stderr
                killed=run(spec,cell/'mutant',True)
            finally: path.write_bytes(original)
            assert path.read_bytes() == original
            after=run(spec,cell/'after')
            results.append(dict(control=name,source=target,sourceBeforeSha256=sha(original),mutatedSha256=sha(changed),
                restoredSha256=sha(path.read_bytes()),patchSha256=sha(patch),reverseCheckExit=reverse.returncode,
                before=before,mutant=killed,after=after))
            (out/'controls.json').write_text(json.dumps(dict(status='in-progress',sourceRevision=revision,sourceTree=tree,controls=results),indent=2)+'\n')
            print(name,'killed by exact assertion; both positive flanks passed',flush=True)
    finally:
        for name,data in originals.items(): (ROOT/name).write_bytes(data)
    assert len(results) == 15
    assert subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT).decode().strip() == revision
    assert subprocess.check_output(['git','rev-parse','HEAD^{tree}'],cwd=ROOT).decode().strip() == tree
    assert not subprocess.check_output(['git','status','--porcelain=v1','-z'],cwd=ROOT).strip()
    (out/'controls.json').write_text(json.dumps(dict(status='passed',sourceRevision=revision,sourceTree=tree,
        runtimeInventorySha256=sha(registry.read_bytes()),controls=results),indent=2)+'\n')

if __name__ == '__main__': main()
