"""Challenge the eight reviewed D01 source cuts in a separately created worktree.

No expected-red run is credited unless compilation/discovery succeeds, at least
one targeted assertion fails, adjacent cases pass, and exact source is restored.
"""
from pathlib import Path
import argparse, hashlib, json, os, subprocess, xml.etree.ElementTree as ET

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
def line(needle):
    rows = [n+1 for n, value in enumerate(code) if needle in value]
    if len(rows) != 1: raise RuntimeError(('Ambiguous assertion line', needle, rows))
    return rows[0]
base = 'src/OrcaCore.Engine.Durable/'
controls = [
 ('active-cause', base+'Aggregates/DurableWaitTimerCommandHandler.cs', '                OriginalCausationEventId = command.Envelope.CausationEventId,', '', method, 'pendingRow.OriginalCausationEventId.Should().Be(cause ? CauseId : null);'),
 ('buffered-occurrence', base+'Aggregates/DurableWaitTimerCommandHandler.cs', 'OriginalOccurredAt = pendingEnvelope.OccurredAt.ToUniversalTime(),', 'OriginalOccurredAt = command.RequestedAt,', method, 'pendingRow.OriginalOccurredAt.Should().Be(Original.ToUniversalTime());'),
 ('checkpoint-reload-cause', base+'Execution/DurableCheckpointMapper.cs', '                    OriginalCausationEventId = pending.OriginalCausationEventId,', '', method, 'envelope.CausationEventId.Should().Be(cause ? CauseId : null);'),
 ('old-five-argument-factory', base+'Driver/StepContextContracts.cs', 'new(eventId, eventContract, correlationId, occurredAt, payload, causationEventId, payloadTypeBinding, strictDurableBinding: true);', 'new(eventId, eventContract, correlationId, occurredAt, payload);', method, 'envelope.CausationEventId.Should().Be(cause ? CauseId : null);'),
 ('dynamic-strict-binding', base+'Driver/StepContextContracts.cs', 'strictDurableBinding: true', 'strictDurableBinding: false', method, 'recorder.WrongType.Should().BeOfType<ArgumentException>("a JSON-compatible nominally distinct type must reject");'),
 ('positive-retry-consumption', base+'Driver/DurableFiberDriverExecutor.cs', '                                            ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId),', '', retry, 'checkpoint.RuntimeState.PendingResumes.Should().BeEmpty("retry must consume before timer advancement");'),
 ('pre-body-resume-handover', base+'Driver/DurableFiberDriverExecutor.cs', 'var admittedFiber = fiber with\n                        {', 'var admittedFiber = fiber with\n                        {\n                            ResumeFromWaitId = null,', method, 'admitted.ResumeFromWaitId.Should().Be(pendingRow.WaitId.ToString());'),
 ('legacy-current-clock-fallback', base+'Driver/DurableFiberDriverExecutor.Utilities.cs', 'pending.OriginalOccurredAt ?? pending.MatchedAt,', 'pending.OriginalOccurredAt ?? DateTimeOffset.UtcNow,', legacy, 'seen.OccurredAt.Should().Be(Matched);')
]
records = []
def run(name, selected, expected_failure=False, target_line=None):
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
    counters = root.find('.//{*}ResultSummary/{*}Counters')
    if counters is None or any(int(counters.get(k, '-1')) != n for k,n in [('total',len(rows)),('executed',len(rows)),('passed',len(passed)),('failed',len(failed))]): raise RuntimeError('Counter mismatch.')
    if any(int(v) != 0 for k,v in counters.attrib.items() if k not in ['total','executed','passed','failed']): raise RuntimeError('Unqualified counters.')
    targeted=[]
    if expected_failure:
        selectors = [part.split('~',1)[1] for part in selected.split('|')]
        expected_names = {name for name in baseline_names if any(selector in name for selector in selectors)}
        if set(names) != expected_names: raise RuntimeError((name,'Incomplete selected case set.'))
        if result.returncode == 0 or not failed or not passed: raise RuntimeError((name,'Need targeted failure and adjacent passing cases.'))
        for row in failed:
            stack=row.find('.//{*}StackTrace')
            if stack is not None and f'DurableResumeMetadataTests.cs:line {target_line}' in (stack.text or ''): targeted.append(row.get('testName'))
        if not targeted: raise RuntimeError((name,'Missing intended assertion line',target_line))
    elif result.returncode != 0 or failed or len(passed)!=46: raise RuntimeError((name,'Exact46 positive cases required.'))
    record=dict(name=name,sourceRevision=source,command=command,nativeExit=result.returncode,total=len(rows),passed=len(passed),failed=len(failed),targetAssertionLine=target_line,targetedFailingNames=targeted,executedNames=names,trxSha256=hashlib.sha256(trx.read_bytes()).hexdigest())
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
        record=run(name,selected,True,line(assertion))
        (output/name/'source.patch').write_text(git('diff','--binary','HEAD'),encoding='utf-8')
        record.update(sourcePath=path,beforeSha256=hashlib.sha256(original).hexdigest(),mutatedSha256=hashlib.sha256(file.read_bytes()).hexdigest(),removed=before,inserted=after)
        records.append(record)
    finally:
        file.write_bytes(original)
        if file.read_bytes()!=original: raise RuntimeError('Source restoration failed.')
    if git('status','--porcelain'): raise RuntimeError('Unexpected control worktree mutation.')
    print(name+' reached its intended assertion with adjacent passes.',flush=True)
records.append(run('positive-restored','FullyQualifiedName~DurableResumeMetadataTests'))
if git('status','--porcelain') or git('rev-parse','HEAD')!=source: raise RuntimeError('Control source changed.')
(output/'qualification.json').write_text(json.dumps(dict(status='passed',sourceRevision=source,sourceTree=git('rev-parse','HEAD^{tree}'),controlCount=8,records=records),indent=2)+'\n',encoding='utf-8')
print('All eight actual source controls and both exact46-case positives qualified.')
