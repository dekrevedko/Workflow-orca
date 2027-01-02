"""Compile only in fresh scratch copies. A fault counts only if the independent check rejects it."""
import subprocess as sp
from pathlib import Path
import sys, shutil
root=Path(sys.argv[1]).resolve()
cache=Path.home()/'.nuget/packages'
cases=[
 ('late-start','WorkflowInstanceStatus.Pending, LifecycleTrigger.Start','WorkflowInstanceStatus.Completed, LifecycleTrigger.Start'),
 ('wrong-election','=> InstanceDecision.Final,','=> InstanceDecision.Cancel,'),
 ('wrong-publication','Decision<P>.Move(P.Deferred,Reason.Busy)','Decision<P>.Move(P.Published,Reason.Busy)'),
 ('foreign-proof','static p=>p==Proof.Exact','static p=>p==Proof.TicketLoss'),
 ('stale-attempt','static c=>c.CanMark','static c=>c.Live && c.Eligible')]
for arm in ['B','C']:
    for name,old,new in cases:
        folder=root/'negative'/arm/name
        folder.mkdir(parents=True,exist_ok=False)
        for path in (root/'trials'/arm).glob('*.cs*'):
            if path.is_file(): shutil.copyfile(path,folder/path.name)
        src=folder/('Reference.cs' if name in ['late-start','wrong-election'] else 'Domain.cs')
        text=src.read_text()
        assert old in text
        src.write_text(text.replace(old,new,1))
        sp.run(['dotnet','build','Trial.csproj','-c','Release','-p:Flavor='+arm,'-p:NuGetAudit=false','--source',str(cache)],cwd=folder,check=True,stdout=sp.DEVNULL)
        binary=folder/'bin/Release/net10.0/Trial.exe'
        proc=sp.run([binary],cwd=folder,capture_output=True,text=True,timeout=30)
        msg=proc.stdout+proc.stderr
        assert proc.returncode and 'oracle mismatch' in msg and 'Check.Verify' in msg,(arm,name,msg)
        print(arm,name,'oracle mismatch',flush=True)
