"""Disposable experiment. Which start transactions actually block a second host? Testcontainers only.
Run from an exact 045b4caa checkout. Uses the checked-in grouping workload and a scratch export. No runtime files in a checkout are edited.
"""
import argparse,os,sys,subprocess
from pathlib import Path
os.environ["DOTNET_PROCESSOR_COUNT"]="3"
sys.path.insert(0,str(Path.cwd()/"eng/qualification/ContinuationScheduling"))
from compare_grouping import prepare,ROOT
sha="045b4caa9b3997cee86d4e0127555f384087f70f"
args=argparse.ArgumentParser(description=__doc__)
args.add_argument("out",type=Path)

a=args.parse_args()
dest=a.out.resolve()
if dest.is_relative_to(ROOT.resolve()) or dest.exists(): raise ValueError("Choose a new scratch directory outside repo")
if subprocess.check_output(["git","rev-parse","HEAD"],text=True).strip()!=sha:raise ValueError("Use the reviewed benchmark revision")
dest.mkdir(parents=True)
prepare(dest,sha)
prog=dest/"Grouping/Program.cs"
auth=dest/"src/OrcaCore.Provider.Abstractions/RelationalInstanceAuthority.cs"
docs=dest/"src/OrcaCore.Providers.SqlServer/Internal/SqlServerStateDocumentStore.cs"
meter=prog.with_name("ContinuationMeter.cs")
original={p:p.read_text(encoding="utf-8-sig") for p in [prog,auth,docs,meter]}
def once(s,x,y):
    assert s.count(x)==1,x
    return s.replace(x,y)
def run(log,*cmd):
    print(log,flush=True)
    with (dest/log).open("w") as f:
        return subprocess.run(["dotnet",*cmd],cwd=dest,stdout=f,stderr=subprocess.STDOUT).returncode
def pairs():
    folder=dest/"Pairs"
    folder.mkdir()
    (folder/"Pairs.csproj").write_bytes((dest/"Grouping/Grouping.csproj").read_bytes())
    (folder/"Program.cs").write_bytes(Path(__file__).with_name("Pairs.cs").read_bytes())
    pg=dest/"src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.cs"
    sql=docs.with_name("SqlServerWorkflowStore.Dag.cs")
    def with_pause(s,anchor,name):
        return once(s,anchor,'''if (AppDomain.CurrentDomain.GetData("barrier") is Func<string,System.Data.Common.DbConnection,Task> pause)
                    await pause("'''+name+'''",connection).ConfigureAwait(false);
                '''+anchor)
    for path,anchor in ((pg,"if (!authority.Allows(batch, electionTime))"),(sql,"admitted = row.Allows(batch, now);")):
        path.write_text(with_pause(path.read_text(encoding="utf-8-sig"),anchor,"append"),encoding="utf-8")
    failed=[]
    for mode in ["stock","key"]:
        c=original[auth]
        if mode=="key":
            c=once(c, '''$"if not exists (select 1 from {table} with (updlock,holdlock) where instance_id=@id) "''',
            '''$"declare @r int, @k nvarchar(255)=N'init:{table.Replace("'", "''")}:' + convert(nvarchar(36),@id); " +
                  "exec @r=sys.sp_getapplock @Resource=@k,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000; " +
                  "if @r<0 throw 51000,'Authority init fence unavailable',1; " +
                  $"if not exists (select 1 from {table} with (readcommittedlock) where instance_id=@id) "''')
        auth.write_text(with_pause(c,"var source = postgres ? table","ensure"),encoding="utf-8")
        if run(mode+".build","build","Pairs","-c","Release","-m:3"):raise ValueError(mode+" build")
        for provider in (["PostgreSql","SqlServer"] if mode=="stock" else ["SqlServer"]):
            log=mode+"-"+provider+".log"
            code=run(log,"Pairs/bin/Release/net10.0/OrcaCore.ProviderCertification.dll",provider)
            if code:failed.append(log)
            print(log,"exit",code,flush=True)
            for line in (dest/log).read_text(errors="replace").splitlines():
                if line.startswith(("PAIR","Unhandled exception.")):print(line[:220],flush=True)
    if failed:raise ValueError("Inspect "+", ".join(failed))

pairs()
