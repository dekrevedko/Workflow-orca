"""R02 source-removal controls. Run serially in an owned checkout; restore exact bytes in finally."""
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
    if name=='RevokeOnShrink':
        old='            var updated = state with { Pools = Replace(state.Pools, found, resized) };'
        return replace_once(s,old,old+'\n            if (capacity < found.CurrentCapacity) updated = updated with { Tickets = updated.Tickets.Where(t => t.PoolName != pool.Value).ToArray() };')
    if name=='FalseFreeOnRestore':
        old='            if (pool.CurrentCapacity - reserved < requirement.Count)'
        return replace_once(s,old,'            if (state.ResizeOperations.Any(op => op.PoolName == pool.Name && op.Capacity < pool.CurrentCapacity)) reserved = 0;\n'+old)
    if name=='BypassLiveHead':
        old='            if (!CanGrant(working, requirements))\n            {\n                break;\n            }'
        return replace_once(s,old,old.replace('break;','continue;'))
    if name=='BypassStoppedHead':
        old='            if (waiter.ProtectionToken is { } token && !admissions.Allows(token)) break;'
        return replace_once(s,old,old.replace('break;','continue;'))
    if name in ['IgnorePoolBinding','IgnoreCapacityBinding']:
        old='                if (string.Equals(recorded.PoolName, pool.Value, StringComparison.Ordinal) &&\n                    recorded.Capacity == capacity)'
        new='                if (recorded.Capacity == capacity)' if name=='IgnorePoolBinding' else '                if (string.Equals(recorded.PoolName, pool.Value, StringComparison.Ordinal))'
        return replace_once(s,old,new)
    if name=='CurrentReceiptOnReplay':
        return replace_once(s,'if (recorded.Snapshot is { } snapshot) return snapshot;', 'if (recorded.Snapshot is { }) return ManagementSnapshot(loaded.State, pool);')
    if name=='AppendOnResizeReplay':
        old='            if (recorded is not null)\n            {'
        return replace_once(s,old,old+'\n                await TryAppendAsync(version, "mutated-resize-replay", state, cancellationToken);')
    if name=='StaleShrinkCommit':
        old='            if (persisted.Count != expectedVersion)\n            {\n                return ValueTask.FromResult<ResourceGovernanceAppendResult>(\n                    new ResourceGovernanceAppendResult.Conflict(persisted.Count));\n            }'
        new='            if (persisted.Count != expectedVersion)\n            {\n                for (var index = 0; index < copy.Length; index++)\n                    copy[index] = ResourceGovernanceRecord.FromPersisted(persisted.Count + index + 1L,\n                        copy[index].FormatId, copy[index].Payload, copy[index].Checksum);\n            }'
        return replace_once(s,old,new)
    raise ValueError(name)
def run(case,where,negative=False,oracle=None,discriminator=None):
    where.mkdir(parents=True,exist_ok=False)
    with (where/'native.log').open('wb') as log:
        native=subprocess.run(['dotnet','test','tests/OrcaCore.ProviderCertification','-c','Release','-warnaserror','--filter',f'FullyQualifiedName~ResourceQueueResize_MixedPool&DisplayName~{case}','--logger','trx;LogFileName=native.trx','--results-directory',str(where)],cwd=ROOT,stdout=log,stderr=subprocess.STDOUT,timeout=180)
    trx=where/'native.trx';assert trx.is_file(),'No native TRX; compilation/setup failure is not a kill'
    doc=ET.parse(trx);rows=doc.findall('.//t:UnitTestResult',NS);assert len(rows)==1,len(rows)
    expected=f'OrcaCore.ProviderCertification.InMemoryResourceQueueResizeTests.ResourceQueueResize_MixedPool(schedule: {case})'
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
    inventory=json.loads((ROOT/'verification/tla/resource-coverage/R02-runtime-inventory.json').read_text())
    assert sha((ROOT/'verification/tla/resource-coverage/R02-runtime-inventory.json').read_bytes())=='21072c455938c0e3730f4fc27b914ddbe058ad919de4f8e652b0a2709f164c58'
    for entry in inventory['sourceInputs']:assert sha((ROOT/entry['path']).read_bytes())==entry['sha256'],entry['path']
    cases=[('RevokeOnShrink','MixedPoolDebt','AssertOriginalQueueTickets','R02.ShrinkRetainsTickets:'),
        ('FalseFreeOnRestore','MixedPoolDebt','QueueResizeAsync','R02.DebtBlocksAdmission:'),
        ('BypassLiveHead','ClosedHeadPrefix','QueueResizeAsync','R02.LiveHeadBlocksDisjoint:'),
        ('BypassStoppedHead','ClosedHeadPrefix','QueueResizeAsync','R02.StoppedHeadBlocksFollowers:'),
        ('IgnorePoolBinding','HistoricalOperationBinding','QueueResizeAsync','R02.PoolBinding:'),
        ('IgnoreCapacityBinding','HistoricalOperationBinding','QueueResizeAsync','R02.CapacityBinding:'),
        ('CurrentReceiptOnReplay','HistoricalOperationBinding','QueueResizeAsync','R02.HistoricalReceipt:'),
        ('AppendOnResizeReplay','HistoricalOperationBinding','AssertHeadEqual','R02.ResizeReplayReadOnly:'),
        ('StaleShrinkCommit','ReleaseWinsShrink','AssertHeadEqual','R02.ShrinkCAS:')]
    originals={name:(ROOT/name).read_bytes() for name in [AGG,MEM]}
    # Require clean production inputs; never hide a pre-existing edit in a control patch.
    for name,b in originals.items():assert subprocess.check_output(['git','show','HEAD:'+name],cwd=ROOT)==b,name
    results=[]
    try:
        for name,case,oracle,discriminator in cases:
            cell=out/name;cell.mkdir();target=MEM if name=='StaleShrinkCommit' else AGG;path=ROOT/target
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
    assert len(results)==9
    assert subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT).decode().strip()==revision
    assert subprocess.check_output(['git','rev-parse','HEAD^{tree}'],cwd=ROOT).decode().strip()==tree
    d=json.loads((out/'controls.json').read_text());d['status']='passed';d['sourceRevision']=revision;d['sourceTree']=tree;d['runtimeInventorySha256']=sha((ROOT/'verification/tla/resource-coverage/R02-runtime-inventory.json').read_bytes());assert not subprocess.check_output(['git','status','--porcelain=v1'],cwd=ROOT).strip();(out/'controls.json').write_text(json.dumps(d,indent=2)+'\n')
if __name__=='__main__':main()
