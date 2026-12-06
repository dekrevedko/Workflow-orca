"""G06: external package-only public DAG cold recovery on real relational stores."""
import sys
if not __debug__:
    raise RuntimeError('G06 requires enabled validation; optimized Python is forbidden')
sys.dont_write_bytecode = True
import argparse, copy, json, os, pathlib, shutil, subprocess, tempfile, time, uuid
import xml.etree.ElementTree as E
import test_resource_installed_qualification as support
from test_resource_installed_evidence import require, sha, canonical

def write(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value,indent=2)+'\n',encoding='utf-8',newline='\n')

def prepare(repo, feed, out, packages):
    external=pathlib.Path(tempfile.mkdtemp(prefix='orca-g06-installed-')).resolve()
    require(not external.is_relative_to(repo),'G06 external consumer')
    source=repo/'verification/tla/dag-coverage/probes/G06/Consumer'
    for name in ['G06Consumer.csproj','Program.cs']:shutil.copyfile(source/name,external/name)
    project=external/'G06Consumer.csproj'; root=E.parse(project).getroot(); support.validate_project(root)
    direct={r.get('Include'):r.get('Version') for r in root.iter('PackageReference')}
    expected={i:'0.0.0-phase0' for i in ['OrcaCore','OrcaCore.Dag','OrcaCore.Dag.Hosting','OrcaCore.Durable.Hosting','OrcaCore.Providers.PostgreSql','OrcaCore.Providers.SqlServer']}
    expected['Microsoft.Extensions.Hosting']='10.0.9'; require(direct==expected,'G06 exact direct package closure')
    config=E.Element('configuration'); sources=E.SubElement(config,'packageSources'); E.SubElement(sources,'clear')
    E.SubElement(sources,'add',key='candidate',value=str(feed)); E.SubElement(sources,'add',key='external',value='https://api.nuget.org/v3/index.json')
    mapping=E.SubElement(config,'packageSourceMapping'); one=E.SubElement(mapping,'packageSource',key='candidate'); E.SubElement(one,'package',pattern='OrcaCore*')
    two=E.SubElement(mapping,'packageSource',key='external'); E.SubElement(two,'package',pattern='*'); E.ElementTree(config).write(external/'NuGet.Config',encoding='utf-8',xml_declaration=True)
    cache=external/'fresh-cache'
    support.native(['dotnet','restore',str(project),'--configfile',str(external/'NuGet.Config'),'--packages',str(cache),'--no-cache'],out/'restore.log',external)
    assets_path=external/'obj/project.assets.json'; assets=json.loads(assets_path.read_text(encoding='utf-8-sig'))
    require(not any(v.get('type')=='project' for v in assets['libraries'].values()),'G06 no restored source projects')
    require({pathlib.Path(p).resolve() for p in assets['packageFolders']}=={cache},'G06 only fresh external cache')
    resolved={}
    for key,row in assets['libraries'].items():
        ident,version=key.split('/',1)
        if not ident.startswith('OrcaCore'):continue
        require(ident in packages and version=='0.0.0-phase0' and row['sha512'].removeprefix('sha512-')==packages[ident]['sha512'],'G06 exact restored product '+ident)
        package=cache/row['path']/(ident.lower()+'.'+version+'.nupkg')
        require(sha(package.read_bytes())==packages[ident]['packageSha256'],'G06 actual restored nupkg '+ident)
        resolved[ident]=dict(version=version,sha512=row['sha512'])
    closure=set(expected)-{'Microsoft.Extensions.Hosting'}|{'OrcaCore.Core','OrcaCore.Engine.Durable','OrcaCore.Runtime.Protocol','OrcaCore.Provider.Abstractions'}
    require(set(resolved)==closure and len(closure)==10,'G06 exact ten resolved products')
    support.native(['dotnet','build',str(project),'-c','Release','--no-restore','-warnaserror','--nologo'],out/'build.log',external)
    output=external/'bin/Release/net10.0'; saved=out/'installed-assemblies'; saved.mkdir()
    for ident in resolved:
        dll=output/(ident+'.dll'); require(sha(dll.read_bytes())==packages[ident]['assemblySha256'],'G06 installed product lib '+ident)
        shutil.copyfile(dll,saved/dll.name)
    for name in ['G06Consumer.dll','G06Consumer.deps.json','G06Consumer.runtimeconfig.json']:shutil.copyfile(output/name,saved/name)
    for name in ['G06Consumer.csproj','Program.cs','NuGet.Config']:shutil.copyfile(external/name,out/name)
    shutil.copyfile(assets_path,out/'project.assets.json')
    write(out/'restore-identities.json',dict(external=str(external),retainedExternal=True,direct=direct,resolved=resolved))
    return external,output/'G06Consumer.dll',resolved

def validate_stage(stage, packages, external, consumer, prior):
    value=stage['receipt']; launch=stage['launch']; settings=stage['manifest']
    directory=pathlib.Path(stage['directory']); phase=settings['Phase']
    require(json.loads((directory/(phase+'-launch.json')).read_bytes())==launch,'[G06.ActualLaunch]')
    require(json.loads((directory/(phase+'-manifest.json')).read_bytes())==settings,'[G06.ActualManifest]')
    require(type(launch['nativeExit']) is int and launch['nativeExit']==0 and launch['joined'] is True and launch['timedOut'] is False,'G06 actual graceful launch exit')
    require(type(value['SchemaVersion']) is int and value['SchemaVersion']==1 and type(value['Pid']) is int and value['Pid']>0 and type(launch['pid']) is int and value['Pid']==launch['pid'] and value['Pid']!=launch['controllerPid'],'G06 observed fresh PID')
    require(value['ManifestSha256']==launch['manifestSha256']==sha((pathlib.Path(stage['directory'])/(settings['Phase']+'-manifest.json')).read_bytes()),'G06 actual manifest bytes')
    require(value['PriorReceiptSha256']==settings['PriorReceiptSha256']==prior,'G06 receipt chain')
    for name in ['Phase','Provider','Nonce','DatabaseRoute']:require(value[name]==settings[name],'G06 bound '+name)
    require(all(value[k] is True for k in ['HostStarted','HostStopped','HostDisposed']),'G06 complete graceful host lifecycle')
    loaded=value['Assemblies']; names={row['Name'] for row in loaded}
    active='OrcaCore.Providers.PostgreSql' if value['Provider']=='PostgreSQL' else 'OrcaCore.Providers.SqlServer'
    required={'OrcaCore','OrcaCore.Dag','OrcaCore.Dag.Hosting','OrcaCore.Core','OrcaCore.Engine.Durable','OrcaCore.Runtime.Protocol','OrcaCore.Provider.Abstractions','OrcaCore.Durable.Hosting',active}
    restored={'OrcaCore','OrcaCore.Dag','OrcaCore.Dag.Hosting','OrcaCore.Durable.Hosting','OrcaCore.Core','OrcaCore.Engine.Durable','OrcaCore.Runtime.Protocol','OrcaCore.Provider.Abstractions','OrcaCore.Providers.PostgreSql','OrcaCore.Providers.SqlServer'}
    require(len(names)==len(loaded) and required<=names and names<=restored,'G06 actually loaded participating product closure')
    for row in loaded:
        p=pathlib.Path(row['Path']); require(p.resolve()==external/'bin/Release/net10.0'/(row['Name']+'.dll'),'G06 exact loaded output path')
        require(row['Sha256']==sha(p.read_bytes())==packages[row['Name']]['assemblySha256'] and row['Mvid']==packages[row['Name']]['assemblyMvid'],'G06 actual loaded SHA/MVID')
    require(value['ConsumerSha256']==settings['ConsumerSha256']==launch['consumerSha256']==consumer and sha((external/'bin/Release/net10.0/G06Consumer.dll').read_bytes())==consumer,'G06 unchanged built consumer')
    raw=(pathlib.Path(stage['directory'])/(settings['Phase']+'-receipt.json')).read_bytes()
    require(sha(raw)==stage['receiptSha256'] and json.loads(raw)==value,'G06 actual receipt bytes')

def complete(stages,packages,external,consumer):
    require(len(stages)==3,'G06 all three stages')
    require([s['receipt']['Phase'] for s in stages]==['seed','operate','cold'],'G06 exact ordered phases')
    require(len({s['launch']['pid'] for s in stages})==3,'G06 distinct actual application PIDs')
    prior=None
    for stage in stages:validate_stage(stage,packages,external,consumer,prior); prior=stage['receiptSha256']
    receipts=[s['receipt'] for s in stages]
    for field in ['Provider','Nonce','DatabaseRoute']:require(len({r[field] for r in receipts})==1,'G06 single journey '+field)
    seed=receipts[0]['Result']; operated=receipts[1]['Result']; cold=receipts[2]['Result']
    require(stages[0]['manifest'].get('Seed') is None and stages[0]['manifest'].get('Closed') is None and stages[1]['manifest']['Seed']==seed and stages[1]['manifest'].get('Closed') is None and stages[2]['manifest']['Seed']==seed and stages[2]['manifest']['Closed']==operated,'[G06.PhaseFraming]')
    for label,input_value in [('Success',40),('Cancel',50)]:
        item=seed[label]; require(item['Input']==input_value and item==operated[label]==cold[label],'G06 bound seed '+label)
        parent=json.loads(item['Parent']); child=json.loads(item['Child']); wait=json.loads(item['Wait'])
        require(child['Status']==2 and len(child['ActiveWaits'])==1 and child['ActiveWaits'][0]==wait,'G06 public parked wait')
        require(parent['Status']==0 and len(parent['Nodes'])==2 and parent['Nodes'][1]['ChildInstanceId'] is None,'G06 public parked parent')
    require(seed['Success']['RunId']!=seed['Cancel']['RunId'] and seed['Success']['ChildId']!=seed['Cancel']['ChildId'] and seed['Success']['Wait']!=seed['Cancel']['Wait'],'G06 distinct actual runs/children/waits')
    require(operated==cold and all(operated[n] is not None for n in ['SuccessClosed','CancelClosed','Conflict','Acceptance','Replay','Cancellation']),'[G06.ColdObservation]')
    require(json.loads(operated['SuccessClosed']['FirstOutput'])=={'Output':41} and json.loads(operated['SuccessClosed']['SecondOutput'])=={'Output':42},'G06 independently typed success 41/42')
    for n in ['FirstOutput','SecondOutput']:require(json.loads(operated['CancelClosed'][n])['Status']==6,'G06 independent cancelled output')
    require(json.loads(operated['SuccessClosed']['Parent'])['Status']==2 and json.loads(operated['CancelClosed']['Parent'])['Status']==4,'G06 independent terminal states')
    semantic(seed,operated,receipts[0]['Nonce'])

def scalar(value):
    return value['Value'] if isinstance(value,dict) and set(value)=={'Value'} else value

def semantic(seed,operated,nonce):
    waits=[]
    for label,input_value,suffix in [('Success',40,'success'),('Cancel',50,'cancel')]:
        item=seed[label]; parent=json.loads(item['Parent']); child=json.loads(item['Child']); wait=json.loads(item['Wait']); waits.append(scalar(wait['WaitId']))
        require(item['Key']=='g06-'+nonce+'-'+suffix and type(item['Input']) is int and item['Input']==input_value,'[G06.SeedKeyInput]')
        require(scalar(parent['RunId'])==item['RunId'] and scalar(child['InstanceId'])==item['ChildId']==scalar(parent['Nodes'][0]['ChildInstanceId']),'[G06.SeedIdentity]')
        require(scalar(parent['DefinitionId'])=='bc9949c8-4e6b-48bb-95a2-df04e32fd203' and scalar(child['DefinitionId'])=='bc9949c8-4e6b-48bb-95a2-df04e32fd201' and scalar(parent['DefinitionVersion'])==scalar(child['DefinitionVersion'])==1,'[G06.DefinitionBinding]')
        require([scalar(n['NodeId']) for n in parent['Nodes']]==['produce','consume'] and parent['Nodes'][0]['Dependencies']==[] and [scalar(v) for v in parent['Nodes'][1]['Dependencies']]==['produce'],'[G06.Dependency]')
        require(scalar(wait['CorrelationId'])==nonce+'-'+str(input_value) and scalar(wait['EventContract']['EventName'])=='G06-release' and scalar(wait['EventContract']['Version'])==1,'[G06.WaitCoordinates]')
        closed=operated[label+'Closed']; end=json.loads(closed['Parent']); terminal=json.loads(closed['Child'])
        require(scalar(end['RunId'])==item['RunId'] and scalar(end['Nodes'][0]['ChildInstanceId'])==item['ChildId']==scalar(terminal['InstanceId']) and terminal['ActiveWaits']==[] and terminal['Status']==(4 if label=='Success' else 7),'[G06.TerminalChild]')
        require(all(end[k]==parent[k] for k in ['RunId','DefinitionId','DefinitionVersion','DefinitionFingerprint','StartedAt']) and all(terminal[k]==child[k] for k in ['InstanceId','Mode','DefinitionId','DefinitionVersion','DefinitionFingerprint','StartedAt']),'[G06.StableBinding]')
        if label=='Cancel':
            require(end['Nodes'][1]['ChildInstanceId'] is None and all(n['Status']==6 for n in end['Nodes']),'[G06.CancelAdmission]')
            for i,key in enumerate(['FirstOutput','SecondOutput']):require(json.loads(closed[key])['Failure']==end['Nodes'][i]['Failure'],'[G06.CancelFailure]')
    require(len(set(map(canonical,waits)))==2,'[G06.DistinctWaitIds]')
    conflict=json.loads(operated['Conflict']); parent=json.loads(seed['Success']['Parent'])
    require(scalar(conflict['Key'])==seed['Success']['Key'],'[G06.ConflictKey]')
    for prefix in ['Existing','Attempted']:
        for field in ['DefinitionId','DefinitionVersion','DefinitionFingerprint']:require(conflict[prefix+field]==parent[field],'[G06.ConflictBinding]')
    require(scalar(conflict['ExistingInputFingerprint'])==sha(b'40').upper() and scalar(conflict['AttemptedInputFingerprint'])==sha(b'99').upper(),'[G06.ConflictInput]')
    ingress=json.loads(operated['Acceptance']); wait=json.loads(seed['Success']['Wait'])
    require(ingress['Variant']=='Accepted' and ingress['Route']=='Direct' and scalar(ingress['InstanceId'])==seed['Success']['ChildId'],'[G06.DirectTarget]')
    require(all(ingress[k]==wait[k] for k in ['WaitId','EventContract','CorrelationId']) and str(uuid.UUID(scalar(ingress['EventId'])))==scalar(ingress['EventId']),'[G06.DirectWait]')
    replay=json.loads(operated['Replay']); require(replay['WasExisting'] is True and scalar(replay['RunId'])==seed['Success']['RunId'],'[G06.ReplayWinner]')
    require(operated['Cancellation']=='Requested','[G06.Cancellation]')

def semantic_probes(stages,folder,packages,external,consumer):
    probes=[]
    for name,expected in [('wrong-direct-target','[G06.DirectTarget]'),('swapped-cold-observation','[G06.ColdObservation]')]:
        bad=copy.deepcopy(stages); destination=folder/'probes'/name; destination.mkdir(parents=True)
        if name=='wrong-direct-target':
            ingress=json.loads(bad[1]['receipt']['Result']['Acceptance'])
            ingress['InstanceId']=bad[0]['receipt']['Result']['Cancel']['ChildId']
            for s in bad[1:]:s['receipt']['Result']['Acceptance']=json.dumps(ingress,separators=(',',':'))
        else:
            result=bad[2]['receipt']['Result']; result['SuccessClosed'],result['CancelClosed']=result['CancelClosed'],result['SuccessClosed']
        prior=None
        for i,s in enumerate(bad):
            phase=s['manifest']['Phase']; directory=destination/phase; directory.mkdir(); s['directory']=str(directory)
            settings=s['manifest']; settings['PriorReceiptSha256']=prior
            if i>0:settings['Seed']=bad[0]['receipt']['Result']
            if i==2:settings['Closed']=bad[1]['receipt']['Result']
            write(directory/(phase+'-manifest.json'),settings)
            digest=sha((directory/(phase+'-manifest.json')).read_bytes()); s['launch']['manifestSha256']=digest
            s['receipt']['ManifestSha256']=digest; s['receipt']['PriorReceiptSha256']=prior
            write(directory/(phase+'-launch.json'),s['launch']); write(directory/(phase+'-receipt.json'),s['receipt'])
            prior=sha((directory/(phase+'-receipt.json')).read_bytes()); s['receiptSha256']=prior
        try:complete(bad,packages,external,consumer)
        except RuntimeError as error:
            require(expected in str(error),'G06 intended semantic discriminator '+name+': '+str(error))
            probes.append(dict(name=name,rejected=True,error=str(error),expected=expected,synthetic=True,scope='Coherent on-disk copied phase manifests/launches/receipt chain; no native execution credit'))
        else:raise RuntimeError('G06 forged semantic proof survived '+name)
    write(folder/'semantic-probes.json',probes)

def phase(external,dll,folder,settings,connection,packages,consumer,prior):
    name=settings['Phase']; manifest=folder/(name+'-manifest.json'); receipt=folder/(name+'-receipt.json')
    require(not manifest.exists() and not receipt.exists(),'G06 fresh phase outputs'); write(manifest,settings)
    env=os.environ.copy(); env['ORCA_G06_CONNECTION']=connection
    launch=dict(controllerPid=os.getpid(),manifestSha256=sha(manifest.read_bytes()),consumerSha256=consumer,joined=False,timedOut=False)
    support.captured(['dotnet',str(dll),str(manifest),str(receipt)],external,env,folder/(name+'-stdout.log'),folder/(name+'-stderr.log'),folder/(name+'-launch.json'),launch,timeout=240)
    require(launch['nativeExit']==0,'G06 phase native exit0: '+name)
    raw=receipt.read_bytes()
    result=dict(receipt=json.loads(raw),receiptSha256=sha(raw),launch=launch,manifest=settings,directory=str(folder))
    validate_stage(result,packages,external,consumer,prior)
    acknowledgement=f'G06 {settings["Provider"]} {name} passed in PID {launch["pid"]}.'
    require((folder/(name+'-stdout.log')).read_text(encoding='utf-8-sig').splitlines().count(acknowledgement)==1,'G06 exact PID acknowledgement')
    return result

def journey(provider,repo,out,external,dll,packages,consumer):
    folder=out/provider; folder.mkdir(); nonce=uuid.uuid4().hex; name='oc-g06-'+provider.lower()+'-'+nonce[:12]; label='oc.g06.run='+nonce
    image='postgres:17-alpine' if provider=='PostgreSQL' else 'mcr.microsoft.com/mssql/server:2022-latest'
    port=5432 if provider=='PostgreSQL' else 1433; password='G06_TestPassword_2026!'
    args=['docker','run','-d','--name',name,'--label',label,'-p','127.0.0.1::'+str(port)]
    args+=['-e','POSTGRES_USER=orca','-e','POSTGRES_PASSWORD='+password,'-e','POSTGRES_DB=orca'] if provider=='PostgreSQL' else ['-e','ACCEPT_EULA=Y','-e','MSSQL_SA_PASSWORD='+password,'-e','MSSQL_PID=Developer']
    args.append(image); started=False
    try:
        support.native(args,folder/'container-start.log',repo,timeout=180); started=True; limit=time.monotonic()+150; ready=None
        while time.monotonic()<limit:
            query=['docker','exec','-e','PGPASSWORD='+password,name,'psql','-h','127.0.0.1','-U','orca','-d','orca','-Atqc','SELECT 1'] if provider=='PostgreSQL' else ['docker','exec',name,'/opt/mssql-tools18/bin/sqlcmd','-S','tcp:127.0.0.1,1433','-U','sa','-P',password,'-C','-h','-1','-Q','SET NOCOUNT ON; SELECT 1']
            ready=subprocess.run(query,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,timeout=20)
            if ready.returncode==0 and ready.stdout.strip()==b'1':break
            time.sleep(.5)
        require(ready is not None and ready.returncode==0 and ready.stdout.strip()==b'1','G06 actual authenticated TCP readiness')
        (folder/'readiness.log').write_bytes(ready.stdout)
        info=json.loads(subprocess.check_output(['docker','inspect',name]))[0]; published=int(info['NetworkSettings']['Ports'][str(port)+'/tcp'][0]['HostPort'])
        image_info=json.loads(subprocess.check_output(['docker','image','inspect',info['Image']]))[0]
        write(folder/'container.json',dict(id=info['Id'],image=image,imageId=info['Image'],repoDigests=image_info.get('RepoDigests',[]),port=published,readinessNativeExit=0))
        connection=f'Host=127.0.0.1;Port={published};Database=orca;Username=orca;Password={password}' if provider=='PostgreSQL' else f'Server=127.0.0.1,{published};Database=master;User Id=sa;Password={password};TrustServerCertificate=True'
        settings=dict(Phase='seed',Provider=provider,Nonce=nonce,DatabaseRoute=sha(connection.encode()),ConsumerSha256=consumer,PriorReceiptSha256=None)
        seed=phase(external,dll,folder,settings,connection,packages,consumer,None)
        op=dict(settings,Phase='operate',PriorReceiptSha256=seed['receiptSha256'],Seed=seed['receipt']['Result'])
        operated=phase(external,dll,folder,op,connection,packages,consumer,seed['receiptSha256'])
        cold=dict(op,Phase='cold',PriorReceiptSha256=operated['receiptSha256'],Closed=operated['receipt']['Result'])
        closed=phase(external,dll,folder,cold,connection,packages,consumer,operated['receiptSha256'])
        stages=[seed,operated,closed]; complete(stages,packages,external,consumer)
        semantic_probes(stages,folder,packages,external,consumer)
        for probe,expected in [('missing-cold','all three stages'),('reused-cold','exact ordered phases'),('wrong-nonce','bound Nonce')]:
            bad=copy.deepcopy(stages)
            if probe=='missing-cold':bad.pop()
            elif probe=='reused-cold':bad[-1]=copy.deepcopy(stages[1])
            else:bad[-1]['receipt']['Nonce']='foreign-nonce'
            try:complete(bad,packages,external,consumer)
            except RuntimeError as error:
                require(expected in str(error),'G06 intended rejection '+probe+': '+str(error))
                write(folder/(probe+'-rejection.json'),dict(rejected=True,error=str(error),expected=expected))
            else:raise RuntimeError('G06 damaged journey survived '+probe)
        write(folder/'journey.json',stages); print(provider+' G06 installed journey passed',flush=True); return stages
    finally:
        inspect=subprocess.run(['docker','inspect',name],stdout=subprocess.PIPE,stderr=subprocess.STDOUT,timeout=30)
        if inspect.returncode==0:
            actual=json.loads(inspect.stdout)[0]; require(actual['Config']['Labels'].get('oc.g06.run')==nonce,'G06 cleanup owns exact fixture')
            support.native(['docker','rm','-f','-v',name],folder/'container-cleanup.log',repo,timeout=60)
        else:
            text=inspect.stdout.decode(errors='replace').lower()
            require(not started and ('no such object' in text or 'no such container' in text),'G06 cleanup uncertainty: '+text)

def main():
    parser=argparse.ArgumentParser(); parser.add_argument('--feed',required=True); parser.add_argument('--output',required=True); parser.add_argument('--development',action='store_true'); parser.add_argument('--package-source')
    args=parser.parse_args(); repo=pathlib.Path.cwd().resolve(); out=pathlib.Path(args.output).resolve(); feed=pathlib.Path(args.feed).resolve()
    git=lambda *a:subprocess.check_output(['git',*a],cwd=repo)
    source=git('rev-parse','HEAD').decode().strip(); tree=git('rev-parse','HEAD^{tree}').decode().strip(); clean=not git('status','--porcelain=v1','-z')
    require(not out.exists() and (clean or args.development),'G06 fresh output and committed clean source')
    require(not args.package_source or args.development,'G06 alternate package source only nonqualifying development'); out.mkdir(parents=True)
    rows=support.source_index(repo,out/'source-index.jsonl',clean)
    packages=support.feed_packages(repo,feed,args.package_source or source,out)
    external,dll,resolved=prepare(repo,feed,out,packages); consumer=sha(dll.read_bytes())
    metadata=support.measure_metadata(repo,out,external,dll,packages,consumer)
    results=[journey(p,repo,out,external,dll,packages,consumer) for p in ['PostgreSQL','SQLServer']]
    try:complete(results[0][:-1]+results[1][-1:],packages,external,consumer)
    except RuntimeError as error:
        require('receipt chain' in str(error),'G06 intended foreign-chain rejection: '+str(error))
        write(out/'genuine-foreign-cold-rejection.json',dict(rejected=True,error=str(error),expected='receipt chain'))
    else:raise RuntimeError('G06 genuine foreign cold stage survived')
    require(len({s['launch']['pid'] for group in results for s in group})==6,'G06 six distinct actual PIDs')
    require(git('rev-parse','HEAD').decode().strip()==source and git('rev-parse','HEAD^{tree}').decode().strip()==tree,'G06 HEAD/tree stable')
    if not args.development:
        require(not git('status','--porcelain=v1','-z'),'G06 source remains clean')
        for row in rows:require(sha((repo/row['path']).read_bytes())==row['workingSha256'],'G06 source byte closeout '+row['path'])
    write(out/'qualification.json',dict(case='G06',status='development-only' if args.development else 'passed',sourceRevision=source,sourceTree=tree,sourceClean=clean,packageSourceRevision=args.package_source or source,consumerSha256=consumer,metadata=metadata,resolved=resolved,packages=packages,results=results,nativeApplicationExecutions=6,sourcePaths=len(rows),scope='Three graceful application processes per real SQL provider; public package-only APIs; pumps run in cold phase with no explicit redelivery, no forced-crash or storage-nonmutation claim'))

if __name__=='__main__':main()
