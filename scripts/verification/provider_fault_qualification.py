"""Execute the native provider-fault matrix; discovery alone never earns credit."""
from __future__ import annotations

import argparse
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import time
import xml.etree.ElementTree as ET

if not __debug__:
    raise RuntimeError("Optimized Python is forbidden for qualification")

ROOT = Path(__file__).resolve().parents[2]
NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
DOMAINS = ("workflow", "dag", "governance")
COUNTERS = {"total", "executed", "passed", "failed", "error", "timeout", "aborted", "inconclusive",
            "passedButRunAborted", "notRunnable", "notExecuted", "disconnected", "warning", "completed", "inProgress", "pending"}


def validate_positive_frames(before, after, domain, provider):
    def rows(frame, key): return [json.loads(r) for r in frame[key]]
    def selected(frame, key, field, value):
        found = [r for r in rows(frame, key) if r[field] == value]
        require(len(found) == 1, 'Positive selected identity missing/duplicate: ' + key)
        return found[0]
    sql = provider == 'SqlServer'
    if domain == 'workflow':
        key, id_field = ('doc:workflow:streams', 'instanceId') if sql else ('orcacore_stream_heads', 'instance_id')
        old_ids = {r[id_field] for r in rows(before, key)}
        new = [r for r in rows(after, key) if r[id_field] not in old_ids]
        require(len(new) == 1, 'Positive workflow creation missing')
        instance = new[0][id_field]
        require(len(new[0]['events']) == 3 if sql else new[0]['stream_version'] == 3, 'Positive workflow W/facts mismatch')
        checkpoint = selected(after, 'doc:workflow:checkpoints' if sql else 'orcacore_checkpoints', id_field, instance)
        require(checkpoint['streamVersion' if sql else 'stream_version'] == 3, 'Positive checkpoint W mismatch')
        expected_deltas = ({'doc:workflow:streams': 1, 'doc:workflow:checkpoints': 1, 'doc:workflow:inbox': 1,
                            'doc:workflow:inboxRouteRevisions': 1, 'doc:workflow:startIdempotency': 1, 'doc:workflow:outbox': 1,
                            'doc:workflow:projections': 1, 'doc:workflow:summaries': 1, 'doc:workflow:timers': 1} if sql else
                           {'orcacore_stream_heads': 1, 'orcacore_events': 3, 'orcacore_checkpoints': 1, 'orcacore_inbox': 1,
                            'orcacore_inbox_routes': 1, 'orcacore_start_idempotency': 1, 'orcacore_outbox': 1,
                            'orcacore_instance_projections': 1, 'orcacore_active_wait_projections': 1, 'orcacore_timers': 1})
        for component, delta in expected_deltas.items():
            require(len(after[component]) == len(before[component]) + delta, 'Positive workflow component delta: ' + component)
            require(set(before[component]) <= set(after[component]), 'Workflow canary modified: ' + component)
        for component in ['doc:workflow:inbox', 'doc:workflow:startIdempotency', 'doc:workflow:outbox', 'doc:workflow:summaries'] if sql else ['orcacore_inbox', 'orcacore_start_idempotency', 'orcacore_outbox', 'orcacore_instance_projections', 'orcacore_timers']:
            selected(after, component, id_field, instance)
    elif domain == 'dag':
        head = rows(after, 'dag_runs')
        require(len(head) == 1 and head[0]['version'] == 2, 'Positive DAG head mismatch')
        run = head[0]['run_id']
        old_head = selected(before, 'dag_runs', 'run_id', run)
        require(old_head['version'] == 1 and old_head['owner_fence'] == head[0]['owner_fence'] and
                old_head['lease_request_id'] == head[0]['lease_request_id'], 'Positive DAG original fence mismatch')
        for component in ['dag_run_events', 'dag_run_operations']:
            require(len(after[component]) == len(before[component]) + 1, 'Positive DAG component delta: ' + component)
            require(set(before[component]) <= set(after[component]), 'Prior DAG fact/receipt changed')
        operations = [r for r in rows(after, 'dag_run_operations') if r['result_version'] == 2 and r['run_id'] == run]
        require(len(operations) == 1, 'Positive DAG receipt missing')
        outbox = rows(after, 'doc:workflow:outbox' if sql else 'orcacore_outbox')
        notices = [r for r in outbox if (r['write']['dagRunOwner'] if sql else r['dag_run_owner']) == run and
                   (r['write']['dagRunSubscriptionId'] if sql else r['dag_run_subscription_id']) is not None]
        require(len(notices) == 1 and notices[0]['observerVersion' if sql else 'observer_version'] == 2, 'Positive addressed DAG notice missing')
        require(len(after['doc:workflow:outbox' if sql else 'orcacore_outbox']) == len(before['doc:workflow:outbox' if sql else 'orcacore_outbox']) + 2, 'Positive DAG outbox delta')
    else:
        key = 'doc:resource-governance:streams' if sql else 'orcacore_resource_governance_streams'
        field = 'partitionId' if sql else 'partition_id'
        old = selected(before, key, field, 'native-target')
        new = selected(after, key, field, 'native-target')
        require(old['version'] == 1 and new['version'] == 3, 'Positive governance G delta')
        if sql: old_records, new_records = old['records'], new['records']
        else:
            old_records = [r for r in rows(before, 'orcacore_resource_governance_records') if r['partition_id'] == 'native-target']
            new_records = [r for r in rows(after, 'orcacore_resource_governance_records') if r['partition_id'] == 'native-target']
        require(len(old_records) == 1 and len(new_records) == 3 and sorted(r['sequence'] for r in new_records) == [1, 2, 3], 'Positive governance history delta')


def validate_output(text, domain, provider):
    cuts = re.findall(rf"^domain={domain}; writer=([0-9]+); transaction=([0-9]+); controller=([0-9]+); before=([a-f0-9]{{64}})$", text, re.M)
    require(len(cuts) == 1, "Missing/duplicate native cut")
    writer, transaction, controller = (int(x) for x in cuts[0][:3])
    require(min(writer, transaction, controller) > 0 and writer != controller, "Invalid native session/transaction identity")
    frames, frame_hashes = {}, {}
    for label in ("FRAME_BEFORE", "FRAME_ABORT", "FRAME_RETRY") + (("FRAME_REPLAY",) if domain == "dag" else ()):
        found = [line[len(label) + 1:] for line in text.splitlines() if line.startswith(label + "=")]
        require(len(found) == 1, "Missing/duplicate cold frame: " + label)
        frame = json.loads(found[0])
        require(isinstance(frame, dict) and len(frame) >= 8, "Malformed/truncated cold frame")
        for key, rows in frame.items():
            scalar = key == 'doc:workflow:nextInboxAcceptanceSequence'
            require(isinstance(key, str) and isinstance(rows, list) and all(isinstance(r, str) and
                    ((type(json.loads(r)) is int and json.loads(r) >= 0) if scalar else isinstance(json.loads(r), dict)) for r in rows),
                    "Malformed component rows: " + str(key))
            if scalar: require(len(rows) == 1, 'Missing/duplicate scalar metadata')
        frames[label], frame_hashes[label] = frame, hashlib.sha256(found[0].encode()).hexdigest()
    require(frames['FRAME_BEFORE'] == frames['FRAME_ABORT'], "Independent sampled abort frame differs")
    require(frame_hashes['FRAME_BEFORE'] == cuts[0][3], "Cut hash does not bind the before frame")
    require(frames['FRAME_RETRY'] != frames['FRAME_BEFORE'], "Vacuous retry frame")
    if domain == 'dag':
        require(frames['FRAME_RETRY'] == frames['FRAME_REPLAY'], "DAG replay changed committed frame")
    require(set(frames['FRAME_BEFORE']) == set(frames['FRAME_RETRY']), "Component set drift")
    mandatory = ({'orcacore_events', 'orcacore_checkpoints', 'orcacore_instance_projections', 'orcacore_inbox', 'orcacore_outbox',
                  'orcacore_start_idempotency', 'orcacore_timers', 'orcacore_inbox_routes', 'orcacore_resource_governance_records'}
                 if provider == 'PostgreSql' else
                 {'orcacore_provider_state', 'doc:workflow:streams', 'doc:workflow:checkpoints', 'doc:workflow:summaries',
                  'doc:workflow:inbox', 'doc:workflow:outbox', 'doc:workflow:timers', 'doc:workflow:startIdempotency'})
    mandatory |= {'dag_runs', 'dag_run_events', 'dag_run_operations', 'dag_run_nodes', 'dag_run_lease_requests', 'dag_run_subscriptions'}
    require(mandatory <= set(frames['FRAME_RETRY']), "Required provider components omitted")
    try: validate_positive_frames(frames['FRAME_BEFORE'], frames['FRAME_RETRY'], domain, provider)
    except (KeyError, TypeError, ValueError) as error: raise RuntimeError('Malformed positive frame') from error
    native = re.findall(rf'^NATIVE_ABORT={provider}; exception=([^;]+); state=([^;]+); cause=([^;]+); rollbackComplete=true; sampledAbort=([a-f0-9]{{64}})$', text, re.M)
    require(len(native) == 1, 'Missing/duplicate native failure')
    exception, state, cause, sampled = native[0]
    allowed = {('Microsoft.Data.SqlClient.SqlException', '596/21', 'server-kill')} if provider == 'SqlServer' else {('Npgsql.PostgresException', '57P01', 'server-administrative-shutdown')}
    if provider == 'PostgreSql' and domain == 'workflow':
        allowed |= {('Npgsql.NpgsqlException', 'connection-loss', c) for c in ['System.IO.IOException', 'System.IO.EndOfStreamException', 'System.Net.Sockets.SocketException']}
    require((exception, state, cause) in allowed, "Wrong native failure discriminator")
    require(sampled == frame_hashes['FRAME_ABORT'], "Native failure does not bind sampled abort")
    components = ({'workflow': {'orcacore_instance_projections': 'ErrorSummary', 'orcacore_outbox': 'Payload'},
                   'dag': {'dag_run_operations': 'resultVersion'}, 'governance': {'orcacore_resource_governance_records': 'checksum'}}
                  if provider == 'PostgreSql' else
                  {'workflow': {'doc:workflow:summaries': 'ErrorSummary', 'doc:workflow:outbox': 'Payload'},
                   'dag': {'dag_run_operations': 'resultVersion'}, 'governance': {'doc:resource-governance:streams': 'checksum'}})[domain]
    controls = [line for line in text.splitlines() if line.startswith('COMMITTED_CONTROL=')]
    require(len(controls) == len(components), "Missing/duplicate committed controls")
    seen = set()
    for line in controls:
        match = re.fullmatch(r'COMMITTED_CONTROL=([^;]+); original=([a-f0-9]{64}); altered=([a-f0-9]{64}); named=Committed component changed: ([^;]+); positive=([^;]+); positiveMember=([^;]+)', line)
        require(match is not None, 'Malformed committed control')
        component, original, altered, named, failure, member = match.groups()
        require(component in components and component not in seen and named == component and member == components[component], 'Wrong/duplicate control identity')
        require(original == frame_hashes['FRAME_RETRY'] and altered != original and failure in {'TrueException', 'EqualException', 'XunitException'}, 'Wrong control assertion or frame binding')
        seen.add(component)
    retries = re.findall(r'^retry=([a-f0-9]{64}); tables=(.+)$', text, re.M)
    require(len(retries) == 1 and retries[0][0] == frame_hashes['FRAME_RETRY'], 'Missing/wrong retry observation')
    table_rows = [entry.rsplit(':', 1) for entry in retries[0][1].split(',')]
    require(len(table_rows) == len(frames['FRAME_RETRY']) and len({r[0] for r in table_rows}) == len(table_rows), 'Duplicate/missing table count')
    require({k: int(v) for k, v in table_rows} == {k: len(v) for k, v in frames['FRAME_RETRY'].items()}, 'Wrong component cardinalities')
    return controls


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def source_index():
    paths = subprocess.check_output(["git", "ls-files", "-co", "--exclude-standard", "-z"], cwd=ROOT).decode().split("\0")
    selected = []
    for name in sorted(set(paths) - {""}):
        path = ROOT / name
        require(path.is_file(), 'Deleted or inaccessible input in Git/working inventory: ' + name)
        selected.append({"path": name, "sha256": sha(path), "bytes": path.stat().st_size})
    require(len(selected) > 100, "Empty source inventory")
    return selected


def launch(argv, stem, output, commands, timeout=600):
    command = [str(x) for x in argv]
    started = datetime.datetime.now(datetime.timezone.utc).isoformat()
    with (output / (stem + ".stdout")).open("xb") as stdout, (output / (stem + ".stderr")).open("xb") as stderr:
        options = dict(cwd=ROOT, stdout=stdout, stderr=stderr)
        if os.name == 'nt': options['creationflags'] = subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP
        else: options['start_new_session'] = True
        child = subprocess.Popen(command, **options)
        tick = time.monotonic()
        timed_out = False
        primary, errors, code = None, [], None
        try:
            try: code = child.wait(timeout=timeout)
            except subprocess.TimeoutExpired: timed_out = True; raise
        except BaseException as error:
            primary = error
            raise
        finally:
            try:
                if child.poll() is None:
                    try:
                        if os.name == "nt":
                            killed = subprocess.run(["taskkill", "/PID", str(child.pid), "/T", "/F"], check=False,
                                                    stdout=stderr, stderr=stderr, timeout=30)
                            require(killed.returncode == 0, 'Process-tree termination failed')
                        else: os.killpg(child.pid, signal.SIGKILL)
                    except ProcessLookupError: pass
                    except Exception as error: errors.append(type(error).__name__ + ': ' + str(error))
            finally:
                if child.poll() is None:
                    try: child.kill()
                    except Exception as error: errors.append(type(error).__name__ + ': ' + str(error))
                try: code = child.wait(timeout=30)
                except Exception as error: errors.append(type(error).__name__ + ': ' + str(error))
                record = {"command": command, "pid": child.pid, "joined": child.poll() is not None,
                          "exit": code, "timedOut": timed_out, "startedAtUtc": started,
                          "elapsedSeconds": time.monotonic() - tick,
                          "stdoutSha256": sha(output / (stem + ".stdout")),
                          "stderrSha256": sha(output / (stem + ".stderr")), 'cleanupErrors': errors}
                commands.append(record)
                (output / "commands.json").write_bytes((json.dumps(commands, indent=2) + "\n").encode())
            if errors and primary is None: raise RuntimeError('Native cleanup failed: ' + str(errors))
    require(not timed_out and code == 0, "Native command failed: " + stem)
    return (output / (stem + ".stdout")).read_text(encoding="utf-8-sig")


def validate_results(trx_path, provider, prefix, expected, binary_dir, project_name):
    tree = ET.parse(trx_path)
    counters = tree.find(".//t:Counters", NS).attrib
    require(set(counters) == COUNTERS, "TRX counter schema differs")
    require(all(int(counters[key]) == (3 if key in {"total", "executed", "passed"} else 0) for key in COUNTERS),
            "Empty/skipped/failed/non-completed native selection")
    results = tree.findall(".//t:UnitTestResult", NS)
    require(len(results) == 3 and {r.attrib["testName"] for r in results} == expected, "TRX exact result set mismatch")
    rows = []
    definitions = {d.attrib['id']: d for d in tree.findall('.//t:UnitTest', NS)}
    require(len(definitions) == 3, 'TRX definitions mismatch')
    for result in results:
        require(result.attrib["outcome"] == "Passed", "Nonpassing row")
        definition = definitions[result.attrib['testId']]
        method = definition.find('t:TestMethod', NS)
        dll = (binary_dir / (project_name + '.dll')).as_posix().lower()
        require(definition.attrib['name'] == result.attrib['testName'] and
                definition.attrib['storage'].replace('\\', '/').lower() == dll and
                method.attrib['codeBase'].replace('\\', '/').lower() == dll and
                method.attrib['className'] == prefix.rsplit('.', 1)[0] and
                method.attrib['name'] == prefix.rsplit('.', 1)[1], 'TRX compiled owner binding mismatch')
        text = result.find("t:Output/t:StdOut", NS).text or ""
        domain = next(d for d in DOMAINS if f'domain: "{d}"' in result.attrib["testName"])
        controls = validate_output(text.replace('\r\n', '\n'), domain, provider)
        rows.append({"name": result.attrib["testName"], "outcome": "Passed", "domain": domain,
                     "outputSha256": hashlib.sha256(text.encode()).hexdigest(), "controls": controls})
    return counters, rows


def qualify(args):
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    before = source_index()
    (output / "source-inputs.json").write_bytes((json.dumps(before, indent=2) + "\n").encode())
    head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT).decode().strip()
    status = subprocess.check_output(['git', 'status', '--porcelain=v1', '-z', '--untracked-files=all'], cwd=ROOT)
    require(args.prepared or not status, 'Committed qualification requires a clean working tree; use --prepared for development evidence')
    require(not args.expected_head or args.expected_head == head, 'Expected source HEAD mismatch')
    project_name = f"OrcaCore.Providers.{args.provider}.Tests"
    project = f"tests/{project_name}/{project_name}.csproj"
    owner = f"tests/{project_name}/{args.provider}NativeFaultTests.cs"
    prefix = f"{project_name}.{args.provider}NativeFaultTests.NativeAbortAfterStaging_PreservesFullFrame_ThenRetries"
    expected = {prefix + f'(domain: "{domain}")' for domain in DOMAINS}
    commands = []
    launch([args.dotnet, "build", project, "-c", "Release", "-warnaserror"], "build", output, commands)
    compile_text = launch([args.dotnet, "msbuild", project, "-getItem:Compile", "-p:Configuration=Release"], "compile", output, commands)
    compile_items = json.loads(compile_text)["Items"]["Compile"]
    require(sum(Path(item["FullPath"]).resolve() == (ROOT / owner).resolve() for item in compile_items) == 1,
            "Selected owner is not compiled exactly once")
    shared_project = 'tests/OrcaCore.ProviderCertification/OrcaCore.ProviderCertification.csproj'
    shared_text = launch([args.dotnet, 'msbuild', shared_project, '-getItem:Compile', '-p:Configuration=Release'], 'shared-compile', output, commands)
    shared_items = json.loads(shared_text)['Items']['Compile']
    helpers = ['DagRunCertification.ProviderFault.cs', 'ProviderNativeFaultCertification.cs', 'ProviderNativeFaultCertification.Frames.cs']
    for helper in helpers:
        require(sum(Path(item['FullPath']).resolve() == (ROOT / 'tests/OrcaCore.ProviderCertification' / helper).resolve() for item in shared_items) == 1,
                'Shared helper is not compiled exactly once: ' + helper)
    binary_dir = ROOT / f'tests/{project_name}/bin/Release/net10.0'
    binaries = [{'path': p.relative_to(ROOT).as_posix(), 'sha256': sha(p)} for p in sorted(binary_dir.glob('*.dll'))]
    require(any(p['path'].endswith('/OrcaCore.ProviderCertification.dll') for p in binaries), 'Compiled shared helper DLL missing')
    listing = launch([args.dotnet, "test", project, "-c", "Release", "--no-build", "--list-tests"], "discovery", output, commands)
    discovered = [line.strip() for line in listing.splitlines() if line.strip().startswith(prefix)]
    require(len(discovered) == 3 and set(discovered) == expected, "P01 exact discovery set mismatch")
    launch([args.dotnet, "test", project, "-c", "Release", "--no-build", "--filter", "FullyQualifiedName~" + prefix,
            "--logger", "trx;LogFileName=results.trx", "--results-directory", output], "native", output, commands)
    counters, rows = validate_results(output / "results.trx", args.provider, prefix, expected, binary_dir, project_name)
    require(before == source_index(), "Source drift during qualification")
    require(status == subprocess.check_output(['git', 'status', '--porcelain=v1', '-z', '--untracked-files=all'], cwd=ROOT), 'Working-state drift')
    require(binaries == [{'path': p.relative_to(ROOT).as_posix(), 'sha256': sha(p)} for p in sorted(binary_dir.glob('*.dll'))], 'Compiled binary drift')
    require(head == subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT).decode().strip(), "HEAD drift")
    receipt = {"case": args.case, "provider": args.provider, "baseRevision": head,
               "sourceKind": 'prepared_working_tree' if args.prepared else 'clean_commit',
               "sourceClean": not bool(status), "sourceRevision": None if args.prepared else head,
               "gitStateSha256": hashlib.sha256(status).hexdigest(), "sourceScope": 'Full tracked and unignored working file bytes, stable before/after',
               "sourceInputsSha256": sha(output / "source-inputs.json"), "owner": owner,
               "sharedCompileOwners": helpers, "binaries": binaries,
               "compiledExactlyOnce": True, "counters": counters, "rows": rows,
               "commands": commands, "trxSha256": sha(output / "results.trx"),
               "claims": "Native definite abort and exact retry in three independent commit domains. No wire COMMIT-ack, cross-port atomicity or generic exactly-once claim."}
    (output / "qualification.json").write_bytes((json.dumps(receipt, indent=2) + "\n").encode())
    print(json.dumps({"case": args.case, "provider": args.provider, "rows": len(rows), "controls": sum(len(r['controls']) for r in rows), "status": "Passed"}))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--case", choices=["P01"], required=True)
    parser.add_argument("--provider", choices=["PostgreSql", "SqlServer"], required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument('--prepared', action='store_true', help='Attribute uncommitted development evidence to full prepared bytes, never base commit')
    parser.add_argument('--expected-head', help='Require the exact committed source revision')
    qualify(parser.parse_args())
