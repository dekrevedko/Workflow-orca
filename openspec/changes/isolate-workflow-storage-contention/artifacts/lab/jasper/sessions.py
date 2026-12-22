"""Run equivalent isolated event/document trials. Requires dotnet 10, Docker and a fresh scratch path."""
import json
from pathlib import Path
import subprocess
import sys
here = Path(__file__).resolve().parent
out = Path(sys.argv[1]).resolve()
if out.is_relative_to(here.parents[4]):
    raise ValueError("Choose a scratch path outside this checkout")
out.mkdir(parents=True,exist_ok=False)
for db,versions in [("Marten",["17"]),("Fisher",["local.db"]),("Polecat",["2022","2025"])]:
    project = out/db
    project.mkdir()
    (project/"Lab.csproj").write_text((here/(db+".csproj.in")).read_text("utf-8"),encoding="utf-8")
    fresh=(here/"Session.cs.in").read_text("utf-8")
    for key,value in json.loads((here/"settings.json").read_text("utf-8"))[db].items():
        fresh=fresh.replace("@"+key+"@",value)
    (project/"Program.cs").write_text(fresh,encoding="utf-8")
    subprocess.run(["dotnet","build","-c","Release"],cwd=project,check=True)
    for version in versions:
        target=out/(db+"-"+version+".log")
        with target.open('w') as log:
            result=subprocess.run(["dotnet","bin/Release/net10.0/Lab.dll",version],cwd=project,stdout=log,stderr=subprocess.STDOUT)
        lines=target.read_text(errors="replace").splitlines()
        for s in lines:
            if s.startswith(("ATOMIC ","BURST ","FILTER ","INDEX ","PLAN ","TUNED ","CALLER ","SECOND ","REJECT ","Unhandled exception.")):
                print(s)
        if result.returncode or sum(s.startswith("BURST ")for s in lines)!=3:
            raise RuntimeError(target)
