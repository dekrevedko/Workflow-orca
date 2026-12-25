"""R05 actual source-removal controls; run serially at a clean reviewed commit."""
if not __debug__: raise RuntimeError('Source controls require enabled Python assertions.')
from pathlib import Path
import argparse, hashlib, json, os, subprocess, xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
NS = {'t': 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}
COUNTERS = {'total','executed','passed','failed','error','timeout','aborted','inconclusive','passedButRunAborted','notRunnable','notExecuted','disconnected','warning','completed','inProgress','pending'}

def sha(data): return hashlib.sha256(data).hexdigest()
def replace_once(source, old, new):
    assert source.count(old) == 1, (old, source.count(old))
    return source.replace(old, new)

EXECUTOR = 'src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.cs'
ADMISSION = 'src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Admission.cs'
EVIDENCE = 'src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Evidence.cs'
HELPERS = 'src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Helpers.cs'
PIPELINE = 'src/OrcaCore.Engine.Durable/Execution/DurableCommitPipeline.cs'
UTILITIES = 'src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Utilities.cs'
WITNESSES = 'src/OrcaCore.Engine.Durable/Execution/DurableAdmissionWitnesses.cs'
LIFECYCLE = 'src/OrcaCore.Engine.Durable/Aggregates/DurableLifecycleCommandHandler.cs'
LEASES = 'src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Leases.cs'

def mutate(name, source):
    if name == 'ExpiredSettlementSkipsClaim':
        # Expiry now checks both the instance scope and the admission claim.
        # Model an expired settlement that ignores both live owners.
        source = replace_once(source, 'using var stepCancellation = context.Processor.TryEnterStep(context.InstanceId, cancellationToken);',
            'using var stepCancellation = context.Processor.TryEnterStep(fiber.TimeoutDeadline is { } expiry && expiry <= context.TimeProvider.GetUtcNow() ? InstanceId.Parse(Guid.NewGuid().ToString()) : context.InstanceId, cancellationToken);')
        return replace_once(source, 'if (dispatchCoordinate is { } claimedCoordinate)',
            'if (!expiredBeforeDispatch && dispatchCoordinate is { } claimedCoordinate)')
    if name == 'PreEntryProviderErrorSwallowed':
        return replace_once(source, 'catch (Exception error) when (error is not (AdmissionValidationException or AdmissionRetiredException))', 'catch')
    if name == 'UnusedGrantNotDisposed':
        return replace_once(source, 'finally { foreach (var grant in grants.Values) await grant.DisposeAsync().ConfigureAwait(false); }', 'finally { }')
    if name == 'TerminalCommitNotObserved':
        return replace_once(source, 'onTerminalCommitted?.Invoke(instanceId);', '_ = onTerminalCommitted;')
    if name == 'RunnableScopeAcquireThrows':
        return replace_once(source, 'if (stepCancellation is null) return LocalAdmissionBusy();',
            'if (stepCancellation is null) throw new InvalidOperationException("Runtime scope already occupied.");')
    if name == 'FailedOwnerNotQuarantined':
        # The failed child is detached before cleanup. Drop its newly quarantined obligation.
        return replace_once(source,
            'nameof(DurableLeaseObligationPhase.CancelledBeforeGrant) or nameof(DurableLeaseObligationPhase.Quarantined) or',
            'nameof(DurableLeaseObligationPhase.CancelledBeforeGrant) or')
    if name == 'PreparedEntrySkipsNativeValidation':
        # The exact lease check and the provider's physical dispatch fence both
        # reject a stale prepared invocation. Omit both for a leased entry.
        source = replace_once(source, 'if (authorizeEntry is not null && !await DurableInstanceOwner.WithinAsync(',
            'if (!insideLease && authorizeEntry is not null && !await DurableInstanceOwner.WithinAsync(')
        return replace_once(source, 'if (owner is not null)\n                    {\n                        dispatch = instruction.Policy.Resource is not null',
            'if (!insideLease && owner is not null)\n                    {\n                        dispatch = instruction.Policy.Resource is not null')
    if name == 'RetiredAdmissionAckUpserts':
        source = replace_once(source, 'if (owner.Installed(slot) && slot.Phase == Phase.Pending && version.Value > slot.ExpectedW)',
            'if (version.Value > slot.ExpectedW)')
        return replace_once(source, '{ slot.AcknowledgedW = version.Value; slot.Phase = Phase.Ready; }',
            '{ slot.AcknowledgedW = version.Value; slot.Phase = Phase.Ready; owner.slots[(slot.Coordinate.Instance, slot.Coordinate.Fiber)] = slot; }')
    if name == 'QuarantinePreservesEveryHolder':
        return replace_once(source, 'events.RemoveAll(row => row is WorkflowResourcePoolReleasedEvent released && holders.Contains(released.HolderKey));',
            'if (holders.Count > 0) events.RemoveAll(row => row is WorkflowResourcePoolReleasedEvent);')
    if name == 'LexicalAuthoredPathIgnored':
        return replace_once(source, 'return lease is not null && lease.ScopeId == fiber.OwningScopeId?.Value &&\n            instruction.Path.AsSpan(0, bodyStart).SequenceEqual(lease.AuthoredPath.AsSpan());',
            'return lease is not null && lease.ScopeId == fiber.OwningScopeId?.Value;')
    if name == 'LeasedPhysicalReturnNotJoined':
        # Choose the nonjoining timeout path for a retry. Skipping the final
        # result read alone still waits for the task in Task.WhenAny.
        return replace_once(source, 'if (!insideLease || (!retryPending && Volatile.Read(ref entryConfirmed)))',
            'if (!insideLease || retryPending || Volatile.Read(ref entryConfirmed))')
    if name == 'TimeoutAmbiguityNotRetained':
        return replace_once(source, 'LeasePhase = uncertain ? "AmbiguousHeld" : lease.LeasePhase',
            'LeasePhase = uncertain && !timedOut ? "AmbiguousHeld" : lease.LeasePhase')
    if name == 'RecoveredHeldDispatchSkipsAmbiguity':
        source = replace_once(source, 'if (dispatchLease?.LeasePhase is "Held" or "ReviewMarked" && !excludesEntry &&',
            'if (dispatchLease?.LeasePhase is "Held" or "ReviewMarked" && !excludesEntry && context.Processor.Admissions.Count < 0 &&')
        return replace_once(source, 'dispatchLease!.LeasePhase == "AmbiguousHeld" || excludesEntry, out dispatchClaim);',
            'dispatchLease!.LeasePhase == "AmbiguousHeld" || excludesEntry || context.Processor.Admissions.Count == 0, out dispatchClaim);')
    if name == 'RecoveredOriginalDeadlineRenewed':
        # Renew only the recovered attempt at its ambiguity checkpoint. Altering
        # the seed dispatch conflicts with the provider's admitted deadline.
        commit = 'obligations[obligations.IndexOf(lease)] = lease with { LeasePhase = nameof(DurableLeaseObligationPhase.AmbiguousHeld) };'
        return replace_once(source, commit,
            'var renewed = fiber with { TimeoutDeadline = context.TimeProvider.GetUtcNow().AddSeconds(30) };\n'
            '        execution = execution with { Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers) { [fiber.Id] = renewed } };\n'
            '        ' + commit)
    raise ValueError(name)

def protocol(case, oracle, message):
    return (f'FullyQualifiedName~InMemoryResourceSettlementTests&DisplayName~{case}',
        f'OrcaCore.ProviderCertification.InMemoryResourceSettlementTests.ResourceSettlement_Protocol(schedule: {case})', oracle, message)

CASES = [
    ('ExpiredSettlementSkipsClaim', EXECUTOR, protocol('ExpiryLosesToActiveLocalClaim', 'ExpiryClaimRaceAsync', 'R05.ExpiredLocalClaimCannotCommit:')),
    ('PreEntryProviderErrorSwallowed', HELPERS, protocol('EntryValidationFailureAfterDeadline', 'EntryValidationFailureAsync', 'R05.PreEntryProviderFaultIsNotStepTimeout:')),
    ('UnusedGrantNotDisposed', EXECUTOR, protocol('TransferredThrottleTerminatedBeforeEntry', 'ThrottleExpiryAsync', 'R05.ExpiredOrTerminalGrantedPermitReturned:')),
    ('TerminalCommitNotObserved', PIPELINE, protocol('TerminationRetiresReadyAdmission', 'DirectTerminalAsync', 'R05.TerminalCommitRetiresAdmission:')),
    ('RunnableScopeAcquireThrows', EXECUTOR, protocol('RunnableLosesToLiveRuntimeScope', 'RunnableScopeCollisionAsync', 'R05.RunnableScopeCollisionDefers:')),
    ('FailedOwnerNotQuarantined', UTILITIES, protocol('FailedOutcomeQuarantinesBeforeMerge', 'FailedBranchAsync', 'R05.ChildFailureOwnsQuarantine:')),
    ('PreparedEntrySkipsNativeValidation', HELPERS, protocol('TerminalWinnerRejectsPreparedEntry', 'TerminalBeforeEntryAsync', 'R05.TerminalWinnerPreventsPreparedEntry:')),
    ('RetiredAdmissionAckUpserts', WITNESSES, ('FullyQualifiedName~ResourceAdmissionWitnessTests&DisplayName~AckAfterTerminal',
        'OrcaCore.ProviderCertification.ResourceAdmissionWitnessTests.AdmissionAuthority_Lifecycle(schedule: AckAfterTerminal)', 'AdmissionAuthority_Lifecycle', 'R05.AckCannotResurrect:')),
    ('QuarantinePreservesEveryHolder', LIFECYCLE, protocol('MixedFailedOwnerTerminalCleanup', 'FailedBranchAsync', 'R05.QuarantineDoesNotPreserveUnrelatedHolder:')),
    ('LexicalAuthoredPathIgnored', LEASES, protocol('LexicalScopeImpostor', 'LexicalAsync', 'R05.LexicalOwnerDenied:')),
    ('LeasedPhysicalReturnNotJoined', HELPERS, protocol('LeasedRetryWaitsForPhysicalReturn', 'RetryAsync', ['R05.NoPhysicalOverlap:', 'R05.ReturnBeforeRetryProposal:'])),
    ('TimeoutAmbiguityNotRetained', EVIDENCE, protocol('LeasedRetryWaitsForPhysicalReturn', 'RetryAsync', 'R05.TimeoutAmbiguitySurvivesRetry:')),
    ('RecoveredHeldDispatchSkipsAmbiguity', EXECUTOR, ('FullyQualifiedName~PostgreSqlResourceSettlementProcessTests&DisplayName~False',
        'OrcaCore.Providers.PostgreSql.Tests.PostgreSqlResourceSettlementProcessTests.ResourceSettlement_ProcessDeath(expired: False)', 'ControllerAsync',
        'R05.RecoveredEntryAmbiguous:', 'tests/OrcaCore.Providers.PostgreSql.Tests')),
    ('RecoveredOriginalDeadlineRenewed', ADMISSION, ('FullyQualifiedName~PostgreSqlResourceSettlementProcessTests&DisplayName~True',
        'OrcaCore.Providers.PostgreSql.Tests.PostgreSqlResourceSettlementProcessTests.ResourceSettlement_ProcessDeath(expired: True)', 'ControllerAsync',
        'R05.RecoveredOriginalDeadlineWins:', 'tests/OrcaCore.Providers.PostgreSql.Tests')),
]

def run(spec, where, negative=False):
    where.mkdir(parents=True, exist_ok=False)
    selector, expected, oracle, discriminator = spec[:4]
    project = spec[4] if len(spec) == 5 else 'tests/OrcaCore.ProviderCertification'
    environment = os.environ.copy()
    environment['ORCA_R05_OUTPUT'] = str(where/'process-evidence')
    with (where/'native.log').open('wb') as log:
        native = subprocess.run(['dotnet','test',project,'-c','Release','-warnaserror',
            '--filter',selector,'--logger','trx;LogFileName=native.trx','--results-directory',str(where)],
            cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, timeout=180, env=environment)
    trx = where/'native.trx'; assert trx.is_file(), 'No native TRX: compile/setup failure is not a kill'
    document = ET.parse(trx); rows = document.findall('.//t:UnitTestResult', NS)
    assert len(rows) == 1 and rows[0].get('testName') == expected, [(r.get('testName'),r.get('outcome')) for r in rows]
    summaries = document.findall('.//t:ResultSummary', NS)
    assert len(summaries) == 1 and summaries[0].get('outcome') in ({'Failed'} if negative else {'Completed','Passed'})
    counter_rows = summaries[0].findall('t:Counters', NS); assert len(counter_rows) == 1
    counters = counter_rows[0].attrib; assert set(counters) == COUNTERS
    counters = {k:int(v) for k,v in counters.items()}; outcome = 'Failed' if negative else 'Passed'
    discriminators = discriminator if isinstance(discriminator, list) else [discriminator]
    matched = []
    assert native.returncode == (1 if negative else 0), native.returncode
    assert rows[0].get('outcome') == outcome
    for k,v in counters.items(): assert v == (1 if k in ['total','executed',outcome.lower()] else 0), (k,v)
    if negative:
        error = rows[0].find('t:Output/t:ErrorInfo', NS)
        message = error.findtext('t:Message','',NS); stack = error.findtext('t:StackTrace','',NS)
        matched = [marker for marker in discriminators if marker in message]
        assert len(matched) == 1 and oracle in stack, (message,stack)
        assert 'OperationCanceledException' not in message and 'TimeoutException' not in message
    return dict(nativeExit=native.returncode, testName=expected, outcome=outcome, counters=counters,
        trxSha256=sha(trx.read_bytes()), oracle=oracle, acceptedMessageDiscriminators=discriminators,
        messageDiscriminator=matched[0] if negative else None)

def main():
    parser=argparse.ArgumentParser(); parser.add_argument('--output',required=True); args=parser.parse_args()
    out=Path(args.output).resolve(); out.mkdir(parents=True,exist_ok=False)
    assert not subprocess.check_output(['git','status','--porcelain=v1','-z'],cwd=ROOT).strip(), 'Clean committed target required'
    revision=subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT).decode().strip()
    tree=subprocess.check_output(['git','rev-parse','HEAD^{tree}'],cwd=ROOT).decode().strip()
    registry=ROOT/'verification/tla/resource-coverage/R05-runtime-inventory.json'
    assert sha(registry.read_bytes()) == '9883c84f108ff2bb0a6957d9d6cf4236a6379bfe4773959a81e17edc8aef9b2a'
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
    assert len(results) == 14
    assert subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT).decode().strip() == revision
    assert subprocess.check_output(['git','rev-parse','HEAD^{tree}'],cwd=ROOT).decode().strip() == tree
    assert not subprocess.check_output(['git','status','--porcelain=v1','-z'],cwd=ROOT).strip()
    (out/'controls.json').write_text(json.dumps(dict(status='passed',sourceRevision=revision,sourceTree=tree,
        runtimeInventorySha256=sha(registry.read_bytes()),controls=results),indent=2)+'\n')

if __name__ == '__main__': main()
