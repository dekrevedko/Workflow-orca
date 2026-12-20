"""D05 actual source controls: complete-tail, cause and provider-returned identity."""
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
registry=json.loads((repo/'verification/tla/durable-coverage/probes/D05/runtime-suites.json').read_text(encoding='utf-8-sig'))
counts={'Durable':24,'PostgreSQL':4,'SQLServer':4,'Dispatcher':1}
if registry['schemaVersion']!=1 or len(registry['suites'])!=4 or {s['id']:s['count'] for s in registry['suites']}!=counts:raise RuntimeError('Exact four suites required')
suites={s['id']:s for s in registry['suites']};expected={}
paths={'Durable':{'tests/OrcaCore.Engine.Durable.Tests/Events/DurablePublishTests.cs','tests/OrcaCore.Engine.Durable.Tests/Events/DurableCoherentLoadTests.cs'},'PostgreSQL':{'tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlProviderCertificationTests.cs','tests/OrcaCore.ProviderCertification/RuntimePositionCertification.cs','tests/OrcaCore.Hosting.Tests/DagEventStoreProbe.cs','tests/OrcaCore.ProviderCertification/InstanceOwnerTests.cs'},'SQLServer':{'tests/OrcaCore.Providers.SqlServer.Tests/SqlServerProviderCertificationTests.cs','tests/OrcaCore.ProviderCertification/RuntimePositionCertification.cs','tests/OrcaCore.Hosting.Tests/DagEventStoreProbe.cs','tests/OrcaCore.ProviderCertification/InstanceOwnerTests.cs'},'Dispatcher':{'tests/OrcaCore.Hosting.Tests/WorkflowEventDispatcherTests.cs'}}
for name,suite in suites.items():
 fixture=current_expectation(suite['expectation'], repo);expected[name]=set(fixture['names'])
 if fixture['schemaVersion']!=1 or len(expected[name])!=len(fixture['names']) or len(expected[name])!=counts[name] or fixture['expectedCount']!=counts[name] or len(fixture['sourceInputs'])!=len(paths[name]) or {v['path'] for v in fixture['sourceInputs']}!=paths[name]:raise RuntimeError('Wrong inventory/source set')
 for row in fixture['sourceInputs']:
  if hashlib.sha256((repo/row['path']).read_bytes().replace(b'\r\n',b'\n')).hexdigest()!=row['sha256']:raise RuntimeError(('Source differs',row['path']))
def run(name,selected=None,failed=set(),marker=None,crash_only=False):
 folder=out/name;folder.mkdir();records=[];all_names=[];all_failed=set()
 for ident in selected or counts:
  suite=suites[ident];target=folder/ident;target.mkdir();trx=target/'result.trx'
  names_expected={n for n in expected[ident] if 'HostFailureAroundPublishCommit_' in n} if crash_only and ident=='Durable' else expected[ident]
  selector='FullyQualifiedName~HostFailureAroundPublishCommit_' if crash_only and ident=='Durable' else suite['filter']
  intended=failed & names_expected
  command=['dotnet','test',suite['project'],'-c','Release','--filter',selector,'--logger','trx;LogFileName=result.trx','--results-directory',str(target),'--nologo']
  with (target/'native.log').open('wb') as log:native=subprocess.run(command,cwd=repo,stdout=log,stderr=subprocess.STDOUT,timeout=1200)
  if not trx.is_file():raise RuntimeError((name,'Compilation/discovery failure is not a control'))
  root=E.parse(trx);rows=root.findall('.//{*}UnitTestResult');names=[v.get('testName') for v in rows];bad=[v for v in rows if v.get('outcome')=='Failed'];passed=[v for v in rows if v.get('outcome')=='Passed']
  if not names_expected or len(names)!=len(set(names)) or set(names)!=names_expected or {v.get('testName') for v in bad}!=intended or len(passed)+len(bad)!=len(rows) or native.returncode!=int(bool(intended)):raise RuntimeError((name,ident,'Wrong exact native result',[(v.get('testName'),v.get('outcome')) for v in rows]))
  summaries=root.findall('.//{*}ResultSummary')
  if len(summaries)!=1 or summaries[0].get('outcome')!=('Failed' if intended else 'Completed'):raise RuntimeError('Wrong summary outcome/cardinality')
  blocks=summaries[0].findall('{*}Counters');keys=set('total executed passed failed error timeout aborted inconclusive passedButRunAborted notRunnable notExecuted disconnected warning completed inProgress pending'.split())
  if len(blocks)!=1 or set(blocks[0].attrib)!=keys or any(int(v)!=dict(total=len(rows),executed=len(rows),passed=len(passed),failed=len(bad)).get(k,0) for k,v in blocks[0].attrib.items()):raise RuntimeError('Incomplete/wrong native counters')
  for row in bad:
   message=row.findtext('.//{*}Message','');stack=row.findtext('.//{*}StackTrace','')
   if marker not in message or row.get('testName').split('(')[0] not in stack:raise RuntimeError((name,'Incidental failure',row.get('testName')))
  records.append(dict(suite=ident,nativeExit=native.returncode,total=len(rows),passed=len(passed),failed=len(bad),names=sorted(names),failedNames=sorted(intended),trxSha256=hashlib.sha256(trx.read_bytes()).hexdigest()))
  all_names+=names;all_failed|=intended
 if all_failed!=failed or len(all_names)!=len(set(all_names)):raise RuntimeError('Unexecuted/duplicate expected controls')
 record=dict(name=name,sourceRevision=source,total=len(all_names),passed=len(all_names)-len(failed),failed=len(failed),assertion=marker,results=records)
 (folder/'result.json').write_text(json.dumps(record,indent=2)+'\n',encoding='utf-8',newline='\n');return record
relational=expected['PostgreSQL']|expected['SQLServer'];publish={n for n in relational if '.InterleavedCheckpointLoad' in n}
controls=[
 ('first-tail-only','src/OrcaCore.Engine.Durable/Execution/DurableAggregateLoader.cs','var needsReload = tail.FirstOrDefault(','var needsReload = tail.Take(1).FirstOrDefault(',['PostgreSQL','SQLServer'],{n for n in publish if 'afterTail: False)' in n},'[D05.whole-tail]',False,2),
 ('omit-publication-cause','src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.cs','                        fiber.CurrentCausationEventId,','                        null,',['PostgreSQL','SQLServer','Durable'],publish,'[D05.causation]',True,4),
 # Keep immutable metadata validation intact. Corrupt only the claim returned to the dispatcher.
 ('replace-pg-claim-row-id','src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.cs','        return records;','        return records.Select(r => r.Kind == OutboxKinds.WorkflowEvent ? r with { OutboxRecordId = OutboxRecordId.New() } : r).ToArray();',['PostgreSQL','SQLServer'],{n for n in publish if '.PostgreSqlProviderCertificationTests.' in n},'[D05.winner.identity]',False,2),
 ('replace-memory-returned-row-id','src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs','            return Task.FromResult<IReadOnlyList<OutboxWrite>>(claimed);','            return Task.FromResult<IReadOnlyList<OutboxWrite>>(claimed.Select(r => r.Kind == OutboxKinds.WorkflowEvent ? r with { OutboxRecordId = OutboxRecordId.New() } : r).ToArray());',['Durable'],{n for n in expected['Durable'] if 'HostFailureAroundPublishCommit_' in n and 'failure: AfterApply)' in n},'[D05.recovery.identity]',False,1),
]
records=[run('positive-before')]
for name,path,before,after,selected,failed,marker,crash_only,count in controls:
 file=repo/path;original=file.read_bytes();text=original.decode('utf-8-sig').replace('\r\n','\n')
 if text.count(before)!=1 or len(failed)!=count:raise RuntimeError((name,'Ambiguous source/expected set'))
 try:
  file.write_text(text.replace(before,after),encoding='utf-8',newline='\n');record=run(name,selected,failed,marker,crash_only)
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
 print(name+' reached exact assertions and adjacent passes.',flush=True)
records.append(run('positive-restored'))
if git('status','--porcelain') or git('rev-parse','HEAD')!=source:raise RuntimeError('Frozen source changed')
(out/'qualification.json').write_text(json.dumps(dict(status='passed',sourceRevision=source,successorSha256=SUCCESSOR_SHA256,controlCount=4,records=records),indent=2)+'\n',encoding='utf-8',newline='\n')
