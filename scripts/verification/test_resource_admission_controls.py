"""R01 source-removal controls. Run serially in an owned checkout; restore exact bytes in finally."""
if not __debug__: raise RuntimeError('Source controls require enabled Python assertions.')
from pathlib import Path
import argparse, hashlib, json, subprocess, xml.etree.ElementTree as ET
ROOT=Path(__file__).resolve().parents[2]
AGG='src/OrcaCore.Durable.Hosting/ResourceLeases/SerializedResourceGovernanceAggregate.cs'
MEM='src/OrcaCore.Providers.InMemory/InMemoryResourceGovernanceStore.cs'
NS={'t':'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}
COUNTERS={'total','executed','passed','failed','error','timeout','aborted','inconclusive','passedButRunAborted','notRunnable','notExecuted','disconnected','warning','completed','inProgress','pending'}
def sha(b):return hashlib.sha256(b).hexdigest()
def replace_once(s,old,new):
    assert s.count(old)==1,(old,s.count(old))
    return s.replace(old,new)
def mutate(name,s):
    if name=='FirstPoolOnly':
        return replace_once(s,'IEnumerable<ResourcePoolRequirement> requirements)\n    {\n        foreach (var requirement in requirements)', 'IEnumerable<ResourcePoolRequirement> requirements)\n    {\n        foreach (var requirement in requirements.Take(1))')
    if name=='PublishFirstTicket':
        return replace_once(s,'StringComparer.Ordinal))\n        {\n            var poolIndex', 'StringComparer.Ordinal).Take(1))\n        {\n            var poolIndex')
    if name in ['UnguardedGrant','UnguardedQueue']:
        op,state=('reservation-granted','grantedState') if name=='UnguardedGrant' else ('reservation-queued','queuedState')
        return replace_once(s,f'TryAppendAsync(version, "{op}", {state}, cancellationToken, admissions.Versions)',f'TryAppendAsync(version, "{op}", {state}, cancellationToken)')
    if name.startswith('DropSecondOwner'):
        return replace_once(s,'.Distinct().Where(Versions.ContainsKey).ToDictionary(id => id, id => Versions[id]);', '.Distinct().Where(Versions.ContainsKey).Take(1).ToDictionary(id => id, id => Versions[id]);')
    if name=='StaleGovernanceCommit':
        old='''            if (persisted.Count != expectedVersion)
            {
                return ValueTask.FromResult<ResourceGovernanceAppendResult>(
                    new ResourceGovernanceAppendResult.Conflict(persisted.Count));
            }'''
        new='''            if (persisted.Count != expectedVersion)
            {
                for (var index = 0; index < copy.Length; index++)
                    copy[index] = ResourceGovernanceRecord.FromPersisted(persisted.Count + index + 1L,
                        copy[index].FormatId, copy[index].Payload, copy[index].Checksum);
            }'''
        return replace_once(s,old,new)
    if name=='AppendOnReplay':
        return replace_once(s,'if (Satisfies(held, request.Requirements))\n            {', 'if (Satisfies(held, request.Requirements))\n            {\n                await TryAppendAsync(version, "mutated-replay", state, cancellationToken);')
    raise ValueError(name)
def run(case,where,negative=False,oracle=None,discriminator=None):
    where.mkdir(parents=True,exist_ok=False)
    with (where/'native.log').open('wb') as log:
        native=subprocess.run(['dotnet','test','tests/OrcaCore.ProviderCertification','-c','Release','-warnaserror','--filter',f'FullyQualifiedName~ResourceAdmission_MultiPool&DisplayName~{case}','--logger','trx;LogFileName=native.trx','--results-directory',str(where)],cwd=ROOT,stdout=log,stderr=subprocess.STDOUT,timeout=180)
    trx=where/'native.trx';assert trx.is_file(),'No native TRX; compilation/setup failure is not a kill'
    doc=ET.parse(trx);rows=doc.findall('.//t:UnitTestResult',NS);assert len(rows)==1,len(rows)
    expected=f'OrcaCore.ProviderCertification.InMemoryProviderCertificationTests.ResourceAdmission_MultiPool(schedule: {case})'
    assert rows[0].get('testName')==expected,rows[0].get('testName')
    c=doc.find('.//t:ResultSummary/t:Counters',NS).attrib;assert set(c)==COUNTERS
    counts={k:int(v) for k,v in c.items()};assert counts['total']==counts['executed']==1
    expected_outcome='Failed' if negative else 'Passed';assert rows[0].get('outcome')==expected_outcome
    assert native.returncode==(1 if negative else 0),native.returncode
    for k,v in counts.items():assert v==(1 if k in ['total','executed',expected_outcome.lower()] else 0),(k,v)
    if negative:
        error=rows[0].find('t:Output/t:ErrorInfo',NS);message=error.findtext('t:Message','',NS);stack=error.findtext('t:StackTrace','',NS)
        assert discriminator in message and oracle in stack,(message,stack)
        assert 'OperationCanceledException' not in message and 'TimeoutException' not in message
    return {'nativeExit':native.returncode,'testName':expected,'outcome':expected_outcome,'counters':counts,'trxSha256':sha(trx.read_bytes()),'oracle':oracle,'messageDiscriminator':discriminator}
def main():
    parser=argparse.ArgumentParser();parser.add_argument('--output',required=True);args=parser.parse_args();out=Path(args.output).resolve();out.mkdir(parents=True,exist_ok=False)
    assert not subprocess.check_output(['git','status','--porcelain=v1'],cwd=ROOT).strip(),'Controls require a clean committed source target'
    revision=subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT).decode().strip()
    tree=subprocess.check_output(['git','rev-parse','HEAD^{tree}'],cwd=ROOT).decode().strip()
    inventory=json.loads((ROOT/'verification/tla/resource-coverage/R01-runtime-inventory.json').read_text())
    assert sha((ROOT/'verification/tla/resource-coverage/R01-runtime-inventory.json').read_bytes())=='b26363ce3512eeaa9d6f5eecfdfa41425bec8c79f94de7e748a22877e2ea1940'
    for entry in inventory['sourceInputs']:assert sha((ROOT/entry['path']).read_bytes())==entry['sha256'],entry['path']
    cases=[('FirstPoolOnly','QueueNoPartialAndPromote','AtomicAdmissionAsync'),('PublishFirstTicket','GrantAndReplay','AssertWhole'),('UnguardedGrant','OwnerChangesBeforeGrant','AssertHeadEqual'),('UnguardedQueue','OwnerChangesBeforeQueue','AssertHeadEqual'),('DropSecondOwnerRelease','BatchSecondOwnerChangesRelease','AssertHeadEqual'),('DropSecondOwnerResize','BatchSecondOwnerChangesResize','AssertHeadEqual'),('StaleGovernanceCommit','GovernanceConflictAndRetry','AssertHeadEqual'),('AppendOnReplay','GrantAndReplay','AssertHeadEqual')]
    originals={name:(ROOT/name).read_bytes() for name in [AGG,MEM]}
    # Require clean production inputs; never hide a pre-existing edit in a control patch.
    for name,b in originals.items():assert subprocess.check_output(['git','show','HEAD:'+name],cwd=ROOT)==b,name
    results=[]
    try:
        for name,case,oracle in cases:
            cell=out/name;cell.mkdir();target=MEM if name=='StaleGovernanceCommit' else AGG;path=ROOT/target
            discriminator={'FirstPoolOnly':'R01.SecondPoolCapacity: expected Queued, actual Granted',
                'PublishFirstTicket':'R01.WholeTicketSet:', 'UnguardedGrant':'R01.OwnerAdmissionFence:',
                'UnguardedQueue':'R01.OwnerAdmissionFence:', 'DropSecondOwnerRelease':'R01.AllSelectedOwnersFence:',
                'DropSecondOwnerResize':'R01.AllSelectedOwnersFence:', 'StaleGovernanceCommit':'R01.GovernanceCAS:',
                'AppendOnReplay':'R01.ReplayReadOnly:'}[name]
            before=run(case,cell/'before')
            original=originals[target];mutated=mutate(name,original.decode()).encode();assert mutated!=original
            try:
                path.write_bytes(mutated)
                patch=subprocess.check_output(['git','diff','--binary','--',target],cwd=ROOT);assert patch
                patchpath=cell/'source.patch';patchpath.write_bytes(patch)
                reverse=subprocess.run(['git','apply','--reverse','--check',str(patchpath)],cwd=ROOT,capture_output=True);assert reverse.returncode==0,reverse.stderr
                killed=run(case,cell/'mutant',True,oracle,discriminator)
            finally:path.write_bytes(original)
            assert path.read_bytes()==original
            after=run(case,cell/'after')
            record={'control':name,'source':target,'sourceBeforeSha256':sha(original),'mutatedSha256':sha(mutated),'restoredSha256':sha(path.read_bytes()),'patchSha256':sha(patch),'reverseCheckExit':reverse.returncode,'before':before,'mutant':killed,'after':after}
            results.append(record);(out/'controls.json').write_text(json.dumps({'status':'in-progress','sourceRevision':subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT).decode().strip(),'controls':results},indent=2)+'\n');print(name,'killed with exact assertion and positive flanks',flush=True)
    finally:
        for name,b in originals.items():(ROOT/name).write_bytes(b)
    assert len(results)==8
    assert subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT).decode().strip()==revision
    assert subprocess.check_output(['git','rev-parse','HEAD^{tree}'],cwd=ROOT).decode().strip()==tree
    d=json.loads((out/'controls.json').read_text());d['status']='passed';d['sourceRevision']=revision;d['sourceTree']=tree;d['runtimeInventorySha256']=sha((ROOT/'verification/tla/resource-coverage/R01-runtime-inventory.json').read_bytes());assert not subprocess.check_output(['git','status','--porcelain=v1'],cwd=ROOT).strip();(out/'controls.json').write_text(json.dumps(d,indent=2)+'\n')
if __name__=='__main__':main()
