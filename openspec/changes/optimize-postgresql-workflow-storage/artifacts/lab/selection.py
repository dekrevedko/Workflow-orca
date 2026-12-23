"""Read-only selector screen. Run at repository root with Python 3.11+ and Docker."""
import hashlib
import json
import math
from pathlib import Path
import statistics
import subprocess
import time

IMAGE = "sha256:dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4"
MIGRATION = Path("src/OrcaCore.Providers.PostgreSql/Migrations/001_initial.sql")
ARTIFACTS = Path(__file__).resolve().parents[1]
SAMPLES = 32
CASES = [(1024, "hot"), (65536, "hot"), (65536, "flat"), (65536, "mixed")]
STORE = "00000000-0000-0000-0000-000000000001"
LIMITS = f"""
set lock_timeout='5s';
set statement_timeout='10s';
set transaction_timeout='10s';
"""
SETUP = LIMITS + f"""
update orcacore_execution_store set incarnation='{STORE}';
"""
# Tick 0 is the timing cell. At tick 1 a deferred retry and an entire leased stream return.
BINDINGS = f"""
    select a.instance_id from orcacore_instance_authority a
    where a.worker_execution = any($2)
      and a.worker_readers <@ to_jsonb(array['invoice/1']::text[])
      and (a.worker_partition is null or a.worker_partition = 'eu')
      and a.payload::jsonb @> jsonb_build_object('Instance',a.instance_id,'Store','{STORE}'::uuid)
"""
LIVE = """
    select 1 from orcacore_outbox active
    where active.instance_id = o.instance_id and active.kind='continue'
      and active.state='Claimed' and active.claimed_until > $1
"""
DUE = """
    o.kind='continue' and o.worker_writer_key is null
    and (o.state in ('Pending','Retryable') or
         (o.state='Claimed' and (o.claimed_until is null or o.claimed_until <= $1)))
    and (o.retry_not_before is null or o.retry_not_before <= $1)
    and (o.bound_destination is null or o.bound_destination='billing')
"""
ELIGIBLE = f"""
    select o.instance_id, o.worker_turn, o.outbox_record_id
    from orcacore_outbox o where {DUE}
      and (o.worker_instance_id is null or o.worker_instance_id=o.instance_id)
      and o.instance_id in ({BINDINGS}) and not exists ({LIVE})
"""
# Read the complete authority key set on every execution. A seek by tagged target
# alone misses legacy untagged heads, so include them explicitly before ranking.
LATERAL = f"""
    with capable as materialized (
        select instance_id from ({BINDINGS}) o where not exists ({LIVE})
    )
    select b.instance_id, x.worker_turn, x.outbox_record_id from capable b
    cross join lateral (
        select o.worker_turn, o.outbox_record_id from orcacore_outbox o
        where o.worker_instance_id=b.instance_id and o.instance_id=b.instance_id and {DUE}
        order by o.worker_turn, o.outbox_record_id limit 1
    ) x
    union all
    select o.instance_id,o.worker_turn,o.outbox_record_id
    from orcacore_outbox o join capable b on b.instance_id=o.instance_id
    where o.worker_instance_id is null and {DUE}
"""
QUERIES = {
    "stock": ELIGIBLE,
    "prefix": ELIGIBLE + " order by worker_turn, outbox_record_id limit 64",
    "seek": LATERAL,
}
PREPARE = "".join(f"""
    prepare {name}(timestamptz,text[]) as
    with available as materialized ({query}),
    heads as (
        select distinct on (instance_id) outbox_record_id,worker_turn from available
        order by instance_id,worker_turn,outbox_record_id
    )
    select outbox_record_id from heads order by worker_turn,outbox_record_id limit 8;
    """ for name, query in QUERIES.items())


def seed(size, skew):
    # Record numbers are encoded as UUIDs, with ties on every pair of worker turns.
    stream = {"flat": "n", "hot": f"case when n<={size//2} then 14 else 15+n%256 end",
              "mixed": f"case when n<={size//2} then 14 else n end"}[skew]
    return f"""
    truncate orcacore_instance_authority, orcacore_outbox;
    create temp table fixture as
      select n,lpad(to_hex(n),32,'0')::uuid rid,
             lpad(to_hex(case when n=9 then 8 when n<14 then n else {stream} end),32,'0')::uuid sid
      from generate_series(1,{size}) n;
    insert into orcacore_instance_authority(instance_id,payload)
      select sid,jsonb_build_object('Instance',sid,
         'Store',case when min(n)=10 then 'ffffffff-ffff-ffff-ffff-ffffffffffff'::uuid else '{STORE}'::uuid end,
         'Partition',case when min(n)=4 then 'us' else 'eu' end,
         'Activation',jsonb_build_object(
            'Execution',case when min(n)=2 then 'v2' else 'v1' end,
            'Readers',array[case when min(n)=3 then 'invoice/2' else 'invoice/1' end]))::text
      from fixture group by sid;
    insert into orcacore_outbox(outbox_record_id,instance_id,worker_instance_id,worker_turn,
              kind,payload,state,bound_destination,worker_writer_key,retry_not_before,claimed_until)
      select rid,sid,case when n=5 then 'ffffffff-ffff-ffff-ffff-ffffffffffff'::uuid when n%11<>0 then sid end,
         (n-1)/2,case when n=6 then 'status' else 'continue' end,''::bytea,
         case n when 1 then 'Retryable' when 8 then 'Claimed' else 'Pending' end,
         case when n=7 then 'shipping' else 'billing' end,
         case when n=13 then 'foreign' end,
         case when n=1 then to_timestamp(1) end,case when n=8 then to_timestamp(1) end
      from fixture order by n;
    drop table fixture;
    analyze orcacore_instance_authority;
    analyze orcacore_outbox;
    """


def oracle(size, skew, tick, version, limit=None):
    # Independent ascending (turn,id) walk. 8 and 9 share a stream with a live claim.
    heads = {}
    eligible = 0
    for n in range(1, size + 1):
        if n in (3, 4, 5, 6, 7, 10, 13) or (n in (1, 8, 9) and tick == 0):
            continue
        if version != ("v2" if n == 2 else "v1"):
            continue
        stream = 8 if n == 9 else n
        if n >= 14 and skew != "flat":
            if n <= size // 2:
                stream = 14
            elif skew == "hot":
                stream = 15 + n % 256
        heads.setdefault(stream, n)
        eligible += 1
        if len(heads) == 8 or eligible == limit:
            break
    return list(heads.values())


def plan(data):
    root = data["Plan"]
    result = {k: root.get(k, 0) for k in (
        "Shared Hit Blocks", "Shared Read Blocks", "Temp Read Blocks",
        "Temp Written Blocks", "WAL Bytes", "Actual Rows")}
    result.update({k: data[k] for k in ("Planning Time", "Execution Time")})
    result["JIT ms"] = data.get("JIT", {}).get("Timing", {}).get("Total")
    result["nodes"] = []

    def visit(node):
        result["nodes"].append([node["Node Type"], node.get("Index Name", node.get("Relation Name")),
                                node["Actual Rows"], node["Actual Loops"]])
        for child in node.get("Plans", []):
            visit(child)
    visit(root)
    return result


def compare(container, size, skew):
    # All calls in this fixture reuse one prepared statement of each shape. Vary
    # eligible cardinality without touching statistics or invalidating the plans.
    script = [LIMITS, seed(size, skew), PREPARE, r"\timing on"]
    expected = []
    controls = {}
    for tick, version in ((0, "none"), (0, "v2"), (1, "v1"), (0, "v1")):
        full = oracle(size, skew, tick, version)
        short = oracle(size, skew, tick, version, 64)
        # Schedule the branch using the independently predicted count. Verify every
        # prefix before accepting any timings, never combine rows from two snapshots.
        args = f"('1970-01-01 00:00:0{tick}Z',array['{version}'])"
        controls[f"{tick}/{version}"] = dict(full=full, prefix=short)
        rounds = SAMPLES + 3 if (tick, version) == (0, "v1") else 2
        names = list(QUERIES)
        for i in range(rounds):
            for arm in names[i % 3:] + names[:i % 3]:
                for name in ([arm, "stock"] if arm == "prefix" and len(short) < 8 else [arm]):
                    script.append(f"execute {name}{args};")
                    expected.append((arm, short if name == "prefix" else full, i - 3))
    script.append(r"\timing off")
    for name in QUERIES:
        script.append(f"explain (analyze,buffers,wal,format json) execute {name}{args};")
    script.append("select json_object_agg(name,array[generic_plans,custom_plans]) from pg_prepared_statements;")
    raw = psql(container, "\n".join(script))
    readings = {name: [0.0] * SAMPLES for name in QUERIES}
    lines = iter(raw.splitlines())
    for arm, ids, i in expected:
        actual = []
        for line in lines:
            if line.startswith("Time:"):
                if actual != ids:
                    raise ValueError((size, skew, arm, actual, ids))
                if i >= 0:
                    readings[arm][i] += float(line.split()[1])
                break
            actual.append(int(line.replace("-", ""), 16))
        else:
            raise RuntimeError("Missing psql output")
    remainder = "\n".join(lines)
    plans = {}
    for name in QUERIES:
        decoded, end = json.JSONDecoder().raw_decode(remainder)
        plans[name] = plan(decoded[0])
        remainder = remainder[end:].lstrip()
    timings = {}
    for arm, values in readings.items():
        timings[arm] = dict(median=round(statistics.median(values), 4),
                            p95=round(sorted(values)[math.ceil(SAMPLES * .95) - 1], 4),
                            ms=[round(value, 3) for value in values])
    return dict(size=size, skew=skew, controls=controls, executions=len(expected),
                preparedGenericCustom=json.loads(remainder), plans=plans, timings=timings)


def docker(*args, sql=None):
    return subprocess.run(["docker", *args], input=sql, text=True, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL if args[0] == "logs" else None,
                          check=True, timeout=240).stdout.strip()


def psql(container, sql):
    return docker("exec", "-i", container, "psql", "-U", "postgres", "-XqAt",
                  "-v", "ON_ERROR_STOP=1", sql=sql)


def main():
    data = dict(image=IMAGE, migration=hashlib.sha256(MIGRATION.read_bytes().replace(b"\r\n", b"\n")).hexdigest(),
                script=hashlib.sha256(Path(__file__).read_bytes().replace(b"\r\n", b"\n")).hexdigest(),
                results=[])
    cid = docker("run", "-d", "--rm", "--network=none", "-e", "POSTGRES_HOST_AUTH_METHOD=trust",
                 IMAGE, "-c", "shared_preload_libraries=pg_stat_statements")
    try:
        for _ in range(90):
            if "init process complete" in docker("logs", cid):
                break
            time.sleep(1)
        else:
            raise TimeoutError("Database startup")
        data["server"] = psql(cid, "show server_version;")
        psql(cid, MIGRATION.read_text(encoding="utf-8-sig") + "\n" + SETUP)
        for size, skew in CASES:
            result = compare(cid, size, skew)
            data["results"].append(result)
            print(size, skew, {k: (v["median"], v["p95"]) for k, v in result["timings"].items()}, flush=True)
        (ARTIFACTS / "selection.json").write_text(json.dumps(data, indent=2) + "\n", newline="\n")
    finally:
        docker("rm", "-f", cid)


if __name__ == "__main__":
    main()
