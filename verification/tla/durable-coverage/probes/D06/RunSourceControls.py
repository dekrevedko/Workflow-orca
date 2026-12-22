"""D06 exact native admission, lifecycle publication and shutdown controls."""
from pathlib import Path
import argparse, hashlib, json, subprocess, xml.etree.ElementTree as E
import sys
sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from ownership_inventory import current_expectation, current_suites, SUCCESSOR_SHA256


p = argparse.ArgumentParser()
p.add_argument('--worktree', required=True)
p.add_argument('--output', required=True)
a = p.parse_args()
repo, out = Path(a.worktree).resolve(), Path(a.output).resolve()

def git(*args):
    return subprocess.check_output(['git', '-C', str(repo), *args]).decode().strip()

if (repo == Path(__file__).resolve().parents[5] or out.exists() or
        Path(git('rev-parse', '--show-toplevel')).resolve() != repo or git('status', '--porcelain')):
    raise RuntimeError('Fresh output and separate clean owned worktree required')
source = git('rev-parse', 'HEAD')
out.mkdir(parents=True)
base = repo / 'verification/tla/durable-coverage/probes/D06'
registry = current_suites('D06', repo)
inputs = json.loads((base / 'runtime-inputs.json').read_text(encoding='utf-8-sig'))
if hashlib.sha256((base / 'runtime-inputs.json').read_bytes().replace(b'\r\n', b'\n')).hexdigest() != '37f4c4931632b93360da50a0fa5973c35ee85c7bba3ce50f30f8bc9501cac779':
    raise RuntimeError('Exact reviewed contributing source inventory changed')
counts = {'Hosting': 17, 'Durable': 47, 'Bridge': 2}
if (registry['schemaVersion'] != 1 or len(registry['suites']) != 3 or
        {s['id']: s['count'] for s in registry['suites']} != counts or
        {k: len(v) for k, v in inputs.items()} != {'Hosting': 4, 'Durable': 7, 'Bridge': 30}):
    raise RuntimeError('Exact reviewed three-suite registry required')
suites = {s['id']: s for s in registry['suites']}
expected = {}
for ident, suite in suites.items():
    fixture=current_expectation(suite['expectation'], repo)
    expected[ident] = set(fixture['names'])
    if (fixture['schemaVersion'] != 1 or len(expected[ident]) != counts[ident] or
            len(fixture['names']) != counts[ident] or fixture['expectedCount'] != counts[ident] or
            len(fixture['sourceInputs']) != len(inputs[ident]) or
            {v['path'] for v in fixture['sourceInputs']} != set(inputs[ident])):
        raise RuntimeError('Wrong exact inventory or contributing source set')
    for row in fixture['sourceInputs']:
        if hashlib.sha256((repo / row['path']).read_bytes().replace(b'\r\n', b'\n')).hexdigest() != row['sha256']:
            raise RuntimeError(('Reviewed source changed', row['path']))

def subset(ident, selection):
    if selection == 'all':
        return expected[ident], suites[ident]['filter']
    if selection in ('memory', 'memory-adjacent'):
        tokens = ['DurableLifecycleOwnershipTests.InMemory']
        if selection == 'memory-adjacent':
            tokens += ['LifecyclePublications_UseOnlyTheConfiguredInternalDispatcher',
                       'InboxSweepFailure_DoesNotGateTheSharedContinuationLane']
    else:
        tokens = {'wire': ['DurableLifecycleOutboxTests.'],
                  'matrix': ['CommittedFactWire_PreservesMappingPositionAndCommandIdentity'],
                  'dispatch': ['InternalDispatch_PreservesIdentityReleaseAndPoisonDetails']}[selection]
    names = {n for n in expected[ident] if any(t in n for t in tokens)}
    return names, '|'.join('FullyQualifiedName~' + t.rstrip('.') for t in tokens)

def run(name, selected=None, failed=frozenset(), marker=None):
    folder = out / name
    folder.mkdir()
    records, all_names, all_failed = [], [], set()
    for ident, selection in (selected or {k: 'all' for k in counts}).items():
        target = folder / ident
        target.mkdir()
        trx = target / 'result.trx'
        required, selector = subset(ident, selection)
        intended = failed & required
        args = ['dotnet', 'test', suites[ident]['project'], '-c', 'Release', '--filter', selector,
                '--logger', 'trx;LogFileName=result.trx', '--results-directory', str(target), '--nologo']
        with (target / 'native.log').open('wb') as log:
            native = subprocess.run(args, cwd=repo, stdout=log, stderr=subprocess.STDOUT, timeout=1200)
        if not trx.is_file():
            raise RuntimeError((name, 'Compilation/discovery failure is not mutation credit'))
        root = E.parse(trx)
        rows = root.findall('.//{*}UnitTestResult')
        names = [v.get('testName') for v in rows]
        bad = [v for v in rows if v.get('outcome') == 'Failed']
        passed = [v for v in rows if v.get('outcome') == 'Passed']
        if (not required or len(names) != len(set(names)) or set(names) != required or
                {v.get('testName') for v in bad} != intended or len(passed) + len(bad) != len(rows) or
                native.returncode != int(bool(intended))):
            raise RuntimeError((name, ident, 'Wrong exact native result', [(v.get('testName'), v.get('outcome')) for v in rows]))
        summaries = root.findall('.//{*}ResultSummary')
        if len(summaries) != 1 or summaries[0].get('outcome') != ('Failed' if intended else 'Completed'):
            raise RuntimeError('Wrong native summary')
        blocks = summaries[0].findall('{*}Counters')
        keys = set('total executed passed failed error timeout aborted inconclusive passedButRunAborted notRunnable notExecuted disconnected warning completed inProgress pending'.split())
        if (len(blocks) != 1 or set(blocks[0].attrib) != keys or
                any(int(v) != dict(total=len(rows), executed=len(rows), passed=len(passed), failed=len(bad)).get(k, 0)
                    for k, v in blocks[0].attrib.items())):
            raise RuntimeError('Incomplete or wrong native counters')
        for row in bad:
            if (marker not in row.findtext('.//{*}Message', '') or
                    row.get('testName').split('(')[0] not in row.findtext('.//{*}StackTrace', '')):
                raise RuntimeError((name, 'Incidental failure', row.get('testName')))
        records.append(dict(suite=ident, selection=selection, nativeExit=native.returncode,
                            total=len(rows), passed=len(passed), failed=len(bad), names=sorted(names),
                            failedNames=sorted(intended), trxSha256=hashlib.sha256(trx.read_bytes()).hexdigest()))
        all_names += names
        all_failed |= intended
    if all_failed != failed or len(all_names) != len(set(all_names)):
        raise RuntimeError('Unexecuted or duplicate expected controls')
    record = dict(name=name, sourceRevision=source, total=len(all_names), passed=len(all_names)-len(failed),
                  failed=len(failed), assertion=marker, results=records)
    (folder / 'result.json').write_text(json.dumps(record, indent=2)+'\n', encoding='utf-8', newline='\n')
    return record

scheduler = 'src/OrcaCore.Engine.Durable/Driver/DurableContinuationPump.Scheduler.cs'
materializer = 'src/OrcaCore.Engine.Durable/Execution/DurableCommitMaterializer.cs'
wire = 'src/OrcaCore.Engine.Durable/Outbox/DurableLifecycleOutbox.cs'
pump = 'src/OrcaCore.Engine.Durable/Outbox/DurableOutboxPump.cs'
memory = subset('Hosting', 'memory')[0]
wire_names = subset('Durable', 'wire')[0]
matrix = subset('Durable', 'matrix')[0]
dispatch = subset('Durable', 'dispatch')[0]
# The scheduler checks stop after the inbox sweep. Preparing a claim reads
# the clock, so StartClaimsAsync must independently see a stop during that read.
fence = ('StartClaimsAsync(new OutboxClaimRequest(batch, timeProvider.GetUtcNow(), lease),\n'
         '                                active, stop, drain)')
unfenced = (fence, fence.replace('active, stop, drain', 'active, CancellationToken.None, drain'), 1)
# A cancelled wake would otherwise end the same turn before claim preparation.
allow_stopped_turn = ('if (stop.IsCancellationRequested) break;', 'if (stop.IsCancellationRequested) pulse = null;', 1)
fallback = '                    if (outcome.Result == DispatchResult.PermanentFailure && outcome.FailureCode is null && record.Kind == DurableLifecycleOutbox.Kind)\n                        outcome = outcome with { FailureCode = DurableLifecycleOutbox.PermanentFailureCode, FailureDetail = outcome.FailureDetail ?? DurableLifecycleOutbox.PermanentFailureDetail };\n'
cancel = '        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)\n        {\n            await MarkAllAsync(claims, OutboxRecordState.Retryable, CancellationToken.None)\n                .ConfigureAwait(false);\n            throw;\n        }\n        catch (Exception exception)'
controls = [
    ('allow-stopped-host-claims', scheduler, [allow_stopped_turn, unfenced],
     {'Hosting':'memory-adjacent'}, {n for n in memory if 'scenario: Stop' in n}, '[D06.no-post-stop-claim]', 2),
    ('omit-prepared-claim-fence', scheduler, [unfenced],
     {'Hosting':'memory-adjacent'}, {n for n in memory if 'scenario: StopDuringClaimPreparation)' in n}, '[D06.no-post-stop-claim]', 1),
    ('omit-atomic-lifecycle', materializer, [('            .Concat(DurableLifecycleOutbox.Create(expectedVersion, decision.Events, aggregate, projectionOperations, lifecycleContext))\n', '', 1)],
     {'Hosting':'memory'}, {n for n in memory if 'scenario: TerminalCleanup)' in n}, '[D06.lifecycle.atomic]', 1),
    ('omit-structured-failure-context', 'src/OrcaCore.Engine.Durable/Execution/DurableCommandProcessor.cs',
     [('lifecycleContext: new(command.StepOperationId, command.StepAttemptNumber, command.CommandId, command.InstanceId, command.StepPath, command.ErrorSummary)', 'lifecycleContext: null', 1)],
     {'Durable':'wire'}, {n for n in wire_names if 'ActualProducer_' in n and ('mode: "branch"' in n or 'mode: "item"' in n)}, '[D06.lifecycle.coverage]', 2),
    ('ignore-source-fact-index', wire, [('expectedVersion.Value + index + 1', 'expectedVersion.Value + 1', 1)],
     {'Durable':'matrix'}, {n for n in matrix if 'scenario: "started"' not in n and 'scenario: "yield"' not in n}, '[D06.lifecycle.position]', 18),
    ('omit-lifecycle-poison-fallback', pump, [(fallback, '', 1)],
     {'Durable':'dispatch'}, {n for n in dispatch if 'mode: "plain-permanent"' in n or 'mode: "detailed-no-code"' in n}, '[D06.lifecycle.poison]', 2),
    ('overwrite-supplied-poison-detail', pump, [('FailureDetail = outcome.FailureDetail ?? DurableLifecycleOutbox.PermanentFailureDetail', 'FailureDetail = DurableLifecycleOutbox.PermanentFailureDetail', 1)],
     {'Durable':'dispatch'}, {n for n in dispatch if 'mode: "detailed-no-code"' in n}, '[D06.lifecycle.poison-detail]', 1),
    ('omit-terminal-inbox-poison', materializer, [('InboxTargetPoisonOperations = CreatesTerminalState(decision.Events)', 'InboxTargetPoisonOperations = false', 1)],
     {'Hosting':'memory'}, {n for n in memory if 'scenario: TerminalCleanup)' in n}, '[D06.terminal.inbox]', 1),
    ('acknowledge-host-cancellation', 'src/OrcaCore.Engine.Durable/Driver/DurableContinuationPump.cs',
     [(cancel, cancel.replace('OutboxRecordState.Retryable', 'OutboxRecordState.Dispatched'), 1)],
     {'Hosting':'memory'}, {n for n in memory if 'scenario: ClaimedDrainExpiry)' in n}, '[D06.drain.retryable]', 1)
]
records = [run('positive-before')]
for name, path, edits, selected, failed, marker, count in controls:
    file = repo / path
    original = file.read_bytes()
    content = original.decode('utf-8-sig').replace('\r\n','\n')
    if len(failed) != count:
        raise RuntimeError((name, 'Wrong expected failure inventory'))
    for before, after, occurrences in edits:
        if content.count(before) != occurrences:
            raise RuntimeError((name, 'Ambiguous source mutation'))
        content = content.replace(before, after)
    try:
        file.write_text(content, encoding='utf-8', newline='\n')
        record = run(name, selected, failed, marker)
        patch = subprocess.check_output(['git', '-C', str(repo), 'diff', '--binary', 'HEAD', '--', path])
        if not patch:
            raise RuntimeError('Empty source patch')
        (out/name/'source.patch').write_bytes(patch)
        patch_check = subprocess.run(['git', 'apply', '--reverse', '--check', '-'], cwd=repo,
                                     input=patch, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        (out/name/'patch-check.log').write_bytes(patch_check.stdout)
        if patch_check.returncode != 0:
            raise RuntimeError('Retained exact source patch cannot reverse-check against the actual mutant')
        record.update(patchSha256=hashlib.sha256(patch).hexdigest(), patchReverseCheckExit=patch_check.returncode)
        record.update(sourcePath=path, beforeSha256=hashlib.sha256(original).hexdigest(),
                      mutatedSha256=hashlib.sha256(file.read_bytes()).hexdigest())
        records.append(record)
    finally:
        file.write_bytes(original)
    if git('status','--porcelain'):
        raise RuntimeError('Source restoration failed')
    print(name+' reached exact assertions with adjacent positives.', flush=True)
records.append(run('positive-restored'))
if git('status','--porcelain') or git('rev-parse','HEAD') != source:
    raise RuntimeError('Frozen source changed')
(out/'qualification.json').write_text(json.dumps(dict(status='passed',sourceRevision=source,successorSha256=SUCCESSOR_SHA256,
    controlCount=9,records=records),indent=2)+'\n',encoding='utf-8',newline='\n')
