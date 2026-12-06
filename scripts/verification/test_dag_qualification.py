"""G07 exact-source DAG qualification. Run from the repository root."""
import sys
if not __debug__:
    raise RuntimeError('G07 optimized Python is forbidden')
sys.dont_write_bytecode = True
import argparse, copy, json, os, pathlib, re, shutil, signal, subprocess, time, uuid, zipfile, xml.etree.ElementTree as E
import dag_qualification_evidence as check
import test_resource_installed_qualification as support
import test_dag_installed_qualification as installed

ROOT=check.ROOT
def write(path,value):
    path.parent.mkdir(parents=True,exist_ok=True)
    path.write_text(json.dumps(value,indent=2)+'\n',encoding='utf-8',newline='\n')
def git(*args):return subprocess.check_output(['git',*args],cwd=ROOT)

def terminate_tree(child,prefix):
    if os.name=='nt':
        killed=subprocess.run(['taskkill','/PID',str(child.pid),'/T','/F'],stdout=subprocess.PIPE,stderr=subprocess.STDOUT,timeout=30)
        prefix.with_suffix('.kill.log').write_bytes(killed.stdout)
        return dict(treeKillExit=killed.returncode)
    try:os.killpg(child.pid,signal.SIGKILL)
    except ProcessLookupError:pass
    return dict(treeKillSignal='SIGKILL')

def run(args,prefix,timeout=1200,expected=0):
    prefix.parent.mkdir(parents=True,exist_ok=True)
    launch=dict(controllerPid=os.getpid(),arguments=[str(a) for a in args],joined=False,timedOut=False)
    with prefix.with_suffix('.stdout.log').open('wb') as stdout, prefix.with_suffix('.stderr.log').open('wb') as stderr:
        options=dict(cwd=ROOT,env=os.environ.copy(),stdout=stdout,stderr=stderr)
        if os.name=='nt':options['creationflags']=subprocess.CREATE_NO_WINDOW|subprocess.CREATE_NEW_PROCESS_GROUP
        else:options['start_new_session']=True
        write(prefix.with_suffix('.launch.json'),launch)
        child=subprocess.Popen([str(a) for a in args],**options)
        started=time.monotonic()
        primary_error=None
        try:
            launch['pid']=child.pid; write(prefix.with_suffix('.launch.json'),launch)
            try:child.wait(timeout=timeout)
            except subprocess.TimeoutExpired:launch['timedOut']=True; raise
        except BaseException as error:primary_error=error; raise
        finally:
            errors=[]
            try:
                if child.poll() is None:
                    launch['killedOnFailure']=True
                    try:launch.update(terminate_tree(child,prefix))
                    except Exception as error:errors.append(type(error).__name__+': '+str(error))
            finally:
                if child.poll() is None:
                    try:child.kill()
                    except Exception as error:errors.append(type(error).__name__+': '+str(error))
                try:launch['nativeExit']=child.wait(timeout=30); launch['joined']=True
                except Exception as error:errors.append(type(error).__name__+': '+str(error))
                finally:
                    launch['elapsedSeconds']=round(time.monotonic()-started,3)
                    if errors:launch['cleanupErrors']=errors
                    try:write(prefix.with_suffix('.launch.json'),launch)
                    except Exception as error:
                        errors.append(type(error).__name__+': '+str(error)); print('G07 launch receipt write failed: '+str(error),file=sys.stderr)
            if errors and primary_error is None:raise RuntimeError('[G07.NativeCleanup] '+str(errors))
    check.require(type(launch['nativeExit']) is int and launch['nativeExit']==expected and launch['timedOut'] is False,'[G07.NativeExit] '+prefix.name)
    return launch

def discovery(project,filter_text,prefix):
    args=['dotnet','test',project,'-c','Release','--no-build','--no-restore','--list-tests']
    if filter_text:args+=['--filter',filter_text]
    run(args,prefix)
    rows=[s.strip() for s in prefix.with_suffix('.stdout.log').read_text(encoding='utf-8-sig').splitlines() if s.strip().startswith('OrcaCore.')]
    check.require(rows and len(rows)==len(set(rows)),'[G07.DiscoveryUnique]')
    return rows

def source_start(out,expected):
    source=git('rev-parse','HEAD').decode().strip(); tree=git('rev-parse','HEAD^{tree}').decode().strip()
    if os.environ.get('GITHUB_ACTIONS')=='true':check.require(expected is not None,'[G07.ExpectedCheckout]')
    check.require(expected is None or source==expected,'[G07.Source]')
    check.require(not git('status','--porcelain=v1','-z'),'[G07.SourceClean]')
    run(['pwsh','-NoProfile','-File','scripts/verification/Write-QualificationCheckout.ps1','-OutputPath',str(out/'checkout.json')],out/'checkout-command')
    rows=support.source_index(ROOT,out/'source-index.jsonl',True)
    value=dict(sourceRevision=source,sourceTree=tree,sourcePaths=len(rows),sourceClean=True,workspace=str(ROOT),evidenceDirectory=str(out),platform=sys.platform)
    write(out/'source.json',value); return value,rows

def source_end(source,rows):
    check.require(git('rev-parse','HEAD').decode().strip()==source['sourceRevision'] and git('rev-parse','HEAD^{tree}').decode().strip()==source['sourceTree'] and not git('status','--porcelain=v1','-z'),'[G07.SourceDrift]')
    for row in rows:check.require(check.sha((ROOT/row['path']).read_bytes())==row['workingSha256'],'[G07.SourceBytes] '+row['path'])

def build(out):
    run(['dotnet','--info'],out/'dotnet-info')
    run(['dotnet','build','OrcaCore.slnx','-c','Release','-warnaserror','--nologo'],out/'build',1800)

def compile_checks(registry,out):
    result=[]
    for index,group in enumerate(registry['compileChecks']):
        prefix=out/('compile-'+str(index)); run(['dotnet','msbuild',group['project'],'-getItem:Compile','-p:Configuration=Release'],prefix)
        data=json.loads(prefix.with_suffix('.stdout.log').read_text(encoding='utf-8-sig'))
        actual={pathlib.Path(v['FullPath']).resolve().relative_to(ROOT).as_posix() for v in data['Items']['Compile']}
        check.require(set(group['required'])<=actual and not set(group['excluded'])&actual,'[G07.CompileItems] '+group['project'])
        result.append(dict(project=group['project'],items=sorted(actual),required=group['required'],excluded=group['excluded']))
    write(out/'compile.json',result)

def ordinary(group,out):
    project=group['project']; folder=out/group['id']
    if group['kind']=='hosting-ordinary':
        binary=check.dll(project); before=check.sha(binary.read_bytes())
        run(['pwsh','-NoProfile','-File','scripts/verification/Invoke-OrdinaryHostingQualification.ps1','-Lane','All','-NoBuild','-OutputDirectory',str(folder)],out/'hosting-wrapper',1800)
        receipt=json.loads((folder/'qualification.json').read_bytes()); tests=[r for r in receipt['native'] if r['stage']=='test']
        check.require(len(tests)==1 and receipt['status']=='passed' and receipt['lane']=='All' and receipt['sourceRevision']==git('rev-parse','HEAD').decode().strip() and receipt['sourceTree']==git('rev-parse','HEAD^{tree}').decode().strip() and receipt['trxSha256']==check.sha((folder/'runtime.trx').read_bytes()) and set(receipt['names'])==set(group['names']),'[G07.HostingReceipt]')
        result=check.check_trx(folder/'runtime.trx',group['names'],tests[0]['nativeExit'],project)
        check.require(check.sha(binary.read_bytes())==before,'[G07.BinaryDrift]')
        result.update(assemblySha256=before,wrapperReceiptSha256=check.sha((folder/'qualification.json').read_bytes()))
    else:
        folder.mkdir(); actual=discovery(project,group['filter'],folder/'discovery')
        check.require(set(actual)==set(group['names']),'[G07.DiscoveryNames] '+group['id'])
        binary=check.dll(project); before=check.sha(binary.read_bytes())
        args=['dotnet','test',project,'-c','Release','--no-build','--no-restore','--logger','trx;LogFileName=runtime.trx','--results-directory',str(folder)]
        if group['filter']:args+=['--filter',group['filter']]
        launch=run(args,folder/'runtime',3600)
        result=check.check_trx(folder/'runtime.trx',group['names'],launch['nativeExit'],project)
        check.require(check.sha(binary.read_bytes())==before,'[G07.BinaryDrift]')
        result.update(assemblySha256=before,discoverySha256=check.sha((folder/'discovery.stdout.log').read_bytes()))
    return dict(id=group['id'],project=project,**result)

def native_mode(registry,out,lane):
    build(out); compile_checks(registry,out)
    if lane=='guards':
        feed=ROOT/'artifacts/phase0-packages'; run(['pwsh','-NoProfile','-File','tests/OrcaCore.DeveloperSurface.Guards/pack-exact-package-feed.ps1','-OutputDirectory',str(feed),'-NoBuild'],out/'pack',1200)
        os.environ['ORCACORE_PUBLIC_API_PACKAGE_FEED']=str(feed)
        support.feed_packages(ROOT,feed,git('rev-parse','HEAD').decode().strip(),out)
    results=[ordinary(g,out) for g in registry['native'] if g['lane']==lane]
    explicit=[]
    if lane=='native':
        project='tests/OrcaCore.Hosting.Tests/OrcaCore.Hosting.Tests.csproj'; binary=check.dll(project); before=check.sha(binary.read_bytes())
        for index,group in enumerate(registry['explicit']):
            folder=out/('explicit-'+str(index)); folder.mkdir()
            # Discovery is separate from execution; only the parent methods are launched.
            actual=discovery(project,'FullyQualifiedName='+group['method'],folder/'discovery')
            check.require(set(actual)==set(group['names']),'[G07.ExplicitDiscovery]')
            launch=run(['dotnet',str(binary),'-explicit','only','-method',group['method'],'-xml',str(folder/'runtime.xml')],folder/'runtime',1200)
            checked=check.check_xml(folder/'runtime.xml',group,launch['nativeExit'],launch['pid'])
            explicit.append(dict(method=group['method'],kind=group['kind'],**checked))
        check.require(check.sha(binary.read_bytes())==before,'[G07.BinaryDrift]')
    return dict(ordinary=results,explicit=explicit,passed=sum(r['passed'] for r in results)+sum(r['passed'] for r in explicit))

def models_mode(registry,out,family,source):
    group=next(g for g in registry['models'] if g['id']==family); folder=out/'models'
    args=['pwsh','-NoProfile','-File','scripts/verification/Invoke-TlaModelCheck.ps1','-ModelDirectory',group['directory'],'-ModuleName',group['module'],'-TimeoutSeconds',str(group['timeoutSeconds']),'-HeapMb',str(group['heapMb']),'-OutputDirectory',str(folder)]
    if group['livenessAtEnd']:args+=['-CheckLivenessAtEnd']
    run(args,out/'tlc',max(1800,group['timeoutSeconds']*len(group['profiles'])+300))
    rows=[json.loads(s) for s in (out/'source-index.jsonl').read_text(encoding='utf-8').splitlines()]
    checked=check.check_models(folder,group,source,rows)
    tool=out/'toolchain'; tool.mkdir(); shutil.copyfile(ROOT/'.codex-run/tla-tools/tla2tools.jar',tool/'tla2tools.jar'); shutil.copyfile(ROOT/'verification/tla/toolchain.json',tool/'pins.json')
    return dict(family=family,profiles=checked,count=len(checked),genericSourceManifestScope='Subset captured by stock runner; source-index.jsonl is the complete verified Git input supplement')

def installed_mode(out,source):
    build(out); feed=out/'feed'
    run(['pwsh','-NoProfile','-File','tests/OrcaCore.DeveloperSurface.Guards/pack-exact-package-feed.ps1','-OutputDirectory',str(feed),'-NoBuild'],out/'pack',1200)
    run([sys.executable,'scripts/verification/test_dag_installed_qualification.py','--feed',str(feed),'--output',str(out/'installed')],out/'installed-command',1800)
    data=json.loads((out/'installed/qualification.json').read_bytes())
    check.check_installed_shape(data,source,git('rev-parse','HEAD^{tree}').decode().strip())
    for stages in data['results']:installed.complete(stages,data['packages'],pathlib.Path(json.loads((out/'installed/restore-identities.json').read_bytes())['external']),data['consumerSha256'])
    base=out/'installed'; metadata_raw=(base/'metadata-receipt.json').read_bytes(); metadata=json.loads(metadata_raw); launch=json.loads((base/'metadata-launch.json').read_bytes())
    check.require(metadata['Pid']==launch['pid']==data['metadata']['pid'] and launch['nativeExit']==0 and launch['joined'] is True and launch['timedOut'] is False and check.sha(metadata_raw)==data['metadata']['receiptSha256'] and len(metadata['Assemblies'])==13,'[G07.InstalledMetadata]')
    reject_count=0
    for provider in ['PostgreSQL','SQLServer']:
        folder=base/provider
        for name,expected in [('missing-cold','all three stages'),('reused-cold','exact ordered phases'),('wrong-nonce','bound Nonce')]:
            probe=json.loads((folder/(name+'-rejection.json')).read_bytes()); check.require(probe['rejected'] is True and probe['expected']==expected and expected in probe['error'],'[G07.InstalledReject]'); reject_count+=1
        probes=json.loads((folder/'semantic-probes.json').read_bytes()); check.require({p['name'] for p in probes}=={'wrong-direct-target','swapped-cold-observation'} and len(probes)==2,'[G07.InstalledReject]')
        for probe in probes:check.require(probe['rejected'] is True and probe['synthetic'] is True and probe['expected'] in probe['error'],'[G07.InstalledReject]'); reject_count+=1
    foreign=json.loads((base/'genuine-foreign-cold-rejection.json').read_bytes()); check.require(foreign['rejected'] is True and foreign['expected']=='receipt chain' and 'receipt chain' in foreign['error'] and reject_count+1==11,'[G07.InstalledReject]')
    return dict(applicationPhases=6,metadata=data['metadata'],qualificationSha256=check.sha((out/'installed/qualification.json').read_bytes()))

def controls_mode(registry,out):
    probes=[]
    def reject(name,expected,action):
        try:action()
        except (RuntimeError,AssertionError) as error:
            check.require(expected in str(error),'[G07.ControlReason] '+name+': '+str(error)); probes.append(dict(name=name,rejected=True,expected=expected,error=str(error)))
        else:raise RuntimeError('[G07.ControlSurvived] '+name)
    wrong=copy.deepcopy(registry); wrong['native'][0]['project']='tests/OrcaCore.Core.Tests/OrcaCore.Core.Tests.csproj'
    reject('wrong-project','[G07.Project]',lambda:check.validate_registry(wrong))
    cfg=ROOT/'verification/tla/dag-prepared-admission/source-ranked.cfg'; original=cfg.read_bytes()
    try:
        check.require(original.count(b'INVARIANT Safety')==1,'[G07.ControlFixture]'); cfg.write_bytes(original.replace(b'INVARIANT Safety',b'INVARIANT TypeOK'))
        reject('weakened-valid-config','[G07.ModelInput]',lambda:check.validate_registry(registry))
    finally:cfg.write_bytes(original)
    names=registry['native'][0]['names'][:2]; project=registry['native'][0]['project']
    def fixture(path,names):
        root=E.Element('{'+check.NS['t']+'}TestRun'); results=E.SubElement(root,'{'+check.NS['t']+'}Results'); definitions=E.SubElement(root,'{'+check.NS['t']+'}TestDefinitions')
        for name in names:
            ident=str(uuid.uuid5(uuid.NAMESPACE_URL,name)); E.SubElement(results,'{'+check.NS['t']+'}UnitTestResult',testId=ident,testName=name,outcome='Passed')
            definition=E.SubElement(definitions,'{'+check.NS['t']+'}UnitTest',id=ident,name=name,storage=str(check.dll(project)).replace('\\','/').casefold())
            cls,method=check.fqn(name).rsplit('.',1); E.SubElement(definition,'{'+check.NS['t']+'}TestMethod',codeBase=str(check.dll(project)),className=cls,name=method)
        summary=E.SubElement(root,'{'+check.NS['t']+'}ResultSummary',outcome='Completed'); E.SubElement(summary,'{'+check.NS['t']+'}Counters',**{k:str(len(names) if k in ['total','executed','passed'] else 0) for k in check.COUNTERS})
        E.ElementTree(root).write(path,encoding='utf-8',xml_declaration=True)
    baseline=out/'baseline.trx'; fixture(baseline,names); check.check_trx(baseline,names,0,project)
    for fault in ['dropped','duplicate','skipped','empty','bad-counter','wrong-assembly']:
        path=out/(fault+'.trx'); tree=E.parse(baseline); rows=tree.findall('.//t:UnitTestResult',check.NS); parent=tree.find('t:Results',check.NS)
        if fault=='dropped':parent.remove(rows[0])
        elif fault=='duplicate':parent.append(copy.deepcopy(rows[0]))
        elif fault=='skipped':rows[0].set('outcome','NotExecuted')
        elif fault=='empty':
            for row in rows:parent.remove(row)
        elif fault=='bad-counter':tree.find('.//t:Counters',check.NS).set('error','1')
        else:tree.find('.//t:TestMethod',check.NS).set('codeBase',str(ROOT/'wrong.dll'))
        tree.write(path,encoding='utf-8',xml_declaration=True)
        reject(fault,'[G07.TestAssembly]' if fault=='wrong-assembly' else '[G07.TRX]',lambda:check.check_trx(path,names,0,project))
    reject('nonzero-native','[G07.NativeExit]',lambda:check.check_trx(baseline,names,1,project))
    reject('boolean-native','[G07.NativeExit]',lambda:check.check_trx(baseline,names,False,project))
    # Synthetic classifier fixtures exercise the completed-search queue defense;
    # they are never presented as TLC execution or a qualified profile family.
    model=copy.deepcopy(next(g for g in registry['models'] if g['id']=='prepared'))
    model['profiles']=[next(p for p in model['profiles'] if p['name']=='source-ranked')]
    run(['pwsh','-NoProfile','-File','scripts/verification/Initialize-TlaTools.ps1'],out/'parser-tool-bootstrap',600)
    source_rows=[json.loads(s) for s in (out/'source-index.jsonl').read_text(encoding='utf-8').splitlines()]
    mf=out/'model-parser'; mr=mf/'source-ranked'; mr.mkdir(parents=True)
    for entry in model['files']:
        path=pathlib.Path(entry['path'])
        if path.suffix=='.tla' or path.name=='source-ranked.cfg':shutil.copyfile(ROOT/path,mr/path.name)
    model_row=dict(profile='source-ranked',kind='normal',expected='',exitCode=0,status='passed',configSha256=check.sha((mr/'source-ranked.cfg').read_bytes()),timeoutSeconds=900,heapMb=4096,command=check.model_command(mr,model,model['profiles'][0]),violatedProperties=[],stateCounts='2 states generated, 1 distinct states found, 0 states left on queue',log='source-ranked/tlc.log')
    capture=[dict(path=r['path'],sha256=r['workingSha256']) for r in source_rows]
    write(mf/'source-manifest.json',capture)
    model_data=dict(sourceRevision=git('rev-parse','HEAD').decode().strip(),jarSha256=check.TLC_SHA,tlcRelease='v1.7.4',javaVersion='synthetic classifier fixture 21.0.9',sourceManifest='source-manifest.json',results=[model_row])
    log='Model checking completed. No error has been found.\n'+model_row['stateCounts']+'\n'
    (mr/'tlc.log').write_text(log,encoding='utf-8'); write(mf/'results.json',model_data)
    check.check_models(mf,model,model_data['sourceRevision'],source_rows)
    bad=copy.deepcopy(model_data); bad['results'][0]['stateCounts']=model_row['stateCounts'].replace('0 states left','1 states left'); write(mf/'results.json',bad)
    (mr/'tlc.log').write_text(log.replace('0 states left','1 states left'),encoding='utf-8')
    reject('unfinished-model-queue','[G07.ModelQueue]',lambda:check.check_models(mf,model,model_data['sourceRevision'],source_rows))
    (mr/'tlc.log').write_text(log,encoding='utf-8'); write(mf/'results.json',model_data)
    bad=copy.deepcopy(model_data); bad['results']=[]; write(mf/'results.json',bad)
    reject('missing-model-profile','[G07.ModelResults]',lambda:check.check_models(mf,model,model_data['sourceRevision'],source_rows))
    write(mf/'results.json',model_data)
    for name,index,replacement in [('permuted-config',16,'source-independent.cfg'),('permuted-module',len(model_row['command'])-1,'DagChildJoin.tla')]:
        bad=copy.deepcopy(model_data); bad['results'][0]['command'][index]=replacement; write(mf/'results.json',bad)
        reject(name,'[G07.ModelCommand]',lambda:check.check_models(mf,model,model_data['sourceRevision'],source_rows))
    write(mf/'results.json',model_data)
    bad_capture=copy.deepcopy(capture); bad_capture[0]['sha256']='0'*64; write(mf/'source-manifest.json',bad_capture)
    reject('forged-model-capture','[G07.ModelCaptureHash]',lambda:check.check_models(mf,model,model_data['sourceRevision'],source_rows))
    write(mf/'source-manifest.json',capture)
    start_model=copy.deepcopy(next(g for g in registry['models'] if g['id']=='start')); start_model['profiles']=[next(p for p in start_model['profiles'] if p['name']=='Source')]
    sf=out/'model-start-parser'; sr=sf/'Source'; sr.mkdir(parents=True); profile=start_model['profiles'][0]
    for entry in start_model['files']:
        path=pathlib.Path(entry['path'])
        if path.suffix=='.tla' or path.name==profile['config']:shutil.copyfile(ROOT/path,sr/path.name)
    start_row=dict(model_row,profile='Source',log='Source/tlc.log',configSha256=check.sha((sr/profile['config']).read_bytes()),timeoutSeconds=start_model['timeoutSeconds'],heapMb=start_model['heapMb'],command=check.model_command(sr,start_model,profile))
    write(sf/'results.json',dict(model_data,results=[start_row])); write(sf/'source-manifest.json',capture); (sr/'tlc.log').write_text(log,encoding='utf-8')
    check.check_models(sf,start_model,model_data['sourceRevision'],source_rows)
    write(sf/'source-manifest.json',[r for r in capture if r['path']!='.github/workflows/dag-child-start-cancellation.yml'])
    reject('missing-start-workflow-capture','[G07.ModelCaptureClosure]',lambda:check.check_models(sf,start_model,model_data['sourceRevision'],source_rows))
    negative=copy.deepcopy(model); negative['profiles']=[next(p for p in next(g for g in registry['models'] if g['id']=='prepared')['profiles'] if p['name']=='mapped-binding')]
    profile=negative['profiles'][0]; nr=mf/profile['name']; nr.mkdir()
    for entry in negative['files']:
        path=pathlib.Path(entry['path'])
        if path.suffix=='.tla' or path.name==profile['config']:shutil.copyfile(ROOT/path,nr/path.name)
    negative_row=dict(model_row,profile=profile['name'],kind='mutation',expected=profile['expected'],exitCode=12,status='expected-counterexample',configSha256=check.sha((nr/profile['config']).read_bytes()),command=check.model_command(nr,negative,profile),violatedProperties=[profile['expected']],log=profile['name']+'/tlc.log')
    trace='Invariant '+profile['expected']+' is violated.\nThe behavior up to this point is:\nState 1: <Initial predicate>\ns = [v |-> 2]\n'+negative_row['stateCounts']+'\n'
    negative_data=dict(model_data,results=[negative_row]); write(mf/'results.json',negative_data); (nr/'tlc.log').write_text(trace,encoding='utf-8')
    check.check_models(mf,negative,model_data['sourceRevision'],source_rows)
    (nr/'tlc.log').write_text(trace.replace('State 1: <Initial predicate>\ns = [v |-> 2]\n',''),encoding='utf-8')
    reject('intro-only-model-trace','[G07.ModelTrace]',lambda:check.check_models(mf,negative,model_data['sourceRevision'],source_rows))
    with zipfile.ZipFile(ROOT/'verification/tla/dag-coverage/evidence/G06-local-evidence.zip') as archive:journey=json.loads(archive.read('clean/qualification.json'))
    check.check_installed_shape(journey,journey['sourceRevision'],journey['sourceTree'])
    for name,expected in [('empty-installed','[G07.InstalledGroups]'),('repeated-provider','[G07.InstalledProviders]')]:
        bad=copy.deepcopy(journey); bad['results']=[] if name=='empty-installed' else [bad['results'][0],bad['results'][0]]
        reject(name,expected,lambda:check.check_installed_shape(bad,journey['sourceRevision'],journey['sourceTree']))
    group=next(g for g in registry['explicit'] if g['kind']=='process-controller'); path=out/'controller.xml'
    root=E.Element('assemblies'); assembly=E.SubElement(root,'assembly',name=str(check.dll(project)),total=str(len(group['names'])),passed=str(len(group['names'])),failed='0',skipped='0',errors='0',**{'not-run':'0'})
    cls,method=group['method'].rsplit('.',1)
    for name in group['names']:
        row=E.SubElement(assembly,'test',name=name,result='Pass',type=cls,method=method); E.SubElement(row,'output').text='PostgreSql: killed worker 1001, recovered: {"WorkerPid":1002}.'
    E.ElementTree(root).write(path,encoding='utf-8',xml_declaration=True); check.check_xml(path,group,0,1003)
    for output in root.findall('.//output'):output.text=output.text.replace('PostgreSql:','SqlServer:')
    E.ElementTree(root).write(path,encoding='utf-8',xml_declaration=True)
    reject('swapped-controller-provider','[G07.ControllerProvider]',lambda:check.check_xml(path,group,0,1003))
    saved_terminate=globals()['terminate_tree']
    def fail_tree(child,prefix):raise OSError('controlled tree termination failure')
    globals()['terminate_tree']=fail_tree
    try:
        prefix=out/'cleanup-failure-probe'
        try:run([sys.executable,'-c','import time; time.sleep(30)'],prefix,.2)
        except subprocess.TimeoutExpired:
            launch=json.loads(prefix.with_suffix('.launch.json').read_bytes())
            check.require(launch['timedOut'] is True and launch['joined'] is True and launch['nativeExit']!=0 and any('controlled tree termination failure' in e for e in launch['cleanupErrors']),'[G07.CleanupControl]')
            probes.append(dict(name='tree-cleanup-error-still-joined',rejected=True,primary='TimeoutExpired',joined=True))
        else:raise RuntimeError('[G07.CleanupControlSurvived]')
    finally:globals()['terminate_tree']=saved_terminate
    wrong_source=out/'wrong-source-output'; prefix=out/'wrong-source-command'
    run([sys.executable,'scripts/verification/test_dag_qualification.py','--mode','preflight','--output',str(wrong_source),'--expected-source','0'*40],prefix,60,expected=1)
    check.require('[G07.Source]' in prefix.with_suffix('.stderr.log').read_text(encoding='utf-8-sig') and json.loads((wrong_source/'failure.json').read_bytes())['error']=='[G07.Source]' and not (wrong_source/'qualification.json').exists(),'[G07.WrongSourceRejection]')
    probes.append(dict(name='wrong-source',rejected=True,expected='[G07.Source]',nativeExit=1))
    for file in ['scripts/verification/test_dag_qualification.py','scripts/verification/dag_qualification_evidence.py']:
        prefix=out/(pathlib.Path(file).stem+'-optimized'); run([sys.executable,'-O',file,'--help'],prefix,30,expected=1)
        check.require('G07 optimized Python is forbidden' in prefix.with_suffix('.stderr.log').read_text(encoding='utf-8-sig'),'[G07.Optimized]')
        probes.append(dict(name=file+' optimized',rejected=True,nativeExit=1))
    write(out/'controls.json',probes); return dict(probes=len(probes),syntheticEvidence=True,scope='Gate parser/registry/source controls only; no product execution credit')

def main():
    parser=argparse.ArgumentParser(); parser.add_argument('--mode',required=True,choices=['models','native','guards','installed','controls','preflight']); parser.add_argument('--family',choices=['join','start','prepared']); parser.add_argument('--output',required=True); parser.add_argument('--expected-source')
    args=parser.parse_args(); check.require(pathlib.Path.cwd().resolve()==ROOT,'[G07.WorkingDirectory]'); out=pathlib.Path(args.output).resolve()
    check.require(not out.exists(),'[G07.FreshOutput]')
    if out.is_relative_to(ROOT):check.require(subprocess.run(['git','check-ignore','-q',str(out)],cwd=ROOT).returncode==0,'[G07.IgnoredOutput]')
    out.mkdir(parents=True)
    try:
        registry=check.read_registry(); source,rows=source_start(out,args.expected_source)
        for key,value in [('MSBUILDDISABLENODEREUSE','1'),('DOTNET_CLI_USE_MSBUILD_SERVER','0'),('UseSharedCompilation','false')]:os.environ[key]=value
        if args.mode=='models':
            check.require(args.family is not None,'[G07.FamilyRequired]'); result=models_mode(registry,out,args.family,source['sourceRevision'])
        elif args.mode in ['native','guards']:result=native_mode(registry,out,args.mode)
        elif args.mode=='installed':result=installed_mode(out,source['sourceRevision'])
        elif args.mode=='controls':result=controls_mode(registry,out)
        else:result=dict(preflight=True)
        source_end(source,rows)
        write(out/'qualification.json',dict(status='passed',mode=args.mode,family=args.family,registrySha256=check.REGISTRY_SHA,**source,result=result))
        print('G07',args.mode,args.family or '', 'passed at',source['sourceRevision'],flush=True)
    except Exception as error:
        write(out/'failure.json',dict(status='failed',type=type(error).__name__,error=str(error),head=git('rev-parse','HEAD').decode().strip())); raise

if __name__=='__main__':main()
