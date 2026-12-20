"""D02 source controls require an isolated, clean, owned worktree."""
from pathlib import Path
import argparse, hashlib, json, subprocess, xml.etree.ElementTree as ET
import sys
sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from ownership_inventory import current_expectation, SUCCESSOR_SHA256

p=argparse.ArgumentParser();p.add_argument('--worktree',required=True);p.add_argument('--output',required=True);a=p.parse_args()
repo=Path(a.worktree).resolve();out=Path(a.output).resolve()
if repo==Path(__file__).resolve().parents[5] or out.exists():raise RuntimeError('Fresh separate owned worktree/output required')
def git(*args):return subprocess.check_output(['git','-C',str(repo),*args]).decode().strip()
if Path(git('rev-parse','--show-toplevel')).resolve()!=repo or git('status','--porcelain'):raise RuntimeError('Clean control worktree required')
source=git('rev-parse','HEAD');out.mkdir(parents=True)
fixture=current_expectation('verification/tla/durable-coverage/probes/D02/expected-InMemory.json', repo)
expected=set(fixture['names'])
if len(expected)!=6 or len(fixture['names'])!=6:raise RuntimeError('Exact reviewed six-case inventory required')
for value in fixture['sourceInputs']:
 text=(repo/value['path']).read_bytes().replace(b'\r\n',b'\n')
 if hashlib.sha256(text).hexdigest()!=value['sha256']:raise RuntimeError(('Reviewed source differs',value['path']))
selector='FullyQualifiedName~DurableEventTimeout_ReusedKey|FullyQualifiedName~DurableHandoff_IndependentOwners'
def run(name,failed_names=set(),marker=None):
 folder=out/name;folder.mkdir();trx=folder/'result.trx'
 command=['dotnet','test','tests/OrcaCore.ProviderCertification','-c','Release','--filter',selector,'--logger','trx;LogFileName=result.trx','--results-directory',str(folder),'--nologo']
 with (folder/'native.log').open('wb') as log:r=subprocess.run(command,cwd=repo,stdout=log,stderr=subprocess.STDOUT,timeout=1200)
 if not trx.is_file():raise RuntimeError((name,'Missing TRX/build or discovery error'))
 root=ET.parse(trx);rows=root.findall('.//{*}UnitTestResult');names=[v.get('testName') for v in rows]
 if len(names)!=6 or set(names)!=expected:raise RuntimeError((name,'Wrong exact case set'))
 failed=[v for v in rows if v.get('outcome')=='Failed'];passed=[v for v in rows if v.get('outcome')=='Passed']
 if len(failed)+len(passed)!=6 or {v.get('testName') for v in failed}!=failed_names or r.returncode!=int(bool(failed_names)):raise RuntimeError((name,'Wrong native exit/failure schedule'))
 summaries=root.findall('.//{*}ResultSummary')
 if len(summaries)!=1 or summaries[0].get('outcome')!=('Failed' if failed else 'Completed'):raise RuntimeError('Wrong native summary cardinality/outcome')
 blocks=summaries[0].findall('{*}Counters')
 keys=set('total executed passed failed error timeout aborted inconclusive passedButRunAborted notRunnable notExecuted disconnected warning completed inProgress pending'.split())
 if len(blocks)!=1 or set(blocks[0].attrib)!=keys:raise RuntimeError('Complete exact native counters required')
 counters=blocks[0]
 for k,v in counters.attrib.items():
  if int(v)!=dict(total=6,executed=6,passed=len(passed),failed=len(failed)).get(k,0):raise RuntimeError((name,'TRX counters differ'))
 for row in failed:
  message=row.find('.//{*}Message');stack=row.find('.//{*}StackTrace')
  method='DurableHandoffCertification.RunAsync' if 'Handoff_IndependentOwners' in row.get('testName') else 'DurableEventTimeoutCertification'
  if message is None or marker not in (message.text or '') or stack is None or method not in (stack.text or ''):raise RuntimeError((name,'Incidental failure instead of named assertion',row.get('testName')))
 record=dict(name=name,sourceRevision=source,nativeExit=r.returncode,total=6,passed=len(passed),failed=len(failed),executedNames=names,failedNames=sorted(failed_names),assertion=marker,trxSha256=hashlib.sha256(trx.read_bytes()).hexdigest())
 (folder/'result.json').write_text(json.dumps(record,indent=2)+'\n',encoding='utf-8');return record
base='src/OrcaCore.Engine.Durable/'
materializer=base+'Execution/DurableCommitMaterializer.cs';pipeline=base+'Execution/DurableCommitPipeline.cs';timer=base+'Execution/DurableCommandProcessor.cs'
anchor='        if (decision.Events.Count == 0 && !HasRunnableEnvelopeWork(decision.Checkpoint))'
no_match='        if (inboxDelivery is { Match: not null })\n        {\n            return new DurableCommandResult(\n                DurableCommandOutcome.NoOp,\n                "The pending event lost the serialized wait/timer race and remains available.",\n                expectedVersion);\n        }\n\n'
# The processor now rejects a retired occurrence before aggregate dispatch.
# Corrupt that rejection alone, leaving valid claims and unrelated sends intact.
oldtimer = """                    return aggregate.DecideTimerFired(command with { RequestedAt = now });
                }

                return DurableDecision.Empty;"""
newtimer = oldtimer.replace('return DurableDecision.Empty;', """return aggregate.TimerState.ActiveTimers.FirstOrDefault() is { } replacement
                    ? aggregate.DecideTimerFired(command with { TimerId = replacement.TimerId })
                    : DurableDecision.Empty;""")
controls=[('omit-match-continue',materializer,anchor,'        if (decision.Events.Any(e => e is WorkflowWaitMatchedEvent)) return [];\n'+anchor,{n for n in expected if 'Handoff_IndependentOwners' in n},'[D02.match.continue]'),('poison-fresh-no-match',pipeline,no_match,'',{n for n in expected if 'TimeoutBeforeMatch' in n},'[D02.no-match.received]'),('retarget-old-timer',timer,oldtimer,newtimer,{n for n in expected if 'ReusedKey' in n and 'TimeoutBeforeMatch' not in n},'[D02.timer.occurrence]')]
records=[run('positive-before')]
for name,path,before,after,failed,marker in controls:
 file=repo/path;original=file.read_bytes();text=original.decode('utf-8-sig').replace('\r\n','\n')
 if text.count(before)!=1:raise RuntimeError((name,'Ambiguous mutation'))
 try:
  file.write_bytes(text.replace(before,after).encode());record=run(name,failed,marker)
  patch = subprocess.check_output(['git', '-C', str(repo), 'diff', '--binary', 'HEAD', '--', path])
  if not patch: raise RuntimeError('Empty mutation patch')
  (out/name/'source.patch').write_bytes(patch)
  patch_check = subprocess.run(['git', 'apply', '--reverse', '--check', '-'], cwd=repo, input=patch, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
  (out/name/'patch-check.log').write_bytes(patch_check.stdout)
  if patch_check.returncode != 0: raise RuntimeError('Raw patch does not reverse-check against the actual mutant')
  record.update(patchSha256=hashlib.sha256(patch).hexdigest(), patchReverseCheckExit=patch_check.returncode)
  record.update(sourcePath=path,beforeSha256=hashlib.sha256(original).hexdigest(),mutatedSha256=hashlib.sha256(file.read_bytes()).hexdigest());records.append(record)
 finally:file.write_bytes(original)
 if git('status','--porcelain'):raise RuntimeError('Restoration failure')
 print(name+' reached intended assertion with adjacent passes.',flush=True)
records.append(run('positive-restored'))
if git('status','--porcelain') or git('rev-parse','HEAD')!=source:raise RuntimeError('Source changed')
(out/'qualification.json').write_text(json.dumps(dict(status='passed',sourceRevision=source,successorSha256=SUCCESSOR_SHA256,controlCount=3,records=records),indent=2)+'\n',encoding='utf-8')
