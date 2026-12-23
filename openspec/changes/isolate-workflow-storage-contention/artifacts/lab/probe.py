"""Disposable experiment. Does a per-instance initialize fence or splitting storage domains remove SQL Server start contention? Testcontainers only.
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
args.add_argument("modes",nargs="+",help="one or more of stock:96 single:96 flow:96 key:96 split8:96 layout history pools")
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
def execute(item,idx):
    name,num=item.split(":")
    n=int(num)
    partitions=int(name[5:]) if name.startswith("split") else 1
    assert name in ("key","stock","flow","single") or name==f"split{partitions}"
    assert n%partitions==0 and 8%partitions==0
    title=f"{idx}-{name}-{num}"
    folder=dest/title
    folder.mkdir()
    c=original[auth]
    if name=="key":
        c=once(c, '''$"if not exists (select 1 from {table} with (updlock,holdlock) where instance_id=@id) "''',
        '''$"declare @r int, @k nvarchar(255)=N'init:{table.Replace("'", "''")}:' + convert(nvarchar(36),@id); " +
              "exec @r=sys.sp_getapplock @Resource=@k,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000; " +
              "if @r<0 throw 51000,'Authority init fence unavailable',1; " +
              $"if not exists (select 1 from {table} with (readcommittedlock) where instance_id=@id) "''')
    b=original[docs]
    b=once(b,"return await text.ReadToEndAsync(cancellationToken).ConfigureAwait(false);",
        """var value = await text.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (stateKey == WorkflowStateKey) AppDomain.CurrentDomain.GetData("measure")?.AsMeter("read", value.Length);
        return value;""")
    b=once(b,"// Selection still holds",'''if (stateKey == WorkflowStateKey) AppDomain.CurrentDomain.GetData("measure")?.AsMeter("save", payload.Length);
        // Selection still holds''')
    b+="""
internal static class Measure
{
    internal static void AsMeter(this object self, string label, int length) => ((Action<string,int>)self)(label,length);
}
"""
    s=original[prog]
    s=once(s,'for (var i = 2; i < args.Length; i++)',r'''int parts = '''+str(partitions)+r''';
long reads=0, saves=0, readChars=0, writeChars=0;
AppDomain.CurrentDomain.SetData("measure",(Action<string,int>)((label,n)=>{
    if (label=="read") { Interlocked.Increment(ref reads); Interlocked.Add(ref readChars,n); }
    else { Interlocked.Increment(ref saves); Interlocked.Add(ref writeChars,n); }
}));
void Show(string phase) => Console.WriteLine($"DOC {phase} {reads} {readChars} {saves} {writeChars}");
int ready=0, arrived=0, done=0;
var startGate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var runGate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var sw=new Stopwatch();
var seen=new ConcurrentDictionary<Guid,byte>();
starts/=parts;
try { await Task.WhenAll(Enumerable.Range(0,parts).Select(Shard)); }
finally { Show("end"); }
if(seen.Count!=parts*starts) throw new InvalidDataException("Cross-schema duplicate");
Console.WriteLine("VERIFIED " + seen.Count);
async Task Shard(int shard)
{
int i=2;''')
    s=once(s,'$"trial{i:D4}"','$"trial{shard:D4}"')
    s=once(s,"ContinuationExtraRecordLimit = disabled", "ContinuationWorkerConcurrency = 8 / parts,\n        ContinuationExtraRecordLimit = disabled")
    s=once(s,"    var elapsed = Stopwatch.StartNew();",'''    if (Interlocked.Increment(ref ready)==parts) { sw.Start(); startGate.SetResult(); }
    await startGate.Task.WaitAsync(token);
    var elapsed = Stopwatch.StartNew();''')
    s=once(s,'    try { await submissions.WaitAsync(token); }\n    finally { meter.Open(); }','''    try {
        await submissions.WaitAsync(token);
        if (Interlocked.Increment(ref arrived)==parts) {
            Console.WriteLine("STARTED " + sw.ElapsedMilliseconds); Show("starts"); runGate.SetResult();
        }
        await runGate.Task.WaitAsync(token);
    } catch { runGate.TrySetCanceled(); throw; }
    finally { meter.Open(); }''')
    s=once(s,'    elapsed.Stop();','''    elapsed.Stop();
    if (Interlocked.Increment(ref done)==parts) { Console.WriteLine("OUTPUTS " + sw.ElapsedMilliseconds); Show("outputs"); }''')
    s=once(s,'    if (!outputs.SequenceEqual(inputs)', '''    foreach(var id in ids) if (!seen.TryAdd(id,0)) throw new InvalidDataException("Duplicate instance");
    if (!outputs.SequenceEqual(inputs)''')
    s=once(s,"async Task<long?> CountSqlAsync", "}\nasync Task<long?> CountSqlAsync")
    observer=original[meter]
    if name=="flow":
        s=once(s,"    var submissions = Task.WhenAll", "    meter.Open();\n    var submissions = Task.WhenAll")
        # This assertion assumes that all streams are ready on the first read.
        observer=once(observer,"if (firstSlots == 0 || firstHeads != Math.Min(expected.Length, firstSlots))", "if (firstSlots == 0 || firstHeads > firstSlots)")
    for p,t in [(auth,c),(prog,s),(docs,b),(meter,observer)]:
        p.write_text(t,encoding="utf-8")
        (folder/p.name).write_text(t,encoding="utf-8")
    if run(title+".build","build","Grouping","-c","Release","--no-restore","-m:3"):raise ValueError(title+" build")
    code=run(title+".log","Grouping/bin/Release/net10.0/OrcaCore.ProviderCertification.dll","SqlServer",str(n),"disabled" if name=="single" else "grouped")
    print(title,"exit",code,flush=True)
    for line in (dest/(title+".log")).read_text(errors="replace").splitlines():
        if line.startswith(("DOC ","STARTED ","OUTPUTS ","VERIFIED ","Unhandled exception.")):print(line[:200],flush=True)
for idx,item in enumerate(a.modes):
    if item=="pools":
        pool=dest/"Pools"
        pool.mkdir()
        (pool/"Pools.csproj").write_bytes((dest/"Grouping/Grouping.csproj").read_bytes())
        (pool/"Program.cs").write_bytes(Path(__file__).with_name("Pools.cs").read_bytes())
        adapter=docs.with_name("SqlServerResourcePoolStore.cs")
        for path in [auth,docs]:path.write_text(original[path],encoding="utf-8")
        stock_adapter=adapter.read_bytes()
        for mode in ["stock","read"]:
            if mode=="read":
                txt=adapter.read_text(encoding="utf-8-sig")
                for method in ["GetPoolAsync","ListPoolsAsync","GetReleaseEvidenceAsync","GetConfirmationBindingAsync"]:
                    anchor="ExecuteAsync(engine => engine."+method
                    txt=once(txt,anchor,anchor.replace("ExecuteAsync","ReadAsync"))
                sig="    private Task<TResult> ExecuteAsync<TResult>("
                txt=once(txt,sig,"""    private Task<TResult> ReadAsync<TResult>(
        Func<SqlServerResourcePoolStateEngine, Task<TResult>> query, CancellationToken token) =>
        documents.ReadAsync(SqlServerStateDocumentStore.ResourcePoolStateKey, Restore, query, token);

"""+sig)
                adapter.write_text(txt,encoding="utf-8")
            if run("pool-"+mode+".build","build","Pools","-c","Release","-m:3") or run("pool-"+mode+".log","Pools/bin/Release/net10.0/OrcaCore.ProviderCertification.dll",mode):raise ValueError("pool "+mode)
        adapter.write_bytes(stock_adapter)
    elif item in ("layout","history"):
        layout=dest/"Layout"
        layout.mkdir(exist_ok=True)
        (layout/"Layout.csproj").write_bytes((dest/"Grouping/Grouping.csproj").read_bytes())
        (layout/"Program.cs").write_bytes(Path(__file__).with_name("Layout.cs").read_bytes())
        if run(item+".build","build","Layout","-c","Release","-m:3") or run(item+".log","Layout/bin/Release/net10.0/OrcaCore.ProviderCertification.dll",item): raise ValueError("layout")
    else:execute(item,idx)
