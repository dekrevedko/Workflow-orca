"""Fail-closed G07 registry and native/model evidence checks."""
import sys
if not __debug__:
    raise RuntimeError('G07 optimized Python is forbidden')
sys.dont_write_bytecode = True
import json, os, pathlib, re, xml.etree.ElementTree as E
from test_resource_settlement_qualification import assert_trx, COUNTERS
from test_resource_installed_evidence import sha

ROOT=pathlib.Path(__file__).resolve().parents[2]
REGISTRY='verification/tla/dag-coverage/G07-registry.json'
REGISTRY_SHA='c85455b0d91dd16d31ff15130689889780aad47c04901a733d7df6c01b7506fc'
TLC_SHA='936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88'
PROJECTS={
 'hosting':'OrcaCore.Hosting.Tests','inmemory':'OrcaCore.ProviderCertification',
 'postgresql':'OrcaCore.Providers.PostgreSql.Tests','sqlserver':'OrcaCore.Providers.SqlServer.Tests',
 'core':'OrcaCore.Core.Tests','durable':'OrcaCore.Engine.Durable.Tests','guards':'OrcaCore.DeveloperSurface.Guards'}
COUNTS=dict(hosting=175,inmemory=50,postgresql=71,sqlserver=70,core=19,durable=319,guards=329)
NS={'t':'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}

def require(value,message):
    if not value:raise RuntimeError(message)

def fqn(name):return name.split('(',1)[0]
def dll(project):return ROOT/pathlib.Path(project).parent/'bin/Release/net10.0'/(pathlib.Path(project).stem+'.dll')

def read_registry():
    raw=(ROOT/REGISTRY).read_bytes(); require(sha(raw)==REGISTRY_SHA,'[G07.RegistryHash]')
    value=json.loads(raw); validate_registry(value); return value

def validate_registry(registry):
    require(registry['schemaVersion']==1 and registry['case']=='DAG-G07','[G07.RegistrySchema]')
    require({g['id'] for g in registry['models']}=={'join','start','prepared'} and len(registry['models'])==3,'[G07.ModelFamilies]')
    roles=[]
    for group in registry['models']:
        folder=ROOT/group['directory']; expected={r['path']:r['sha256'] for r in group['files']}
        actual={p.relative_to(ROOT).as_posix() for p in folder.iterdir() if p.is_file()}
        require(actual==set(expected) and len(expected)==len(group['files']),'[G07.ModelClosure] '+group['id'])
        for path,digest in expected.items():require(sha((ROOT/path).read_bytes())==digest,'[G07.ModelInput] '+path)
        profiles=json.loads((folder/'profiles.json').read_bytes())
        require(profiles==group['profiles'] and len({p['name'] for p in profiles})==len(profiles),'[G07.Profiles]')
        require({p.name for p in folder.glob('*.cfg')}=={p['config'] for p in profiles},'[G07.ConfigClosure]')
        require((folder/(group['module']+'.tla')).is_file(),'[G07.Module]')
        roles.extend(p['kind'] for p in profiles)
    require(len(roles)==47 and [roles.count(k) for k in ['normal','mutation','witness']]==[9,19,19],'[G07.ProfileRoles]')
    require({g['id'] for g in registry['native']}==set(PROJECTS) and len(registry['native'])==7,'[G07.NativeGroups]')
    names=[]
    for group in registry['native']:
        project='tests/'+PROJECTS[group['id']]+'/'+PROJECTS[group['id']]+'.csproj'
        require(group['project']==project and (ROOT/project).is_file(),'[G07.Project] '+group['id'])
        require(len(group['names'])==COUNTS[group['id']] and len(set(group['names']))==len(group['names']),'[G07.NativeNames]')
        require(all(s.startswith(PROJECTS[group['id']]+'.') for s in group['names']),'[G07.NativeNamespace]')
        require(group['lane']==('guards' if group['id']=='guards' else 'native'),'[G07.NativeLane]')
        names+=group['names']
    require(len(names)==len(set(names))==1033,'[G07.UniqueNames]')
    explicit=[n for g in registry['explicit'] for n in g['names']]
    require(len(explicit)==len(set(explicit))==20 and not set(explicit)&set(names) and len(registry['explicit'])==9,'[G07.ExplicitNames]')
    for group in registry['explicit']:
        require(all(fqn(n)==group['method'] for n in group['names']) and group['method'].startswith('OrcaCore.Hosting.Tests.DagChildRecoveryTests.'),'[G07.ExplicitMethod]')
        require(group['method'].split('.')[-1] not in registry['workersExcluded'],'[G07.Worker]')
    require(len(registry['compileChecks'])==8,'[G07.CompileClosure]')
    for group in registry['compileChecks']:
        require((ROOT/group['project']).is_file() and all((ROOT/p).is_file() for p in group['required']+group['excluded']),'[G07.CompileInput]')

def check_trx(path,names,native_exit,project):
    require(type(native_exit) is int and native_exit==0,'[G07.NativeExit]')
    try:result=assert_trx(path,names)
    except (AssertionError,ValueError,E.ParseError) as error:raise RuntimeError('[G07.TRX] '+str(error)) from error
    tree=E.parse(path); definitions=tree.findall('.//t:UnitTest',NS); rows=tree.findall('.//t:UnitTestResult',NS)
    by_id={item.get('id'):item for item in definitions}
    require(len(definitions)==len(by_id)==len(rows),'[G07.Definitions]')
    expected=dll(project).resolve()
    for row in rows:
        definition=by_id.get(row.get('testId')); require(definition is not None,'[G07.DefinitionLink]')
        method=definition.find('t:TestMethod',NS)
        require(method is not None and definition.get('name')==row.get('testName') and method.get('className')+'.'+method.get('name')==fqn(row.get('testName')),'[G07.MethodIdentity]')
        require(pathlib.Path(method.get('codeBase')).resolve()==expected,'[G07.TestAssembly]')
        storage=definition.get('storage','').replace('\\','/').casefold()
        require(storage==str(expected).replace('\\','/').casefold(),'[G07.TestStorage]')
    return result

def check_xml(path,group,native_exit,controller_pid):
    require(type(native_exit) is int and native_exit==0,'[G07.NativeExit]')
    tree=E.parse(path); assemblies=tree.findall('assembly'); require(len(assemblies)==1,'[G07.XMLAssembly]')
    assembly=assemblies[0]; expected=dll('tests/OrcaCore.Hosting.Tests/OrcaCore.Hosting.Tests.csproj').resolve()
    require(pathlib.Path(assembly.get('name')).resolve()==expected,'[G07.XMLAssembly]')
    expected_names=set(group['names']); rows=tree.findall('.//test'); actual=[r.get('name').replace('\\"','"') for r in rows]
    require(len(actual)==len(set(actual))==len(expected_names) and set(actual)==expected_names,'[G07.XMLNames]')
    count=len(rows)
    for field in ['total','passed','failed','skipped','not-run','errors']:
        require(assembly.get(field)==str(count if field in ['total','passed'] else 0),'[G07.XMLCounters]')
    require(not tree.findall('.//failure') and not tree.findall('.//errors/error'),'[G07.XMLErrors]')
    pids=[]
    for row in rows:
        require(row.get('result')=='Pass' and row.get('type')+'.'+row.get('method')==group['method'],'[G07.XMLMethod]')
        if group['kind']=='process-controller':
            provider='PostgreSql' if group['method'].split('.')[-1].startswith('PostgreSql') else 'SqlServer'
            text=row.findtext('output',''); matches=re.findall(r'(?m)^(PostgreSql|SqlServer): killed worker (\d+), recovered: (\{[^\n]+\})\.\s*$',text)
            require(len(matches)==1 and matches[0][0]==provider,'[G07.ControllerProvider]')
            _,seed_text,result_text=matches[0]; seed=int(seed_text); result=json.loads(result_text); recovered=result['WorkerPid']
            require(type(recovered) is int and seed>0 and recovered>0 and len({seed,recovered,controller_pid})==3,'[G07.ControllerPids]')
            pids.append(dict(name=row.get('name').replace('\\"','"'),provider=provider,seed=seed,recovered=recovered,controller=controller_pid))
    return dict(passed=count,pids=pids,xmlSha256=sha(path.read_bytes()))

def check_installed_shape(data,source,tree):
    require(data['status']=='passed' and data['sourceClean'] is True and data['sourceRevision']==source and data['sourceTree']==tree and data['packageSourceRevision']==source and type(data['nativeApplicationExecutions']) is int and data['nativeApplicationExecutions']==6,'[G07.InstalledSource]')
    results=data['results']; require(len(results)==2 and all(len(g)==3 for g in results),'[G07.InstalledGroups]')
    require([g[0]['receipt']['Provider'] for g in results]==['PostgreSQL','SQLServer'],'[G07.InstalledProviders]')
    require(all([s['receipt']['Phase'] for s in g]==['seed','operate','cold'] for g in results),'[G07.InstalledPhases]')
    pids=[s['launch']['pid'] for g in results for s in g]
    require(all(type(p) is int and p>0 for p in pids) and len(set(pids))==6,'[G07.InstalledPids]')
    require(isinstance(data.get('metadata'),dict),'[G07.InstalledMetadata]')
    require(type(data['metadata']['nativeExit']) is int and data['metadata']['nativeExit']==0 and type(data['metadata']['pid']) is int and data['metadata']['pid']>0 and data['metadata']['pid'] not in pids,'[G07.InstalledMetadata]')

def model_command(run,group,profile):
    pin=json.loads((ROOT/'verification/tla/toolchain.json').read_bytes())
    java=ROOT/'.codex-run/tla-tools'/pin['java']['directory']/'bin'/('java.exe' if os.name=='nt' else 'java')
    jar=ROOT/'.codex-run/tla-tools/tla2tools.jar'
    require(java.is_file() and jar.is_file() and sha(jar.read_bytes())==TLC_SHA,'[G07.ModelToolFiles]')
    command=[str(java),'-Djava.io.tmpdir='+str(run/'java-tmp'),'-Xmx'+str(group['heapMb'])+'m','-XX:+UseParallelGC','-cp',str(jar),'tlc2.TLC','-workers','1','-seed','1','-fp','0','-metadir',str(run/'states'),'-config',profile['config']]
    if group['livenessAtEnd']:command+=['-lncheck','final']
    return command+[group['module']+'.tla']

def check_models(folder,group,source,source_rows):
    data=json.loads((folder/'results.json').read_bytes()); require(data['sourceRevision']==source and data['jarSha256'].lower()==TLC_SHA and data['tlcRelease']=='v1.7.4' and '21.0.9' in data['javaVersion'],'[G07.ModelToolSource]')
    require(data['sourceManifest']=='source-manifest.json','[G07.ModelCapturePath]')
    capture=json.loads((folder/data['sourceManifest']).read_bytes()); full={r['path']:r['workingSha256'] for r in source_rows}
    require(isinstance(capture,list) and capture and len({r['path'] for r in capture})==len(capture),'[G07.ModelCaptureUnique]')
    for entry in capture:require(entry['path'] in full and entry['sha256'].lower()==full[entry['path']],'[G07.ModelCaptureHash]')
    required={r['path'] for r in group['files']}|{'scripts/verification/Invoke-TlaModelCheck.ps1','scripts/verification/Initialize-TlaTools.ps1','verification/tla/toolchain.json'}
    if group['id'] in ['join','start']:required.add('.github/workflows/dag-child-join.yml')
    if group['id']=='start':required.add('.github/workflows/dag-child-start-cancellation.yml')
    require(required<={r['path'] for r in capture},'[G07.ModelCaptureClosure]')
    rows=data['results']; expected={p['name']:p for p in group['profiles']}
    require(len(rows)==len(expected) and {r['profile'] for r in rows}==set(expected),'[G07.ModelResults]')
    qualified=[]
    for row in rows:
        profile=expected[row['profile']]; run=folder/profile['name']; raw=(run/'tlc.log').read_bytes(); log=raw.decode('utf-8-sig')
        require(row['log']==profile['name']+'/tlc.log','[G07.ModelLogPath]')
        require(row['kind']==profile['kind'] and row['expected']==profile['expected'] and type(row['exitCode']) is int,'[G07.ModelRole]')
        for entry in group['files']:
            p=pathlib.Path(entry['path'])
            if p.suffix=='.tla' or p.name==profile['config']:require(sha((run/p.name).read_bytes())==entry['sha256'],'[G07.ModelCopy]')
        require(row['configSha256'].lower()==sha((run/profile['config']).read_bytes()) and row['timeoutSeconds']==group['timeoutSeconds'] and row['heapMb']==group['heapMb'],'[G07.ModelBudgetConfig]')
        command=row['command']; require(('-lncheck' in command)==group['livenessAtEnd'],'[G07.ModelLivenessCommand]')
        if group['livenessAtEnd']:require(command[command.index('-lncheck')+1]=='final','[G07.ModelLivenessCommand]')
        expected_command=model_command(run,group,profile)
        require(len(command)==len(expected_command),'[G07.ModelCommand]')
        for index,(actual,wanted) in enumerate(zip(command,expected_command)):
            if index in [0,5,14]:require(pathlib.Path(actual).resolve()==pathlib.Path(wanted).resolve(),'[G07.ModelCommand]')
            elif index==1:require(actual.startswith('-Djava.io.tmpdir=') and pathlib.Path(actual.split('=',1)[1]).resolve()==(run/'java-tmp').resolve(),'[G07.ModelCommand]')
            else:require(actual==wanted,'[G07.ModelCommand]')
        violated=re.findall(r'Invariant (\w+) is violated\.',log)
        require(not re.search(r'OutOfMemoryError|Parsing or semantic analysis failed|Error: Deadlock|Error: TLC threw|Error: Attempted|Error: Evaluating',log) and 'Temporal properties were violated.' not in log,'[G07.ModelError]')
        if profile['kind']=='normal':
            counts=re.search(r'([\d,]+) states generated, ([\d,]+) distinct states found, ([\d,]+) states left on queue',log)
            require(row['exitCode']==0 and row['status']=='passed' and not violated and 'Model checking completed. No error has been found.' in log and counts is not None,'[G07.ModelNormal]')
            require(int(counts[2].replace(',',''))>0 and int(counts[3].replace(',',''))==0,'[G07.ModelQueue]')
        else:
            require(row['exitCode']==12 and row['status']=='expected-counterexample' and violated==[profile['expected']] and ('The behavior up to this point is:' in log or 'The following behavior constitutes a counter-example:' in log),'[G07.ModelNegative]')
            states=list(re.finditer(r'(?m)^State (\d+): <[^\r\n]+>\r?$',log))
            require(states and [int(s[1]) for s in states]==list(range(1,len(states)+1)) and '<Initial predicate' in states[0][0],'[G07.ModelTrace]')
            for index,state in enumerate(states):
                body=log[state.end():states[index+1].start() if index+1<len(states) else len(log)]
                require(re.search(r'(?m)^(?:/\\\s*)?[A-Za-z][A-Za-z0-9_]*\s*=',body) is not None,'[G07.ModelTrace]')
        require(row['violatedProperties']==violated,'[G07.ModelSummary]')
        counts=re.search(r'([\d,]+) states generated, ([\d,]+) distinct states found, ([\d,]+) states left on queue',log)
        require(row['stateCounts']==(counts[0] if counts else ''),'[G07.ModelCountSummary]')
        qualified.append(dict(profile=profile['name'],kind=profile['kind'],nativeExit=row['exitCode'],logSha256=sha(raw),stateCounts=row['stateCounts']))
    return qualified
