"""Exact eight explicit application-process replacement cases, live relational stores."""
from pathlib import Path
import argparse,hashlib,json,re,subprocess,xml.etree.ElementTree as E
import sys
sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from ownership_inventory import current_expectation, SUCCESSOR_SHA256

p=argparse.ArgumentParser();p.add_argument('--output',required=True);a=p.parse_args()
repo=Path.cwd();out=Path(a.output).resolve()
def git(*args):return subprocess.check_output(['git',*args],cwd=repo).decode().strip()
if git('status','--porcelain') or out.exists():raise RuntimeError('Clean source and fresh output required')
source=git('rev-parse','HEAD');out.mkdir(parents=True)
fixture=current_expectation('verification/tla/durable-coverage/probes/D04/expected-process.json', repo)
expected_names={f'OrcaCore.Hosting.Tests.DurableStepOutcomeTests.{p}ProcessRestart(loseAcknowledgement: {loss}, maxAttempts: {n})' for p in ['PostgreSql','SqlServer'] for loss in ['False','True'] for n in [1,2]}
required_inputs={'tests/OrcaCore.Hosting.Tests/DurableStepOutcomeTests.ProcessRestart.cs','tests/OrcaCore.Hosting.Tests/DurableStepOutcomeTests.Scenarios.cs'}
if fixture['schemaVersion']!=1 or len(fixture['names'])!=8 or set(fixture['names'])!=expected_names or len(fixture['sourceInputs'])!=2 or {r['path'] for r in fixture['sourceInputs']}!=required_inputs:raise RuntimeError('Exact eight names and two process sources required')
for row in fixture['sourceInputs']:
 if hashlib.sha256((repo/row['path']).read_bytes().replace(b'\r\n',b'\n')).hexdigest()!=row['sha256']:raise RuntimeError(('Unreviewed process source',row['path']))
def run(command,log):
 with log.open('wb') as f:result=subprocess.run(command,cwd=repo,stdout=f,stderr=subprocess.STDOUT,timeout=1200)
 if result.returncode:raise RuntimeError((command,'Native exit',result.returncode))
 return result.returncode
build=['dotnet','build','tests/OrcaCore.Hosting.Tests','-c','Release','-warnaserror','--nologo'];run(build,out/'build.log')
results=[]
for provider in ['PostgreSql','SqlServer']:
 folder=out/provider;folder.mkdir();xml=folder/'result.xml'
 command=['dotnet','run','--project','tests/OrcaCore.Hosting.Tests','-c','Release','--no-build','--','-explicit','only','-method','OrcaCore.Hosting.Tests.DurableStepOutcomeTests.'+provider+'ProcessRestart','-showLiveOutput','-xml',str(xml)]
 run(command,folder/'native.log');root=E.parse(xml);rows=root.findall('.//test');names=[v.get('name') for v in rows]
 expected={n for n in fixture['names'] if '.'+provider+'ProcessRestart(' in n}
 if len(rows)!=4 or len(names)!=len(set(names)) or set(names)!=expected or any(v.get('result')!='Pass' for v in rows):raise RuntimeError((provider,'Wrong discovery/result'))
 assemblies=root.findall('.//assembly');counters={'total','passed','failed','errors','skipped','not-run'}
 if len(assemblies)!=1 or not counters.issubset(assemblies[0].attrib):raise RuntimeError('One assembly and complete native counters required')
 if any(int(assemblies[0].get(k))!=dict(total=4,passed=4).get(k,0) for k in counters):raise RuntimeError('Assembly counters/skip mismatch')
 for row in rows:
  output=row.findtext('output','');m=re.fullmatch(provider+r', lost ack=(False|True), maxAttempts=([12])\. Killed PID (\d+)\. Recovered: (\{.*\})\s*',output)
  if not m:raise RuntimeError('Missing actual process evidence')
  identity=re.fullmatch(r'OrcaCore.Hosting.Tests.DurableStepOutcomeTests.(PostgreSql|SqlServer)ProcessRestart\(loseAcknowledgement: (False|True), maxAttempts: ([12])\)',row.get('name'))
  if not identity or (identity[1],identity[2],identity[3])!=(provider,m[1],m[2]):raise RuntimeError('Output does not belong to its exact test identity')
  lost=identity[2]=='True';budget=int(identity[3]);seed=int(m[3]);recovered=json.loads(m[4]);state=11 if lost else 10 if budget==1 else 22
  if any(x['recovery']['InstanceId']==recovered['InstanceId'] for x in results):raise RuntimeError('Replayed process output/instance')
  expected_status='Failed' if state==10 else 'Completed';attempts=[2] if state==22 else []
  if seed<=0 or recovered['WorkerPid']<=0 or seed==recovered['WorkerPid'] or recovered['Status']!=expected_status or recovered['State']!=state or recovered['RecoveryAttempts']!=attempts or not recovered['InstanceId']:raise RuntimeError('Incorrect recovery winner/identity')
  results.append(dict(name=row.get('name'),seedPid=seed,recovery=recovered,nativeExit=0))
 print(provider+' exact four process cases passed.',flush=True)
images=[]
for tag in ['postgres:17-alpine','mcr.microsoft.com/mssql/server:2022-latest']:
 image=json.loads(subprocess.check_output(['docker','image','inspect',tag]))[0]
 images.append(dict(tag=tag,id=image['Id'],repoDigests=image.get('RepoDigests',[])))
if git('status','--porcelain') or git('rev-parse','HEAD')!=source:raise RuntimeError('Frozen source changed')
(out/'qualification.json').write_text(json.dumps(dict(status='passed',sourceRevision=source,successorSha256=SUCCESSOR_SHA256,count=8,processBoundary='hard-killed seed and distinct recovery process; database server remains running',results=results,images=images),indent=2)+'\n',encoding='utf-8',newline='\n')
