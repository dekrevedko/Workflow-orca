"""Challenge the eight reviewed D01 source cuts in a separately created worktree.

No expected-red run is credited unless compilation/discovery succeeds, at least
one targeted assertion fails, adjacent cases pass, and exact source is restored.
"""
from pathlib import Path
import argparse, hashlib, json, os, re, subprocess, xml.etree.ElementTree as ET
import sys
sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from ownership_inventory import current_expectation, SUCCESSOR_SHA256


parser = argparse.ArgumentParser()
parser.add_argument('--worktree', required=True)
parser.add_argument('--output', required=True)
args = parser.parse_args()
repo = Path(args.worktree).resolve()
output = Path(args.output).resolve()
if repo == Path(__file__).resolve().parents[5]: raise RuntimeError('Do not mutate the authoring worktree.')
if output.exists(): raise RuntimeError('Fresh control evidence required.')
output.mkdir(parents=True)
def git(*command): return subprocess.check_output(['git', '-C', str(repo), *command]).decode().strip()
if Path(git('rev-parse', '--show-toplevel')).resolve() != repo or git('status', '--porcelain'):
    raise RuntimeError('Controls require a clean, separately owned worktree.')
source = git('rev-parse', 'HEAD')
project = 'tests/OrcaCore.Engine.Durable.Tests/OrcaCore.Engine.Durable.Tests.csproj'
method = 'OriginalMetadataAndExactPayloadBinding_SurviveMatchedTailAndZeroTailCheckpoint'
legacy = 'ActualOldWriterBytes_ReplayMatchedTailOrMaterializedPendingWithoutInventingOriginalFields'
retry = 'EnteredRetry_ConsumesBeforeParkingAndKeepsOperationIdentity'
tests = repo/'tests/OrcaCore.Engine.Durable.Tests/Driver/DurableResumeMetadataTests.cs'
code = tests.read_text(encoding='utf-8-sig').splitlines()
fixture = current_expectation('verification/tla/durable-coverage/probes/D01/expected-tests.json', repo)
if fixture['schemaVersion']!=1 or fixture['expectedCount']!=71 or fixture['sourceTestPath']!='tests/OrcaCore.Engine.Durable.Tests/Driver/DurableResumeMetadataTests.cs': raise RuntimeError('Unknown reviewed test inventory.')
required_names = set(fixture['names'])
if len(required_names) != len(fixture['names']) or len(required_names) != 71 or hashlib.sha256(tests.read_text(encoding='utf-8-sig').encode()).hexdigest() != fixture['sourceTestSha256']:
    raise RuntimeError('The reviewed exact test inventory/source differs.')
def line(method_name, needle):
    starts = [n for n,value in enumerate(code) if 'public async Task '+method_name+'(' in value]
    if len(starts)!=1: raise RuntimeError(('Ambiguous method',method_name))
    start=starts[0]
    end=next((n for n in range(start+1,len(code)) if re.match(r'\s*public async Task \w+\(',code[n])),len(code))
    rows=[n+1 for n in range(start,end) if needle in code[n]]
    if len(rows)!=1: raise RuntimeError(('Ambiguous assertion',method_name,needle,rows))
    return rows[0]
def expected_failure(control, name):
    modern='.'+method+'(' in name
    old='.'+legacy+'(' in name
    policy='.'+retry+'(' in name
    values={k:v.strip('"') for k,v in re.findall(r'(\w+): ("[^"]*"|\w+)',name)}
    yes=lambda key:values.get(key)=='True'
    # An unmigrated legacy binding must park before any resumed business dispatch.
    if old and not yes('migrateManifest'):
        return False
    return {
        'active-cause': modern and not yes('buffered') and yes('cause'),
        'buffered-occurrence': modern and yes('buffered'),
        'checkpoint-reload-cause': modern and yes('cause'),
        'old-five-argument-factory': (modern and (yes('cause') or (yes('dynamic') and yes('typed')))) or (old and values.get('label')=='dynamic'),
        'dynamic-strict-binding': (modern and yes('dynamic') and yes('typed')) or (old and values.get('label')=='dynamic'),
        'positive-retry-consumption': policy and values.get('seconds')=='60',
        'pre-body-resume-handover': modern or (old and not yes('materialized')),
        'legacy-current-clock-fallback': old
    }[control]
base = 'src/OrcaCore.Engine.Durable/'
controls = [
 ('active-cause', base+'Aggregates/DurableWaitTimerCommandHandler.cs', '                OriginalCausationEventId = command.Envelope.CausationEventId,', '', method, '[D01.cause.pending]'),
 ('buffered-occurrence', base+'Aggregates/DurableWaitTimerCommandHandler.cs', 'OriginalOccurredAt = pendingEnvelope.OccurredAt.ToUniversalTime(),', 'OriginalOccurredAt = command.RequestedAt,', method, '[D01.occurrence.pending]'),
 ('checkpoint-reload-cause', base+'Execution/DurableCheckpointMapper.cs', '                    OriginalCausationEventId = pending.OriginalCausationEventId,', '', method, '[D01.cause.pending]'),
 ('old-five-argument-factory', base+'Driver/StepContextContracts.cs', 'new(eventId, eventContract, correlationId, occurredAt, payload, causationEventId, payloadTypeBinding,\n            strictDurableBinding: true, payloadSchemaDigest, subscriptionBindingDigest);', 'new(eventId, eventContract, correlationId, occurredAt, payload);', method, '[D01.cause.consumer]'),
 ('dynamic-strict-binding', base+'Driver/StepContextContracts.cs', 'strictDurableBinding: true', 'strictDurableBinding: false', method, '[D01.type.wrong]'),
 ('positive-retry-consumption', base+'Driver/DurableFiberDriverExecutor.cs', '                                            ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId),', '', retry, '[D01.retry.pending-empty]'),
 ('pre-body-resume-handover', base+'Driver/DurableFiberDriverExecutor.cs', 'var admittedFiber = fiber with\n                            {', 'var admittedFiber = fiber with\n                            {\n                                ResumeFromWaitId = null,', method, '[D01.admission.resume-reference]'),
 ('legacy-current-clock-fallback', base+'Driver/DurableFiberDriverExecutor.Utilities.cs', 'pending.OriginalOccurredAt ?? pending.MatchedAt,', 'pending.OriginalOccurredAt ?? DateTimeOffset.UtcNow,', legacy, '[D01.legacy.occurrence]')
]
records = []
def run(name, selected, negative=False, target=None, assertion=None):
    folder = output/name
    folder.mkdir()
    trx = folder/'result.trx'
    command = ['dotnet','test',project,'-c','Release','--filter',selected,'--logger','trx;LogFileName=result.trx','--results-directory',str(folder),'--nologo']
    with (folder/'native.log').open('wb') as log:
        result = subprocess.run(command,cwd=repo,stdout=log,stderr=subprocess.STDOUT,timeout=1200)
    if not trx.is_file(): raise RuntimeError((name,'No compiled test result; build/discovery errors are not controls.'))
    root = ET.parse(trx)
    rows = root.findall('.//{*}UnitTestResult')
    names = [v.get('testName') for v in rows]
    if not rows or len(names)!=len(set(names)) or any(not v for v in names): raise RuntimeError('Empty or repeated case.')
    failed = [v for v in rows if v.get('outcome')=='Failed']
    passed = [v for v in rows if v.get('outcome')=='Passed']
    if len(failed)+len(passed)!=len(rows): raise RuntimeError('Skipped/unknown outcome is not evidence.')
    summaries=root.findall('.//{*}ResultSummary')
    if len(summaries)!=1 or summaries[0].get('outcome')!=('Failed' if failed else 'Completed'):raise RuntimeError('Wrong native summary cardinality/outcome')
    blocks=summaries[0].findall('{*}Counters')
    keys=set('total executed passed failed error timeout aborted inconclusive passedButRunAborted notRunnable notExecuted disconnected warning completed inProgress pending'.split())
    if len(blocks)!=1 or set(blocks[0].attrib)!=keys:raise RuntimeError('Complete exact native counters required')
    counters=blocks[0]
    if counters is None or any(int(counters.get(k, '-1')) != n for k,n in [('total',len(rows)),('executed',len(rows)),('passed',len(passed)),('failed',len(failed))]): raise RuntimeError('Counter mismatch.')
    if any(int(v) != 0 for k,v in counters.attrib.items() if k not in ['total','executed','passed','failed']): raise RuntimeError('Unqualified counters.')
    targeted=[]
    if negative:
        selectors = [part.split('~',1)[1] for part in selected.split('|')]
        expected_names = {name for name in baseline_names if any(selector in name for selector in selectors)}
        if set(names) != expected_names: raise RuntimeError((name,'Incomplete selected case set.'))
        expected_failed={value for value in expected_names if expected_failure(name,value)}
        if result.returncode != 1 or not failed or not passed or {v.get('testName') for v in failed} != expected_failed:
            raise RuntimeError((name,'Wrong exit or exact failed/passed schedule set.'))
        allowed={target:[assertion]}
        line(target,assertion)
        if name in ['old-five-argument-factory','dynamic-strict-binding']:
            allowed.setdefault(method,[]).append('[D01.type.wrong]')
            allowed[legacy]=['[D01.legacy.dynamic-payload]']
        if name=='checkpoint-reload-cause':
            allowed[method].append('[D01.cause.consumer]')
        if name=='pre-body-resume-handover':
            allowed[method].append('[D01.admission.no-body]')
            allowed[legacy]=['[D01.legacy.resume-envelope]']
        for row in failed:
            stack=row.find('.//{*}StackTrace')
            matching=[method_name for method_name in allowed if '.'+method_name+'(' in row.get('testName','')]
            message=row.find('.//{*}Message')
            if len(matching)!=1 or stack is None or message is None or matching[0]+'(' not in (stack.text or '') or not any(marker in (message.text or '') for marker in allowed[matching[0]]):
                raise RuntimeError((name,'Unrelated failure instead of approved assertion',row.get('testName')))
            targeted.append(row.get('testName'))
    elif result.returncode != 0 or failed or set(names)!=required_names: raise RuntimeError((name,'Exact 71 positive names required.'))
    record=dict(name=name,sourceRevision=source,command=command,nativeExit=result.returncode,total=len(rows),passed=len(passed),failed=len(failed),targetAssertionMarkers=allowed if negative else {},targetedFailingNames=targeted,executedNames=names,trxSha256=hashlib.sha256(trx.read_bytes()).hexdigest())
    (folder/'result.json').write_text(json.dumps(record,indent=2)+'\n',encoding='utf-8')
    return record
records.append(run('positive-before','FullyQualifiedName~DurableResumeMetadataTests'))
baseline_names=set(records[0]['executedNames'])
for name,path,before,after,target,assertion in controls:
    file=repo/path
    original=file.read_bytes()
    text=original.decode('utf-8-sig').replace('\r\n','\n')
    if text.count(before)!=1: raise RuntimeError((name,'Ambiguous actual source cut',text.count(before)))
    try:
        changed=text.replace(before,after)
        file.write_text(changed,encoding='utf-8',newline='\n')
        selected='FullyQualifiedName~'+target+'|FullyQualifiedName~'+(method if target==legacy else legacy)
        record=run(name,selected,True,target,assertion)
        patch = subprocess.check_output(['git', '-C', str(repo), 'diff', '--binary', 'HEAD', '--', path])
        if not patch: raise RuntimeError('Empty mutation patch')
        (output/name/'source.patch').write_bytes(patch)
        patch_check = subprocess.run(['git', 'apply', '--reverse', '--check', '-'], cwd=repo, input=patch, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        (output/name/'patch-check.log').write_bytes(patch_check.stdout)
        if patch_check.returncode != 0: raise RuntimeError('Raw patch does not reverse-check against the actual mutant')
        record.update(patchSha256=hashlib.sha256(patch).hexdigest(), patchReverseCheckExit=patch_check.returncode)
        record.update(sourcePath=path,beforeSha256=hashlib.sha256(original).hexdigest(),mutatedSha256=hashlib.sha256(file.read_bytes()).hexdigest(),removed=before,inserted=after)
        records.append(record)
    finally:
        file.write_bytes(original)
        if file.read_bytes()!=original: raise RuntimeError('Source restoration failed.')
    if git('status','--porcelain'): raise RuntimeError('Unexpected control worktree mutation.')
    print(name+' reached its intended assertion with adjacent passes.',flush=True)
records.append(run('positive-restored','FullyQualifiedName~DurableResumeMetadataTests'))
if git('status','--porcelain') or git('rev-parse','HEAD')!=source: raise RuntimeError('Control source changed.')
(output/'qualification.json').write_text(json.dumps(dict(status='passed',sourceRevision=source,successorSha256=SUCCESSOR_SHA256,sourceTree=git('rev-parse','HEAD^{tree}'),controlCount=8,records=records),indent=2)+'\n',encoding='utf-8')
print('All eight actual source controls and both exact 71-case positives qualified.')
