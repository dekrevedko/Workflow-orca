"""R04 actual source-removal controls; run serially at a clean reviewed commit."""
if not __debug__: raise RuntimeError('Source controls require enabled Python assertions.')
from pathlib import Path
import argparse, hashlib, json, subprocess, xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
NS = {'t': 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}
COUNTERS = {'total','executed','passed','failed','error','timeout','aborted','inconclusive','passedButRunAborted','notRunnable','notExecuted','disconnected','warning','completed','inProgress','pending'}

def sha(data): return hashlib.sha256(data).hexdigest()
def replace_once(source, old, new):
    assert source.count(old) == 1, (old, source.count(old))
    return source.replace(old, new)

HANDLER = 'src/OrcaCore.Engine.Durable/Aggregates/DurableResourcePoolCommandHandler.cs'
MATERIALIZER = 'src/OrcaCore.Engine.Durable/Execution/DurableCommitMaterializer.cs'
INGRESS = 'src/OrcaCore.Engine.Durable/Facade/DurableWorkflowEventIngressCore.cs'
RECOVERY = 'src/OrcaCore.Engine.Durable/Execution/DurableScopedReservationRecovery.cs'

def mutate(name, source):
    if name == 'QueuedResumeNotConsumed':
        return replace_once(source, '        DurableWaitTimerCommandHandler.AddResumeConsumedEvents(',
            '        if (acquireResult.Status == ResourcePoolAcquireStatus.Granted)\n            DurableWaitTimerCommandHandler.AddResumeConsumedEvents(')
    if name == 'MatchedContinueSuppressed':
        return replace_once(source, '        if (decision.Events.Count == 0 && !HasRunnableEnvelopeWork(decision.Checkpoint))',
            '        if (decision.Events.Any(e => e is WorkflowWaitMatchedEvent)) return [];\n        if (decision.Events.Count == 0 && !HasRunnableEnvelopeWork(decision.Checkpoint))')
    if name == 'DuplicateCorrelationDeliverySuppressed':
        return replace_once(source, '            if (classified is WorkflowEventAcceptanceResult.Duplicate)',
            '            if (classified is WorkflowEventAcceptanceResult.Duplicate && inboundEvent.Route is not WorkflowEventRoute.Correlation)')
    if name == 'TerminalDirectCleanupSuppressed':
        return replace_once(source, 'InboxTargetPoisonOperations = CreatesTerminalState(decision.Events)',
            'InboxTargetPoisonOperations = CreatesTerminalState(decision.Events) && decision.Events.Count == 0')
    if name == 'PromotedTimeoutSettlementSuppressed':
        # The terminal commit and a fresh drive both settle a stopped reservation.
        # Disable the shared timeout path so a second drive cannot repair the mutant.
        return replace_once(source, 'if (pools is not IScopedReservationCloser closer || checkpoint.ContentType',
            'if (checkpoint.Status == WorkflowInstanceStatus.TimedOut || pools is not IScopedReservationCloser closer || checkpoint.ContentType')
    raise ValueError(name)

def protocol(case, oracle, message):
    return (f'FullyQualifiedName~InMemoryResourceWakeTests&DisplayName~{case}',
        f'OrcaCore.ProviderCertification.InMemoryResourceWakeTests.ResourceWake_Protocol(schedule: {case})', oracle, message)

CASES = [
    ('QueuedResumeNotConsumed', HANDLER, protocol('RearmDuplicateTransfersNextEvent', 'AssertQueuedResume', 'R04.QueuedResumeConsumed:')),
    ('MatchedContinueSuppressed', MATERIALIZER, protocol('MatchedWakeTransfersToFreshPump', 'AssertPendingAsync', 'R04.MatchPublishesContinue:')),
    ('DuplicateCorrelationDeliverySuppressed', INGRESS, protocol('RearmDuplicateTransfersNextEvent', 'RearmAsync', 'R04.DuplicateDrivesNextReceivedEvent:')),
    ('TerminalDirectCleanupSuppressed', MATERIALIZER, protocol('DeadlineWinsPreparedMatch', 'DeadlineFirstAsync', 'R04.TerminalInboxDisposition:')),
    ('PromotedTimeoutSettlementSuppressed', RECOVERY, protocol('DeadlineWinsPreparedMatch', 'AssertTimedOutAsync', 'R04.DeadlineReleasesPromotedTickets:')),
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
    registry=ROOT/'verification/tla/resource-coverage/R04-runtime-inventory.json'
    assert sha(registry.read_bytes()) == '5d69d1f7058556f03a3d4eb295add3bcfc68fb724f620b3a8c15de4d4785ce89'
    for entry in (json.loads(registry.read_text(encoding='utf-8'))['sourceInputs'] + json.loads(registry.read_text(encoding='utf-8'))['bookkeepingInputs']):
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
    assert len(results) == 5
    assert subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT).decode().strip() == revision
    assert subprocess.check_output(['git','rev-parse','HEAD^{tree}'],cwd=ROOT).decode().strip() == tree
    assert not subprocess.check_output(['git','status','--porcelain=v1','-z'],cwd=ROOT).strip()
    (out/'controls.json').write_text(json.dumps(dict(status='passed',sourceRevision=revision,sourceTree=tree,
        runtimeInventorySha256=sha(registry.read_bytes()),controls=results),indent=2)+'\n')

if __name__ == '__main__': main()
