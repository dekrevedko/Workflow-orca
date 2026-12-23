"""AC-698. Run from repository root. Isolated SQL Server 2022 ranking diagnostic."""
import hashlib
import json
import math
import os
from pathlib import Path
import re
import statistics
import subprocess
import time
import uuid
import xml.etree.ElementTree as ET

IMAGE = "sha256:e07b9699a2b749969f19d86563ceeea22bd3a69f7f1db85a8d1ac4bdaf0c6f56"
ARTIFACTS = Path(__file__).resolve().parents[1]
SIZE = 32768
TRIALS = 18
ARMS = ("stock", "minimum", "prefix")
# Same projected candidate fields and ranking order as LoadWorkAsync. Only the
# negotiated worker continuation case is modeled. No extras or lease mutation.
RANK = """
;with ranked as (
    select *, row_number() over(partition by owner,continuation order by turn,sort_id) as slot
    from @candidates where missing=0
)
insert @heads select top (8) id,owner,continuation from ranked
where slot=1 order by turn,sort_id;
"""
# Resolve ties only among rows with the actual minimum turn. Independent minima
# over the two columns can name a combination which never existed.
MINIMUM = """
;with earliest as (
    select owner,min(turn) as turn from @candidates where missing=0 group by owner
), winners as (
    select top (8) c.owner,c.turn,min(c.sort_id) as sort_id
    from @candidates c join earliest e on e.owner=c.owner and e.turn=c.turn
    where c.missing=0 group by c.owner,c.turn order by c.turn,min(c.sort_id)
)
insert @heads select c.id,c.owner,c.continuation from @candidates c join winners w
    on w.owner=c.owner and w.turn=c.turn and w.sort_id=c.sort_id where c.missing=0;
"""
PREFIX = """
;with limited as (
    select top (64) * from @candidates where missing=0 order by turn,sort_id
), ranked as (
    select *, row_number() over(partition by owner,continuation order by turn,sort_id) as slot
    from limited
)
insert @heads select top (8) id,owner,continuation from ranked
where slot=1 order by turn,sort_id;
"""
# Five control cases, then three warmups and 18 samples with rotating arm order.
SETUP = """
set nocount on;
set lock_timeout 5000;
set transaction isolation level read committed;
select concat('ENV|',convert(varchar(64),serverproperty('ProductVersion')),'|',is_read_committed_snapshot_on)
from sys.databases where database_id=db_id();
;with numbers as (
    select top ({size}) row_number() over (order by (select null)) n
    from sys.all_objects a cross join sys.all_objects b
), streams as (
    select n,case when n in (83,84) then 82 when n=86 then 85 when n=98 then 97
                  when n<99 then n else {stream} end k
    from numbers
)
select n,convert(uniqueidentifier,convert(binary(16),k)) as owner,
       convert(uniqueidentifier,concat(right('00000000'+convert(varchar(8),90000000-n),8),
         '-0000-0000-0000-',right('000000000000'+convert(varchar(12),n),12))) as record_id,
       (n-1)/4 as turn,
       case when n=81 then 3 when n in (82,83) then 2 when n=96 then 1 else 0 end state,
       case when n=82 then 1 when n=83 then 2 end expiry,
       case when n=81 then 1 end due,
       case when n=85 then 1 else 0 end unseen,
       case when n=98 then null when n=87 then convert(uniqueidentifier,convert(binary(16),0))
            else convert(uniqueidentifier,convert(binary(16),k)) end target,
       case when n=88 then N'writer/2' end writer,
       case when n=89 then N'billing ' else N'billing' end destination,
       case when n<=80 then N'orders/2' when n=94 then null else N'orders/1' end activation,
       case when n=90 then N'invoice/2' else N'invoice/1' end reader_key,
       case when n=91 then 0 else 1 end current_store,
       case when n=92 then N'other' else N'primary' end partition_key,
       case when n=93 then N'status' else N'continue' end lane,
       case when n=95 then 0 else 1 end worker_role
into #fixture from streams;
go
"""
BODY = """
set nocount on;
declare @tick int={tick}, @empty bit={empty};
declare @candidates table(id bigint primary key,owner uniqueidentifier,digest binary(32),turn bigint,
        continuation bit,missing bit,tagged bit,sort_id char(36));
declare @heads table(id bigint primary key,owner uniqueidentifier,continuation bit,index ix_heads(owner));
-- Model a missing member and live siblings before filtering individual rows.
;with blocked as (
    select distinct owner from #fixture
    where lane=N'continue' and (unseen=1 or (state=2 and expiry>@tick))
)
insert @candidates
select n,f.owner,convert(binary(32),n),turn,1,case when activation is null then 1 else 0 end,
       case when target is null then 0 else 1 end,convert(char(36),record_id)
from #fixture f left join blocked b on b.owner=f.owner
where b.owner is null and state in (0,2,3) and lane=N'continue'
  and (due is null or due<=@tick) and (target is null or target=f.owner)
  and (writer is null or writer=N'writer/1')
  and destination=N'billing' and datalength(destination)=datalength(N'billing')
  and current_store=1 and (activation is null or (@empty=0 and activation=N'orders/1'
      and reader_key=N'invoice/1' and partition_key=N'primary' and worker_role=1));
declare @step int=0, @arm int, @pass int, @short int, @started datetime2(7), @us bigint;
declare @repairs int=(select count(distinct owner) from @candidates where missing=1);
declare @results table(step int, arm int, pass int, elapsed bigint, prefix_count int,
                       ids varchar(max), latest int, untagged int);
while @step < {iterations} begin
    set @pass=@step/3;
    set @arm=(@step+@pass)%3;
    set @short=-1;
    delete @heads;
    set @started=sysutcdatetime();
    if @arm=0 begin
        {rank}
    end
    else if @arm=1 begin
        {minimum}
    end
    else begin
        {prefix}
        set @short=@@rowcount;
        if @short<8 begin
            delete @heads;
            {rank}
        end
    end
    set @us=datediff_big(microsecond,@started,sysutcdatetime());
    insert @results
    select @step,@arm,@pass,@us,@short,
         isnull(string_agg(convert(varchar(max),c.id),',') within group(order by c.turn,c.sort_id),''),
         (select isnull(max(expiry),-1) from #fixture f join @heads h on h.owner=f.owner),
         isnull(sum(case when c.tagged=0 then 1 else 0 end),0)
    from @heads h join @candidates c on h.id=c.id;
    set @step+=1;
end;
select concat('OBS|',arm,'|',pass,'|',elapsed,'|',prefix_count,'|',ids,'|',latest,'|',untagged,'|',@repairs)
from @results order by step;
"""
EXPLAIN = """
delete @heads;
set statistics xml on;
{query}
set statistics xml off;
"""

CASES = {
    "hot": f"case when n<={SIZE//2} then 99 else 100+n%256 end",
    "dispersed": "n",
    "mixed": f"case when n<={SIZE//2} then 99 else n end",
}
# No supported activation, initial clock, first lease equality, both leases
# expired and finally clock reversal. The final tick 0 is also the timing cell.
CONTROLS = [(0, 1), (0, 0), (1, 0), (2, 0), (0, 0)]


def reference(shape, tick, empty):
    """Enumerate in independent total order. Every group of four has reversed ID order."""
    heads = {}
    admitted = 0
    short = 0
    if not empty:
        for n in sorted(range(81, SIZE + 1), key=lambda n: ((n - 1) // 4, -n)):
            if n == 81 and tick == 0 or 82 <= n <= 84 and tick < 2 or 85 <= n <= 96:
                continue
            owner = 82 if n in (83, 84) else 97 if n == 98 else n
            if n >= 99 and shape != "dispersed":
                if n <= SIZE // 2:
                    owner = 99
                elif shape == "hot":
                    owner = 100 + n % 256
            if len(heads) < 8:
                heads.setdefault(owner, n)
            admitted += 1
            if admitted == 64:
                short = len(heads)
            if admitted >= 64 and len(heads) == 8:
                break
    return dict(ids=list(heads.values()), prefixCount=short,
                latestExpiry=2 if 82 in heads else -1, untagged=int(98 in heads.values()), repairs=1)


def plans(output):
    """Separate EXPLAIN executions, outside the measured loops."""
    captures = re.findall(r"<ShowPlanXML\b.*?</ShowPlanXML>", output, flags=re.S)
    if len(captures) != 3:
        raise RuntimeError(f"Expected three actual plans, got {len(captures)}")
    result = {}
    for arm, raw in zip(ARMS, captures):
        root = ET.fromstring(raw.replace("\n", ""))
        query = root.find(".//{*}QueryPlan")
        timing = query.find("{*}QueryTimeStats")
        nodes = []
        for node in query.findall(".//{*}RelOp"):
            counters = node.findall("./{*}RunTimeInformation/{*}RunTimeCountersPerThread")
            work = [sum(int(t.get(k, 0)) for t in counters)
                    for k in ("ActualRows", "ActualExecutions", "ActualLogicalReads")]
            nodes.append([node.get("PhysicalOp"), *work])
        result[arm] = dict(planHash=root.find(".//{*}StmtSimple").get("QueryPlanHash"),
                           cpuMs=int(timing.get("CpuTime")), elapsedMs=int(timing.get("ElapsedTime")),
                           logicalReads=sum(n[3] for n in nodes), nodes=nodes,
                           spills=len(query.findall(".//{*}SpillToTempDb")))
    return result


def script(shape):
    sections = [SETUP.format(stream=CASES[shape], size=SIZE)]
    for index, (tick, empty) in enumerate(CONTROLS):
        timed = index == len(CONTROLS)-1
        sections.append(BODY.format(tick=tick, empty=empty, rank=RANK, minimum=MINIMUM, prefix=PREFIX,
                                    iterations=(TRIALS + 3) * 3 if timed else 3))
        if timed:
            sections.extend(EXPLAIN.format(query=q) for q in (RANK, MINIMUM, PREFIX))
        sections.append("go\n")
    return "\n".join(sections)


def analyze(shape, output):
    env = re.search(r"ENV\|([0-9.]+)\|([01])", output)
    timings = {arm: [] for arm in ARMS}
    expected = [reference(shape, tick, empty) for tick, empty in CONTROLS]
    lines = [line.strip() for line in output.splitlines() if line.startswith("OBS|")]
    if len(lines) != 3 * (len(CONTROLS) - 1 + TRIALS + 3):
        raise ValueError(f"Unexpected sample count {len(lines)}")
    for i, line in enumerate(lines):
        _, arm, lap, elapsed, prefix, ids, expiry, untagged, repairs = line.split("|")
        arm = ARMS[int(arm)]
        want = expected[min(i // 3, len(CONTROLS) - 1)].copy()
        if arm != "prefix":
            want["prefixCount"] = -1
        got = dict(ids=[int(n) for n in ids.split(",") if n], prefixCount=int(prefix),
                   latestExpiry=int(expiry), untagged=int(untagged), repairs=int(repairs))
        if got != want:
            raise ValueError((shape, i, arm, want, got))
        if int(lap) >= 3:
            timings[arm].append(int(elapsed))
    metrics = {}
    for arm, times in timings.items():
        if len(times) != TRIALS or min(times) <= 0:
            raise ValueError((arm, times))
        metrics[arm] = dict(samplesUs=times, medianUs=statistics.median(times),
                            p95Us=sorted(times)[math.ceil(TRIALS * .95) - 1])
    return dict(shape=shape, server=env[1], rcsi=bool(int(env[2])), controls=expected,
                verified=len(lines), timings=metrics, plans=plans(output))


def docker(*args, sql=None):
    result = subprocess.run(["docker", *args], input=sql, text=True,
                            capture_output=True, timeout=120)
    if result.returncode:
        raise RuntimeError((result.stdout[-1600:], result.stderr[-300:]))
    return result.stdout.strip()


def main():
    report = dict(image=IMAGE, referenceRevision="e5b6bb573325512fc9ef0d066fc0a5695854b8be", rows=SIZE,
                  script=hashlib.sha256(Path(__file__).read_bytes().replace(b"\r\n", b"\n")).hexdigest(),
                  results=[])
    os.environ["MSSQL_SA_PASSWORD"] = "Lab!9-" + uuid.uuid4().hex
    cid = docker("run", "--rm", "-d", "--network=none", "-e", "ACCEPT_EULA=Y",
                 "-e", "MSSQL_SA_PASSWORD", IMAGE)
    try:
        client = ("exec", "-i", cid, "sh", "-c",
                  'SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" /opt/mssql-tools18/bin/sqlcmd '
                  '-S tcp:127.0.0.1,1433 -U sa -C -b -t 10 -w 65535 -y 0')
        for _ in range(90):
            if "SQL Server is now ready for client connections" in docker("logs", cid):
                try:
                    docker(*client, sql="select 1;\ngo\n")
                    break
                except RuntimeError:
                    pass  # The startup log can precede completion of the initial database setup.
            time.sleep(1)
        else:
            raise TimeoutError("SQL Server startup")
        for shape in CASES:
            output = docker(*client, sql=script(shape))
            result = analyze(shape, output)
            report["results"].append(result)
            print(shape, {arm: (r["medianUs"], r["p95Us"]) for arm, r in result["timings"].items()}, flush=True)
        (ARTIFACTS / "selection.json").write_text(json.dumps(report, indent=2) + "\n", newline="\n")
    finally:
        docker("rm", "-f", cid)


if __name__ == "__main__":
    main()
