"""D04 native source controls, exact named assertions and byte restoration."""
from pathlib import Path
import argparse,hashlib,json,subprocess,xml.etree.ElementTree as E
import sys
sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from ownership_inventory import current_expectation, SUCCESSOR_SHA256

p=argparse.ArgumentParser();p.add_argument('--worktree',required=True);p.add_argument('--output',required=True);a=p.parse_args()
repo=Path(a.worktree).resolve();out=Path(a.output).resolve()
def git(*args):return subprocess.check_output(['git','-C',str(repo),*args]).decode().strip()
if repo==Path(__file__).resolve().parents[5] or out.exists() or Path(git('rev-parse','--show-toplevel')).resolve()!=repo or git('status','--porcelain'):raise RuntimeError('Fresh output and separate clean owned worktree required')
source=git('rev-parse','HEAD');out.mkdir(parents=True)
fixture=current_expectation('verification/tla/durable-coverage/probes/D04/expected-runtime.json', repo);expected=set(fixture['names'])
if len(expected)!=len(fixture['names']) or len(expected)!=30:raise RuntimeError('Exact30 required')
required_inputs={'tests/OrcaCore.Engine.Durable.Tests/Driver/DurableStepOutcomeConformanceTests.cs','tests/OrcaCore.Engine.Durable.Tests/Driver/DurableDeadlineWinnerRaceTests.cs','tests/OrcaCore.Engine.Durable.Tests/Support/DurableTestProvider.cs'}
if fixture['schemaVersion']!=1 or len(fixture['sourceInputs'])!=3 or {r['path'] for r in fixture['sourceInputs']}!=required_inputs:raise RuntimeError('Exact three reviewed runtime sources required')
for row in fixture['sourceInputs']:
 if hashlib.sha256((repo/row['path']).read_bytes().replace(b'\r\n',b'\n')).hexdigest()!=row['sha256']:raise RuntimeError(('Source differs',row['path']))
def run(name,methods=None,failed=set(),marker=None):
 folder=out/name;folder.mkdir();trx=folder/'result.trx'
 names_expected=expected if methods is None else {n for n in expected if any('.'+m+'(' in n or n.endswith('.'+m) for m in methods)}
 selector='FullyQualifiedName~DurableStepOutcomeConformanceTests|FullyQualifiedName~DurableDeadlineWinnerRaceTests' if methods is None else '|'.join('FullyQualifiedName~.'+m for m in methods)
 command=['dotnet','test','tests/OrcaCore.Engine.Durable.Tests','-c','Release','--filter',selector,'--logger','trx;LogFileName=result.trx','--results-directory',str(folder),'--nologo']
 with (folder/'native.log').open('wb') as log:r=subprocess.run(command,cwd=repo,stdout=log,stderr=subprocess.STDOUT,timeout=600)
 if not trx.is_file():raise RuntimeError((name,'Compilation/discovery failure is not a control'))
 root=E.parse(trx);rows=root.findall('.//{*}UnitTestResult');names=[v.get('testName') for v in rows]
 bad=[v for v in rows if v.get('outcome')=='Failed'];passed=[v for v in rows if v.get('outcome')=='Passed']
 if not names_expected or len(names)!=len(set(names)) or set(names)!=names_expected or {v.get('testName') for v in bad}!=failed or len(passed)+len(bad)!=len(rows) or r.returncode!=int(bool(failed)):raise RuntimeError((name,'Wrong exact native result',[(v.get('testName'),v.get('outcome')) for v in rows]))
 summaries=root.findall('.//{*}ResultSummary')
 if len(summaries)!=1 or summaries[0].get('outcome')!=('Failed' if failed else 'Completed'):raise RuntimeError('Wrong summary outcome/cardinality')
 blocks=summaries[0].findall('{*}Counters')
 required_counters=set('total executed passed failed error timeout aborted inconclusive passedButRunAborted notRunnable notExecuted disconnected warning completed inProgress pending'.split())
 if len(blocks)!=1 or set(blocks[0].attrib)!=required_counters:raise RuntimeError('Incomplete native counters')
 counters=blocks[0]
 if any(int(v)!=dict(total=len(rows),executed=len(rows),passed=len(passed),failed=len(bad)).get(k,0) for k,v in counters.attrib.items()):raise RuntimeError('Counter mismatch/skipped credit')
 for row in bad:
  message=row.find('.//{*}Message');stack=row.find('.//{*}StackTrace')
  if message is None or (('[D04.absolute]' if '.DelayedTimerCallback_' in row.get('testName') else '[D04.failure-boundary]') if marker=='[D04.' else marker) not in (message.text or '') or stack is None or row.get('testName').split('(')[0] not in (stack.text or ''):raise RuntimeError((name,'Incidental failure',row.get('testName')))
 record=dict(name=name,sourceRevision=source,nativeExit=r.returncode,total=len(rows),passed=len(passed),failed=len(bad),names=sorted(names),failedNames=sorted(failed),assertion=marker,trxSha256=hashlib.sha256(trx.read_bytes()).hexdigest())
 (folder/'result.json').write_text(json.dumps(record,indent=2)+'\n',encoding='utf-8',newline='\n');return record
base='src/OrcaCore.Engine.Durable/Driver/';helper=base+'DurableFiberDriverExecutor.Helpers.cs';selector=base+'DurablePolicyWinnerSelector.cs'
boundary=['DelayedTimerCallback_UsesAbsoluteDeadlineAtResult','BusinessFailureObservation_UsesSameAbsoluteBoundary']
capture='TimelyBusinessReturn_SurvivesCaptureCrossingDeadline';timely='TimelySelectedResult_SurvivesDelayedAppendOnSameClock';late='LatePhysicalReturn_AfterCommittedRetryCannotChangeWinner';cancel='RequestedCancellation_IsNotAnEligibleDeadlineRetry';early='EarlyTimerNotification_RearmsOriginalDeadline';arm='InitialTimerArm_ClockRollbackCannotLeavePendingAttemptDisarmed';cleanup='TimerCleanup_DoesNotHoldOwnershipWhileQuiescingCallback';single='SelectedTimeout_RemainsWinnerWhenPostSelectionWorkCompletesExecution';other='TimeoutWinnerSelector_SelectsOnceAndDoesNotReobserveTaskCompletion'
def cases(method,predicate=lambda n:True):return {n for n in expected if ('.'+method+'(' in n or n.endswith('.'+method)) and predicate(n)}
# One property per mutation; adjacent valid schedules remain in the selected native run.
controls=[
 ('allow-exact-deadline',selector,'true, now >= deadline);','true, resultAvailable ? now > deadline : now >= deadline);',boundary,set.union(*(cases(m,lambda n:'ticks: 0)' in n) for m in boundary)),'[D04.',3),
 ('observe-after-capture',selector,'            var result = await operation().ConfigureAwait(false);\n            if (Volatile.Read(ref winner) == 0)\n                Elect(await ReadTimeAsync().ConfigureAwait(false), resultAvailable: true, cancellation: false, out _);','            var result = await operation().ConfigureAwait(false);',[capture]+boundary[:1],cases(capture),'[D04.capture]',3),
 ('omit-early-rearm',helper,'if (remainder is { } next)','if (rearm && remainder is { } next)',[early,timely],cases(early),'[D04.early]',1),
 ('release-physical-slot',helper,'                            context.Processor.Runtime.RetainPhysical(stepThrottleLease.RetainUntil(executionTask));\n                            ObserveLateAttempt(executionTask);','                            ObserveLateAttempt(executionTask);',[late,timely],cases(late),'[D04.physical-slot]',2),
 ('dispose-token-before-physical-return',helper,'Task.WhenAll(cancellationWork ?? Task.CompletedTask, physicalCompletion ?? Task.CompletedTask)','Task.WhenAll(cancellationWork ?? Task.CompletedTask, Task.CompletedTask)',[late,timely],cases(late),'[D04.physical-token]',2),
 ('wrap-requested-structured-cancellation','src/OrcaCore.Core/Execution/StructuredInvocationCache.cs','cancelled.CancellationToken != cancellationToken','cancelled.CancellationToken == cancellationToken',[cancel,timely],cases(cancel,lambda n:'byOperator: False)' in n and 'area: "root"' not in n),'[D04.cancel]',2),
 ('dispose-timer-under-ownership',helper,'try { timeoutTimer?.Dispose(); }','try { lock (timeoutOwnership) { timeoutTimer?.Dispose(); } }',[cleanup,timely],cases(cleanup),'[D04.timer.dispose]',1),
 ('discard-initial-arm-remainder',helper,'                await NotifyAsync().ConfigureAwait(false);','                remaining = deadline - context.TimeProvider.GetUtcNow();\n                if (remaining > TimeSpan.Zero) timeoutTimer.Change(remaining, Timeout.InfiniteTimeSpan);\n                else decision.OnTimer();',[arm,timely],cases(arm),'[D04.timer.arm]',1),
 ('reelect-before-publication',selector,'if (winner != 0) return winner == 1;','if (winner != 0 && decision.Task.IsCompleted) return winner == 1;',[single,other],cases(single),'[D04.single-winner]',1),
]
# Initial arm and callback rearm now share NotifyAsync. Disable only rearm.
# The election has two guards: the wrapper fast path and the in-lock winner.
additional_edits = {
 'omit-early-rearm': [
    ('async Task NotifyAsync()', 'async Task NotifyAsync(bool rearm = true)'),
    ('ignored => _ = NotifyAsync(),', 'ignored => _ = NotifyAsync(rearm: false),')],
 'reelect-before-publication': [
    ('if (Volatile.Read(ref winner) == 0)\n            Elect(await ReadTimeAsync().ConfigureAwait(false), resultAvailable: true, cancellation: false, out _);',
     'if (!decision.Task.IsCompleted)\n            Elect(await ReadTimeAsync().ConfigureAwait(false), resultAvailable: true, cancellation: false, out _);')]
}
records=[run('positive-before')]
for name,path,before,after,methods,failed,marker,count in controls:
 file=repo/path;original=file.read_bytes();text=original.decode('utf-8-sig').replace('\r\n','\n')
 if len(failed)!=count:raise RuntimeError((name,'Wrong expected set'))
 for old,new in [(before,after),*additional_edits.get(name,[])]:
  if text.count(old)!=1:raise RuntimeError((name,'Ambiguous source mutation',old))
  text=text.replace(old,new)
 try:
  file.write_text(text,encoding='utf-8',newline='\n');record=run(name,methods,failed,marker)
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
 print(name+' reached exact named assertions and adjacent passes.',flush=True)
records.append(run('positive-restored'))
if git('status','--porcelain') or git('rev-parse','HEAD')!=source:raise RuntimeError('Frozen source changed')
(out/'qualification.json').write_text(json.dumps(dict(status='passed',sourceRevision=source,successorSha256=SUCCESSOR_SHA256,controlCount=len(controls),records=records),indent=2)+'\n',encoding='utf-8',newline='\n')
