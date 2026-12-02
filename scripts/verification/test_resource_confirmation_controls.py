"""R06 actual single-source faults with two passing native flanks."""
if not __debug__: raise RuntimeError('Source controls require enabled assertions.')
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import argparse, json, subprocess
from test_resource_settlement_controls import ROOT, sha, replace_once, run

RUNTIME_SHA = '2609724923acecf449c24e9726a3eb9d9ece7f9587e535e5f0b57ebc327c0c67'
RECOVERY = 'src/OrcaCore.Engine.Durable/Driver/DurableResourceLeaseRecovery.cs'
AUTHORITY = 'src/OrcaCore.Engine.Durable/Driver/DurableLeaseGrantAuthority.cs'
LIVE = 'src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.LeaseReconciliation.cs'
PROVIDER = 'src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs'


def spec(case, oracle, marker):
    return ('FullyQualifiedName~InMemoryResourceConfirmationTests&DisplayName~' + case,
        'OrcaCore.ProviderCertification.InMemoryResourceConfirmationTests.ResourceConfirmation_Protocol(schedule: ' + case + ')', oracle, marker)


CASES = [
    ('PartialCacheAuthority', RECOVERY, spec('PartialReleased', 'RunConfirmationAsync', 'R06.CompleteOriginalGrantCloses:')),
    ('IgnoreProviderGeneration', RECOVERY, spec('WrongStableTicket', 'ConfirmationMalformedAsync', 'R06.InvalidReceiptPreservesQuarantine:YGeneration')),
    ('ReceiptSuppliesOriginal', RECOVERY, spec('NoIndependentAuthority', 'ConfirmationNoAuthorityAsync', 'R06.IndependentAuthorityRequired:Missing')),
    ('PublishLosingCallerId', RECOVERY, spec('PartialConfirmerRace', 'ConfirmationRaceAsync', 'R06.WinnerReceiptOwnsTombstone:')),
    ('BypassNativeExpectedW', PROVIDER, spec('PartialConfirmerRace', 'ConfirmationRaceAsync', 'R06.ActualNativeWConflict:')),
    ('RetainPartialReleasedFacts', RECOVERY, spec('PartialReleased', 'RunConfirmationAsync', 'R06.ReleasedFactsComplete:')),
    ('IgnoreReceiptRouting', AUTHORITY, spec('WrongStableTicket', 'ConfirmationMalformedAsync', 'R06.InvalidReceiptPreservesQuarantine:YFiber')),
    ('IgnoreAcquiredAt', RECOVERY, spec('WrongStableTicket', 'ConfirmationMalformedAsync', 'R06.InvalidReceiptPreservesQuarantine:YAcquiredAt')),
    ('IgnoreExpiresAt', RECOVERY, spec('WrongStableTicket', 'ConfirmationMalformedAsync', 'R06.InvalidReceiptPreservesQuarantine:YExpiresAt')),
    ('ReadBeyondObservedW', AUTHORITY, spec('NoIndependentAuthority', 'ConfirmationNoAuthorityAsync', 'R06.IndependentAuthorityRequired:OnlyAfterObservedW')),
    ('IgnoreAcquisitionGeneration', AUTHORITY, spec('NoIndependentAuthority', 'ConfirmationNoAuthorityAsync', 'R06.OlderGenerationCannotSupplyOriginal:')),
    ('IgnoreAcquisitionAmbiguity', AUTHORITY, spec('NoIndependentAuthority', 'ConfirmationNoAuthorityAsync', 'R06.IndependentAuthorityRequired:Ambiguous')),
    ('LiveMismatchBecomesLoss', LIVE, ('FullyQualifiedName~InMemoryResourceConfirmationLiveTests',
        'OrcaCore.ProviderCertification.InMemoryResourceConfirmationLiveTests.ResourceConfirmation_LiveQuarantineMismatch',
        'RunLiveConfirmationAsync', 'R06.LiveMismatchKeepsQuarantine:')),
]


def mutate(name, source):
    if name == 'PartialCacheAuthority':
        start = source.index('        if (!DurableLeaseGrantAuthority.IsCompleteGroup')
        end = source.index('\n    }', start)
        return source[:start] + '''        var expected = obligation.LeaseTickets.Select(t => (t.TicketId, t.PoolName, t.Units, t.ProviderGeneration)).ToHashSet();
        return expected.Count > 0 && expected.Count == receipt.ReleasedTickets.Count && expected.SetEquals(
            receipt.ReleasedTickets.Select(t => (t.TicketId.ToString("N"), t.PoolName, t.Count, t.ProviderGeneration)));''' + source[end:]
    if name == 'IgnoreProviderGeneration': return replace_once(source, 'actual.ProviderGeneration == expected.ProviderGeneration', 'actual.ProviderGeneration > 0')
    if name == 'ReceiptSuppliesOriginal': return replace_once(source,
        '        return CanCloseQuarantinedLease(target.InstanceId, target.Obligation, original, receipt);',
        '        original = receipt.ReleasedTickets.ToArray();\n        return CanCloseQuarantinedLease(target.InstanceId, target.Obligation, original, receipt);')
    if name == 'PublishLosingCallerId':
        source = replace_once(source, 'retainedRelease.Value.ConfirmationId.Value,\n                        cancellationToken,', 'confirmationId.Value,\n                        cancellationToken,')
        return replace_once(source, 'winner.Value.ConfirmationId.Value,\n                cancellationToken,', 'confirmationId.Value,\n                cancellationToken,')
    if name == 'BypassNativeExpectedW': return replace_once(source, 'if (actualVersion != batch.ExpectedVersion)',
        'if (actualVersion != batch.ExpectedVersion && !batch.Events.Any(row => row is WorkflowExecutionPositionChangedEvent))')
    if name == 'RetainPartialReleasedFacts': return replace_once(source,
        'releasedTickets is null ? target.Obligation.LeaseTickets : DurableLeaseGrantAuthority.Retain(releasedTickets)', 'target.Obligation.LeaseTickets')
    if name == 'IgnoreReceiptRouting': return replace_once(source,
        'row.FiberId?.Value == lease.FiberId && row.ScopeId?.Value == lease.ScopeId &&', 'row.HolderKey == lease.HolderKey &&')
    if name == 'IgnoreAcquiredAt': return replace_once(source, 'actual.AcquiredAt == expected.AcquiredAt && ', '')
    if name == 'IgnoreExpiresAt': return replace_once(source, 'actual.ExpiresAt == expected.ExpiresAt', 'actual.Count == expected.Count')
    if name == 'ReadBeyondObservedW': return replace_once(source, 'var limit = checked((int)observedW.Value);', 'var limit = history.Count;')
    if name == 'IgnoreAcquisitionGeneration': return replace_once(source,
        'generation == envelope.ContinueAsNewGeneration && acquired.HolderKey == lease.HolderKey', 'acquired.HolderKey == lease.HolderKey')
    if name == 'IgnoreAcquisitionAmbiguity': return replace_once(source, 'if (original is not null) return [];',
        'if (original is not null && original.EventId.Equals(acquired.EventId)) return [];')
    if name == 'LiveMismatchBecomesLoss': return replace_once(source, '''                    if (released.HasValue)
                    {
                        // A detached owner's rejected receipt is not evidence of a new
                        // live-owner loss. Retain Q while unrelated parent work proceeds.
                        continue;
                    }
''', '')
    raise AssertionError(name)


def main():
    parser = argparse.ArgumentParser(); parser.add_argument('--output', required=True); args = parser.parse_args()
    assert not subprocess.check_output(['git', 'status', '--porcelain=v1', '-z'], cwd=ROOT)
    revision = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT).decode().strip()
    tree = subprocess.check_output(['git', 'rev-parse', 'HEAD^{tree}'], cwd=ROOT).decode().strip()
    registry = ROOT / 'verification/tla/resource-coverage/R06-runtime-inventory.json'
    assert sha(registry.read_bytes()) == RUNTIME_SHA, '[R06.ReviewedInputs]'
    doc = json.loads(registry.read_text())
    for entry in doc['sourceInputs'] + doc['bookkeepingInputs']: assert sha((ROOT / entry['path']).read_bytes()) == entry['sha256'], entry['path']
    originals = {name: (ROOT / name).read_bytes() for name in {case[1] for case in CASES}}
    for name, data in originals.items(): assert subprocess.check_output(['git', 'show', 'HEAD:' + name], cwd=ROOT) == data
    output = Path(args.output).resolve(); output.mkdir(parents=True, exist_ok=False); results = []
    try:
        for name, target, row in CASES:
            cell = output / name; cell.mkdir(); path = ROOT / target; original = originals[target]
            before = run(row, cell / 'before'); changed = mutate(name, original.decode()).encode(); assert changed != original
            try:
                path.write_bytes(changed); patch = subprocess.check_output(['git', 'diff', '--binary', '--', target], cwd=ROOT)
                patch_path = cell / 'source.patch'; patch_path.write_bytes(patch); assert patch
                reverse = subprocess.run(['git', 'apply', '--reverse', '--check', str(patch_path)], cwd=ROOT, capture_output=True)
                assert reverse.returncode == 0, reverse.stderr
                killed = run(row, cell / 'mutant', True)
            finally: path.write_bytes(original)
            assert path.read_bytes() == original; after = run(row, cell / 'after')
            results.append({'control': name, 'source': target, 'sourceBeforeSha256': sha(original), 'mutatedSha256': sha(changed),
                'restoredSha256': sha(path.read_bytes()), 'patchSha256': sha(patch), 'reverseCheckExit': reverse.returncode,
                'before': before, 'mutant': killed, 'after': after})
            (output / 'controls.json').write_text(json.dumps({'status': 'in-progress', 'sourceRevision': revision, 'sourceTree': tree, 'controls': results}, indent=2) + '\n')
            print(name, 'killed by named assertion; both flanks passed', flush=True)
    finally:
        for name, data in originals.items(): (ROOT / name).write_bytes(data)
    assert len(results) == 13 and not subprocess.check_output(['git', 'status', '--porcelain=v1', '-z'], cwd=ROOT)
    assert revision == subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT).decode().strip()
    assert tree == subprocess.check_output(['git', 'rev-parse', 'HEAD^{tree}'], cwd=ROOT).decode().strip()
    (output / 'controls.json').write_text(json.dumps({'status': 'passed', 'sourceRevision': revision, 'sourceTree': tree,
        'runtimeInventorySha256': RUNTIME_SHA, 'controls': results}, indent=2) + '\n')


if __name__ == '__main__': main()
