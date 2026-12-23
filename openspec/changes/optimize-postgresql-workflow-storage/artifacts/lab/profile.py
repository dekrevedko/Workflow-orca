"""Rebuild an isolated profile from a fixed source revision. Run from repository root."""
from pathlib import Path
import os,subprocess,sys,shutil,re
base=Path(__file__).resolve().parent
os.environ.update(DOTNET_PROCESSOR_COUNT="3",MSBUILDDISABLENODEREUSE="1",PYTHONDONTWRITEBYTECODE="1",TEMP=r"C:\codex_scratch\tmp",TMP=r"C:\codex_scratch\tmp",TMPDIR=r"C:\codex_scratch\tmp")
sys.path.insert(0,str(Path.cwd()/'openspec/changes/isolate-workflow-storage-contention/artifacts/lab'))
from candidate_storage import export,cmd,IMAGES,digest
revision=os.environ.get('STORAGE_BASELINE','80b9f231')
rev=cmd('git','rev-parse','--verify','--end-of-options',revision+'^{commit}')
dest=Path(sys.argv[1]).resolve()
provider=sys.argv[2]
variant=sys.argv[3] if len(sys.argv)>3 else "stock"
image,image_id=IMAGES[provider]
assert cmd("docker","image","inspect",image,"--format","{{.Id}}")=="sha256:"+image_id
os.environ["SIZE"]="12"
if dest.is_relative_to(Path.cwd().resolve()):raise ValueError("Choose an external output directory")
dest.mkdir()
(dest/"revision.txt").write_text(rev+"\n",newline="\n")
export(dest,rev,False)
lab=dest/'StorageLab'
prog=lab/'StorageLab.cs'
s=prog.read_text()
s=s[:s.index('string[] phases')] + """
var job=new Lab(pg,cs,"proto"+Guid.NewGuid().ToString("N")[..10],CancellationToken.None);
await job.Initialize();
await job.Profile(args.Skip(1).ToArray());
return 0;
""" + s[s.index('record Expected'):]
prog.write_text(s.replace('smoke = args[2] == "smoke"','smoke = args.Length>2 && args[2] == "smoke"'))
shutil.copyfile(base/'Measure.cs',lab/'Measure.cs')
i=prog.read_text().index('await using IDatabaseContainer')
j=prog.read_text().index('record Expected')
prog.write_text(prog.read_text()[:i]+'''if(args[1]=="peer")
{
    string peer=await Console.In.ReadLineAsync()??throw new Exception("No test DB");
    var client=new Lab(pg,peer,"protol"+Guid.NewGuid().ToString("N")[..10],CancellationToken.None);
    await client.Initialize();
    await client.Profile(args.Skip(2).ToArray());
    return 0;
}
'''+prog.read_text()[i:prog.read_text().index('var job=new Lab')]+'''
var modeList=args.Skip(1).ToArray();
foreach (var platform in new[]{"win","linux"})
{
  var folder=Path.GetFullPath(provider+"-"+platform);
  Directory.CreateDirectory(folder);
  if(platform.StartsWith("win"))
  {
    var job=new Lab(pg,cs,"protow"+Guid.NewGuid().ToString("N")[..10],CancellationToken.None);
    await job.Initialize();
    var cwd=Directory.GetCurrentDirectory();
    Directory.SetCurrentDirectory(folder);
    try{await job.Profile(modeList);}
    finally{Directory.SetCurrentDirectory(cwd);}
    continue;
  }
  var addr=pg?new NpgsqlConnectionStringBuilder(cs){Host="127.0.0.1",Port=5432}.ConnectionString
     :new SqlConnectionStringBuilder(cs){DataSource="127.0.0.1,1433"}.ConnectionString;
  var info=new System.Diagnostics.ProcessStartInfo("docker"){RedirectStandardInput=true,UseShellExecute=false};
  foreach(var item in new[]{"run","--rm","-i","--network","container:"+server.Id,"-v",AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)+":/app:ro","-v",folder+":/results","-w","/results","-e","DOTNET_PROCESSOR_COUNT=3","-e","SIZE="+Environment.GetEnvironmentVariable("SIZE"),"mcr.microsoft.com/dotnet/runtime:10.0","dotnet","/app/OrcaCore.ProviderCertification.dll",provider,"peer"}.Concat(modeList))info.ArgumentList.Add(item);
  using var ps=System.Diagnostics.Process.Start(info)!;
  await ps.StandardInput.WriteLineAsync(addr);
  ps.StandardInput.Close();await ps.WaitForExitAsync();
  if(ps.ExitCode!=0)throw new Exception("Peer trial failed");
}
return 0;

'''+prog.read_text()[j:])

prog.write_text(prog.read_text().replace(".AddWorkflow(flow)",".AddWorkflow(sample).AddWorkflow(flow)"))
shutil.copyfile(base/"Wire.cs",lab/"Wire.cs")
src=dest/'src'
if variant!="stock":
 candidate=Path(variant).resolve()
 print("candidate",digest(candidate),flush=True)
 subprocess.run(["git","apply","--ignore-space-change",str(candidate)],cwd=dest,check=True)
for folder in ('OrcaCore.Provider.Abstractions','OrcaCore.Providers.SqlServer','OrcaCore.Providers.PostgreSql'):
 for f in (src/folder).rglob('*.cs'):
  if 'Conversion' in f.parts:continue
  s=f.read_text(encoding='utf-8-sig')
  def patch(m):
   v,op,args=m.groups()
   return f'await global::StartProbe.Run({v}, () => {v}.{op}({args}),"{op}")'
  s2=re.sub(r'await (\w+)\.(Execute(?:NonQuery|Scalar|Reader)Async|CommitAsync|OpenAsync)\(([^()\n]*)\)',patch,s)
  if folder=='OrcaCore.Provider.Abstractions':
   s2=re.sub(r'\b(\w+)\.(ExecuteNonQuery|ExecuteScalar|ExecuteReader)\(\)',r'global::StartProbe.Sync(\1,()=>\1.\2(),"\2")',s2)
  if s!=s2:f.write_text(s2,encoding='utf-8')
shutil.copyfile(base/'StartProbe.cs',src/'OrcaCore.Provider.Abstractions/StartProbe.cs')
with (dest/'build.log').open('w') as f:
 subprocess.run(['dotnet','build','StorageLab','-c','Release','-m:3','--verbosity','quiet'],cwd=dest,stdout=f,stderr=subprocess.STDOUT,check=True)
if os.environ.get("PROFILE_BUILD_ONLY"):sys.exit(0)
with (dest/(provider+'.log')).open('w') as f:
 subprocess.run(['dotnet','StorageLab/bin/Release/net10.0/OrcaCore.ProviderCertification.dll',
                 provider,"small1","large1","large2","small2"],cwd=dest,stdout=f,stderr=subprocess.STDOUT,check=True)
