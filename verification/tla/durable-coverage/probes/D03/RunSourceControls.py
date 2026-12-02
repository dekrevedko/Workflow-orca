"""D03 source controls: native assertions, exact schedules, adjacent passes, byte restoration."""
from pathlib import Path
import argparse,hashlib,json,subprocess,xml.etree.ElementTree as E,re
p=argparse.ArgumentParser();p.add_argument('--worktree',required=True);p.add_argument('--output',required=True);a=p.parse_args()
repo=Path(a.worktree).resolve();out=Path(a.output).resolve()
if repo==Path(__file__).resolve().parents[5] or out.exists():raise RuntimeError('Fresh separate owned worktree/output required')
def git(*args):return subprocess.check_output(['git','-C',str(repo),*args]).decode().strip()
if Path(git('rev-parse','--show-toplevel')).resolve()!=repo or git('status','--porcelain'):raise RuntimeError('Clean control worktree required')
source=git('rev-parse','HEAD');out.mkdir(parents=True)
fixture=json.loads((repo/'verification/tla/durable-coverage/probes/D03/expected-InMemory.json').read_text(encoding='utf-8-sig'));expected=set(fixture['names'])
if len(expected)!=len(fixture['names']) or len(expected)!=26:raise RuntimeError('Exact26-case inventory required')
for value in fixture['sourceInputs']:
 if hashlib.sha256((repo/value['path']).read_bytes().replace(b'\r\n',b'\n')).hexdigest()!=value['sha256']:raise RuntimeError(('Source differs',value['path']))
all_selector='FullyQualifiedName~DurableContinuation_StaleOwner|FullyQualifiedName~ContinuationLease_'
def run(name,expected_failed=set(),markers=None,subset=False):
 folder=out/name;folder.mkdir();trx=folder/'result.trx'
 names_expected={n for n in expected if 'ContinuationLease_ExpiredOwnerCannotDisposeReplacement' in n} if subset else expected
 selector='FullyQualifiedName~ContinuationLease_ExpiredOwnerCannotDisposeReplacement' if subset else all_selector
 command=['dotnet','test','tests/OrcaCore.ProviderCertification','-c','Release','--filter',selector,'--logger','trx;LogFileName=result.trx','--results-directory',str(folder),'--nologo']
 with (folder/'native.log').open('wb') as log:r=subprocess.run(command,cwd=repo,stdout=log,stderr=subprocess.STDOUT,timeout=1200)
 if not trx.is_file():raise RuntimeError((name,'Compilation/discovery failure is not a control'))
 root=E.parse(trx);rows=root.findall('.//{*}UnitTestResult');names=[v.get('testName') for v in rows]
 if len(names)!=len(set(names)) or set(names)!=names_expected:raise RuntimeError((name,'Wrong exact discovery'))
 failed=[v for v in rows if v.get('outcome')=='Failed'];passed=[v for v in rows if v.get('outcome')=='Passed']
 if len(failed)+len(passed)!=len(rows) or {v.get('testName') for v in failed}!=expected_failed or r.returncode!=int(bool(expected_failed)):raise RuntimeError((name,'Wrong exact failure set/native exit',[(v.get('testName'),v.get('outcome')) for v in rows]))
 summaries=root.findall('.//{*}ResultSummary')
 if len(summaries)!=1 or summaries[0].get('outcome')!=('Failed' if failed else 'Completed'):raise RuntimeError('Wrong native summary cardinality/outcome')
 blocks=summaries[0].findall('{*}Counters')
 keys=set('total executed passed failed error timeout aborted inconclusive passedButRunAborted notRunnable notExecuted disconnected warning completed inProgress pending'.split())
 if len(blocks)!=1 or set(blocks[0].attrib)!=keys:raise RuntimeError('Complete exact native counters required')
 counters=blocks[0]
 for k,v in counters.attrib.items():
  if int(v)!=dict(total=len(rows),executed=len(rows),passed=len(passed),failed=len(failed)).get(k,0):raise RuntimeError('Counter mismatch/skipped credit')
 for row in failed:
  message=row.find('.//{*}Message');stack=row.find('.//{*}StackTrace');case=row.get('testName');allowed=markers[case]
  method='ContinuationLease_ExpiredOwnerCannotDisposeReplacement' if subset else 'DurableContinuationCertification'
  if message is None or stack is None or method not in (stack.text or '') or allowed not in (message.text or ''):raise RuntimeError((name,'Incidental failure instead of stable intended assertion',case))
 record=dict(name=name,sourceRevision=source,nativeExit=r.returncode,total=len(rows),passed=len(passed),failed=len(failed),names=names,failedNames=sorted(expected_failed),assertions=markers or {},trxSha256=hashlib.sha256(trx.read_bytes()).hexdigest())
 (folder/'result.json').write_text(json.dumps(record,indent=2)+'\n',encoding='utf-8',newline='\n');return record
base='src/OrcaCore.Engine.Durable/Driver/';pump=base+'DurableContinuationPump.cs';models=base+'DurableDriverModels.cs'
def cases(*values):return {n for n in expected if any('schedule: '+v+')' in n for v in values)}
def markers(names,value):return {n:value for n in names}
controls=[]
names=cases('ChangedPositionPark','ChangedPositionBackoff','ChangedTailTimer');controls.append(('adopt-fresh-failure',pump,'if (sameGeneration) failureState = loaded;','failureState = loaded;',names,markers(names,'[D03.failure.position]'),1,False))
names=cases('OwnProgressFailure','SamePositionBookkeeping','StaleSuccessReset');oracle={n:('[D03.failure.own-progress]' if 'schedule: OwnProgressFailure)' in n else '[D03.reset.observed]' if 'schedule: SamePositionBookkeeping)' in n else '[D03.cursor.replacement]') for n in names}
controls.append(('omit-own-observation',models,'        if (result.Outcome == DurableCommandOutcome.Committed)\n            FailureCursor!.Observe(result.StreamVersion);','',names,oracle,1,False))
old='            if (await outboxStore.MarkAsync(claim.OutboxRecordId, claim.DispatchAttempt, state, cancellationToken).ConfigureAwait(false))\n            {\n                applied++;\n            }'
new='            _ = await outboxStore.MarkAsync(claim.OutboxRecordId, claim.DispatchAttempt, state, cancellationToken).ConfigureAwait(false);\n            applied++;'
names=cases('Takeover');controls.append(('count-stale-marks',pump,old,new,names,markers(names,'[D03.processed]'),1,False))
names={n for n in expected if 'InMemoryProviderCertificationTests.ContinuationLease_ExpiredOwnerCannotDisposeReplacement' in n and 'afterDispatch: False' in n}
controls.append(('unfenced-positive-attempt','src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs','dispatchAttempt > 0 && record.Write.DispatchAttempt == dispatchAttempt','dispatchAttempt > 0',names,markers(names,'[D03.mark.attempt]'),3,True))
names=cases('ChangedTailTimer');controls.append(('inspect-any-suffix',pump,'suffix.All(fact =>','suffix.Any(fact =>',names,markers(names,'[D03.failure.position]'),1,False))
names=cases('StaleSuccessResetSameCheckpoint');controls.append(('adopt-fresh-reset',pump,'loaded.NeedsPositionReload || failureCursor.ObservedThrough != aggregate.StreamVersion','loaded.NeedsPositionReload',names,markers(names,'[D03.reset.position]'),1,False))
names=cases('SamePositionBookkeeping');controls.append(('never-reset',pump,'            // A successful old drive may clear only the failures it actually observed.','            if (failureCursor.ObservedThrough is not null) return false;\n            // A successful old drive may clear only the failures it actually observed.',names,markers(names,'[D03.reset.observed]'),1,False))
records=[run('positive-before')]
for name,path,before,after,failed,allowed,count,subset in controls:
 file=repo/path;original=file.read_bytes();text=original.decode('utf-8-sig').replace('\r\n','\n')
 if text.count(before)!=count or not failed:raise RuntimeError((name,'Ambiguous/empty control',text.count(before)))
 try:
  file.write_text(text.replace(before,after),encoding='utf-8',newline='\n');record=run(name,failed,allowed,subset)
  patch = subprocess.check_output(['git', '-C', str(repo), 'diff', '--binary', 'HEAD', '--', path])
  if not patch: raise RuntimeError('Empty mutation patch')
  (out/name/'source.patch').write_bytes(patch)
  patch_check = subprocess.run(['git', 'apply', '--reverse', '--check', '-'], cwd=repo, input=patch, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
  (out/name/'patch-check.log').write_bytes(patch_check.stdout)
  if patch_check.returncode != 0: raise RuntimeError('Raw patch does not reverse-check against the actual mutant')
  record.update(patchSha256=hashlib.sha256(patch).hexdigest(), patchReverseCheckExit=patch_check.returncode)
  record.update(sourcePath=path,beforeSha256=hashlib.sha256(original).hexdigest(),mutatedSha256=hashlib.sha256(file.read_bytes()).hexdigest());records.append(record)
 finally:file.write_bytes(original)
 if git('status','--porcelain'):raise RuntimeError('Source restoration failed')
 print(name+' reached its exact assertion set with adjacent passes.',flush=True)
records.append(run('positive-restored'))
if git('status','--porcelain') or git('rev-parse','HEAD')!=source:raise RuntimeError('Frozen source changed')
(out/'qualification.json').write_text(json.dumps(dict(status='passed',sourceRevision=source,controlCount=7,records=records),indent=2)+'\n',encoding='utf-8',newline='\n')
