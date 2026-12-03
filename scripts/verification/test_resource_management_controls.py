"""R07 consolidated, exact-target source faults with two native passing flanks."""
if not __debug__:
    raise RuntimeError('Source controls require enabled assertions.')
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import argparse, difflib, hashlib, json, os, re, subprocess, xml.etree.ElementTree as ET
from prepare_resource_management_probes import build_probes, capture_tree
from test_resource_settlement_qualification import ROOT, NS, COUNTERS, assert_trx
from test_resource_management_qualification import check_inventory, RUNTIME_SHA

# Frozen after the combined implementation review; draft data is not qualification.
INVENTORY_SHA = '78940158007a1718babe66c6ece79e1f27353e548eae4ac9f251067de8a7c528'
QUALIFIER_SHA = 'dad9280e1e83c0d0cb0553ebc8e3b4328dbcfe289887e5cb342e4da52db4d006'


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def mutate(entry, source):
    for edit in entry['edits']:
        assert edit['before'] and source.count(edit['before']) == 1, (entry['id'], edit['before'])
        source = source.replace(edit['before'], edit['after'])
    return source


def run(entry, output, environment, *, negative=False):
    output.mkdir(parents=True, exist_ok=False)
    with (output / 'native.log').open('wb') as stream:
        code = subprocess.run(['dotnet', 'test', entry['project'], '-c', 'Release', '-warnaserror', '--filter', entry['filter'],
            '--logger', 'trx;LogFileName=native.trx', '--results-directory', str(output)], cwd=ROOT, env=environment,
            stdout=stream, stderr=subprocess.STDOUT, timeout=600).returncode
    (output / 'native.exit').write_text(str(code) + '\n', encoding='utf-8', newline='\n')
    if not negative:
        assert code == 0, (entry['id'], output)
        return assert_trx(output / 'native.trx', entry['names'])
    return validate_failure(entry, output / 'native.trx', code)


def validate_failure(entry, trx, code):
    assert code == 1, (entry['id'], code)
    doc = ET.parse(trx); rows = doc.findall('.//t:UnitTestResult', NS)
    assert len(rows) == len(entry['names']) == len({r.get('testName') for r in rows})
    assert {r.get('testName') for r in rows} == set(entry['names'])
    assert all(r.get('outcome') == 'Failed' for r in rows)
    summaries = doc.findall('.//t:ResultSummary', NS); assert len(summaries) == 1 and summaries[0].get('outcome') == 'Failed'
    counters = summaries[0].findall('t:Counters', NS); assert len(counters) == 1 and set(counters[0].attrib) == COUNTERS
    counts = {k: int(v) for k, v in counters[0].attrib.items()}
    assert all(v == (len(rows) if k in {'total', 'executed', 'failed'} else 0) for k, v in counts.items())
    for row in rows:
        message = row.findtext('t:Output/t:ErrorInfo/t:Message', '', NS)
        stack = row.findtext('t:Output/t:ErrorInfo/t:StackTrace', '', NS)
        assert entry['marker'] in message and entry['stackFrame'] in stack, (entry['id'], message, stack)
        if entry['id'].endswith('/RealConflictReportedCommitted'):
            facts = [json.loads(s) for s in row.findtext('t:Output/t:StdOut', '', NS).splitlines() if s.startswith('{')]
            outcomes = [p for p in facts if p.get('phase') == 'R07-native-retry-call-outcome']; assert len(outcomes) == 1
            observed = outcomes[0]; outcome = observed['outcome']; attempts = observed['attempts']; start = observed['initialVersion']
            assert observed['errorType'] is None and observed['Message'] is None and outcome is not None, '[R07.FalseAppliedAfterNativeConflict]'
            assert (outcome['OperationId'], outcome['Pool'], outcome['Capacity']) == ('victim', 'database', 2)
            assert len(attempts) == 1 and (attempts[0]['Expected'], attempts[0]['CompetingVersion'], attempts[0]['ActualConflict'], attempts[0]['CompetingOperation']) == (start, start + 1, start + 1, 'rival-0'), '[R07.FalseAppliedAfterNativeConflict]'
            assert re.fullmatch('[0-9a-f]{64}', attempts[0]['CompetingChecksum'])
        if '.OperationalSweep_FailurePacing(' in row.get('testName'):
            facts = [json.loads(s) for s in row.findtext('t:Output/t:StdOut', '', NS).splitlines() if s.startswith('{')]
            proof = next(p for p in facts if p.get('phase') == 'R07-hosted-pacing-result')
            assert proof['cleanupJoined'] is True
            assert not any(p['kind'] == 'cleanup-failure' for p in proof['observations'])
    return {'nativeExit': code, 'names': entry['names'], 'marker': entry['marker'], 'counters': counts, 'trxSha256': sha(trx)}


def execute(registry, output, builds):
    assert registry['schemaVersion'] == 1 and registry['case'] == 'R07' and not registry['unresolved']
    entries = registry['controls']; assert len(entries) == len({e['id'] for e in entries}) == 43
    output = Path(output); output.mkdir(parents=True, exist_ok=False)
    receipt = output / 'trusted-builds.json'; receipt.write_text(json.dumps(builds, indent=2) + '\n', encoding='utf-8', newline='\n')
    old = next(a['path'] for a in builds['historical']['resize']['assemblies'] if Path(a['path']).name == 'OrcaCore.Durable.Hosting.dll')
    environment = dict(os.environ, ORCA_R07_PROBES_BUILD_RECEIPT=str(receipt), ORCA_R07_OLD_RESIZE_HOSTING_PATH=old,
        ORCA_R07_OLD_PROTOCOL_WORKER=builds['probes']['OldProtocol']['path'])
    originals = {e['path']: (ROOT / e['path']).read_bytes() for e in entries}
    assert all(mutate(e, originals[e['path']].decode('utf-8')).encode('utf-8') != originals[e['path']] for e in entries)
    results = []; distinct = set()
    try:
        for index, entry in enumerate(entries):
            cell = output / (str(index + 1).zfill(2) + '-' + entry['id'].replace('/', '-')); cell.mkdir()
            env = dict(environment, ORCA_R07_OUTPUT=str(cell / 'worker-evidence'))
            source = originals[entry['path']]; changed = mutate(entry, source.decode('utf-8')).encode('utf-8')
            before = run(entry, cell / 'before', env)
            patch = ''.join(difflib.unified_diff(source.decode('utf-8').splitlines(True), changed.decode('utf-8').splitlines(True),
                fromfile='a/' + entry['path'], tofile='b/' + entry['path']))
            patch_path = cell / 'mutation.patch'; patch_path.write_text(patch, encoding='utf-8', newline='\n')
            try:
                (ROOT / entry['path']).write_bytes(changed)
                with (cell / 'reverse-check.log').open('wb') as stream:
                    reverse = subprocess.run(['git', 'apply', '--check', '--reverse', str(patch_path)], cwd=ROOT, stdout=stream, stderr=subprocess.STDOUT).returncode
                (cell / 'reverse-check.exit').write_text(str(reverse) + '\n', encoding='utf-8', newline='\n'); assert reverse == 0
                fault = run(entry, cell / 'fault', env, negative=True)
            finally:
                (ROOT / entry['path']).write_bytes(source)
            assert (ROOT / entry['path']).read_bytes() == source
            after = run(entry, cell / 'after', env)
            key = entry['path'], hashlib.sha256(changed).hexdigest(); distinct.add(key)
            results.append({'id': entry['id'], 'path': entry['path'], 'sourceSha256': hashlib.sha256(source).hexdigest(),
                'mutantSha256': key[1], 'restoredSha256': sha(ROOT / entry['path']), 'patchSha256': sha(patch_path),
                'reverseCheckExit': reverse, 'before': before, 'fault': fault, 'after': after})
            print(entry['id'], 'named native failure and two passing flanks', flush=True)
    finally:
        for path, source in originals.items():
            (ROOT / path).write_bytes(source)
    assert all((ROOT / p).read_bytes() == b for p, b in originals.items())
    result = {'status': 'executed-awaiting-source-closeout', 'controlExecutions': len(results), 'distinctSourceMutants': len(distinct), 'positiveFlankExecutions': len(results) * 2,
        'survived': 0, 'timeout': 0, 'compileErrorKillCredit': 0, 'skipped': 0, 'controls': results}
    (output / 'controls.json').write_text(json.dumps(result, indent=2) + '\n', encoding='utf-8', newline='\n')
    return result


def fresh_paths(output):
    output = Path(output).resolve()
    index = output.parent / (output.name + '-source-blobs.jsonl')
    builds = output.parent / (output.name + '-builds')
    assert all(not p.exists() and not p.is_symlink() for p in [output, index, builds]), '[R07.FreshControlPaths]'
    return output, index, builds


def main():
    parser = argparse.ArgumentParser(); parser.add_argument('--output', required=True); args = parser.parse_args()
    assert Path.cwd().resolve() == ROOT and not subprocess.check_output(['git', 'status', '--porcelain=v1', '-z'], cwd=ROOT)
    revision = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT)
    tree = subprocess.check_output(['git', 'rev-parse', 'HEAD^{tree}'], cwd=ROOT)
    path = ROOT / 'verification/tla/resource-coverage/R07-control-inventory.json'
    assert sha(path) == INVENTORY_SHA, '[R07.ReviewedControlInventory]'
    assert sha(ROOT / 'scripts/verification/test_resource_management_qualification.py') == QUALIFIER_SHA, '[R07.ReviewedInputValidator]'
    runtime_path = ROOT / 'verification/tla/resource-coverage/R07-runtime-inventory.json'
    assert sha(runtime_path) == RUNTIME_SHA, '[R07.ReviewedRuntimeInputs]'
    runtime = json.loads(runtime_path.read_text(encoding='utf-8')); inputs = check_inventory(runtime)
    registry = json.loads(path.read_text(encoding='utf-8'))
    assert {p['path'] for p in registry['controls']} <= {p['path'] for p in inputs}, '[R07.EveryMutationTargetPinned]'
    output, index, build_output = fresh_paths(args.output)
    index.parent.mkdir(parents=True, exist_ok=True)
    with index.open('x', encoding='utf-8'):
        pass
    closure = capture_tree('HEAD', index)
    builds = build_probes(build_output)
    result = execute(registry, Path(args.output).resolve(), builds)
    assert revision == subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT)
    assert tree == subprocess.check_output(['git', 'rev-parse', 'HEAD^{tree}'], cwd=ROOT)
    assert not subprocess.check_output(['git', 'status', '--porcelain=v1', '-z'], cwd=ROOT)
    result.update(status='passed', sourceRevision=revision.decode().strip(), sourceTree=tree.decode().strip(), sourceClosure=closure)
    (Path(args.output).resolve() / 'controls.json').write_text(json.dumps(result, indent=2) + '\n', encoding='utf-8', newline='\n')
    return result


if __name__ == '__main__':
    main()
