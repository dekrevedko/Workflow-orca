"""R07 exact current-source runtime and reused-model qualification."""
if not __debug__:
    raise RuntimeError('Qualification requires enabled assertions.')
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import argparse, hashlib, json, os, re, subprocess, xml.etree.ElementTree as ET
from prepare_resource_management_probes import build_probes, capture_tree, current_wire_roundtrips
from test_resource_management_evidence import verify_legacy, verify_latest_read_cut, verify_detached, verify_integrity, verify_retry_hosted, verify_admission_and_age
from test_resource_settlement_qualification import ROOT, NS, assert_trx, assert_compile

RUNTIME_SHA = '900799318abcfd1361d58a12e2fbd10656eeea07e1b5f4d622d2cb2b805af998'
MODEL_SHA = '9ac3e6ca8ee26cae1c70e2928d5f49703762e300fe43b2f7d326cf3bc81c1c79'
CONTROL_SHA = '305d45178e94f5ff1ef77a59e18b7410727fd26f53db65df4a58a88f0a38b272'


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def git(*args):
    return subprocess.check_output(['git', *args], cwd=ROOT)


def native(arguments, log, *, env=None, timeout=1200):
    with log.open('wb') as stream:
        code = subprocess.run(arguments, cwd=ROOT, stdout=stream, stderr=subprocess.STDOUT, env=env, timeout=timeout).returncode
    log.with_suffix(log.suffix + '.exit').write_text(str(code) + '\n', encoding='utf-8', newline='\n')
    assert code == 0, (arguments, code, log)


def check_inventory(registry):
    assert registry['schemaVersion'] == 1 and registry['case'] == 'R07' and registry['activeRows'] == 107
    groups = registry['groups']; assert [g['id'] for g in groups] == ['Hosting', 'InMemory', 'PostgreSql', 'SqlServer']
    assert [len(g['names']) for g in groups] == [24, 20, 35, 28]
    assert len({(g['project'], name) for g in groups for name in g['names']}) == 107
    assert sum(len(g['excluded']) for g in groups) == 3
    assert all(e['name'].endswith('.MeasureConcurrentResizeBurst') for g in groups for e in g['excluded'])
    inputs = registry['sourceInputs'] + registry['bookkeepingInputs']
    assert len(inputs) == len({p['path'] for p in inputs})
    for row in inputs:
        assert sha(ROOT / row['path']) == row['sha256'], row['path']
    return inputs


def discover(group, output):
    native(['dotnet', 'test', group['project'], '-c', 'Release', '-warnaserror', '--list-tests', '--filter', group['discoveryFilter']], output / 'discovery.log')
    names = [line.strip() for line in (output / 'discovery.log').read_text(encoding='utf-8-sig').splitlines() if line.startswith('    OrcaCore.')]
    expected = group['names'] + [p['name'] for p in group['excluded']]
    assert len(names) == len(set(names)) == len(expected) and set(names) == set(expected), '[R07.ExhaustiveCompiledDiscovery]'
    return {'discovered': len(names), 'active': len(group['names']), 'excluded': len(group['excluded']), 'sha256': sha(output / 'discovery.log')}


def stage_identities(trx, output, builds):
    doc = ET.parse(trx); facts = []
    for row in doc.findall('.//t:UnitTestResult', NS):
        if 'schedule: LegacyResizeReplay)' not in row.get('testName'): continue
        facts += [json.loads(line) for line in row.findtext('t:Output/t:StdOut', '', NS).splitlines() if line.startswith('{')]
    writers = [p for p in facts if p.get('phase') == 'R07-actual-old-resize-writer']; assert len(writers) == 9
    expected = {}
    for writer in writers:
        for identity in writer['sharedContracts'] + writer['isolatedAssemblies']:
            previous = expected.get(identity['Location']); assert previous is None or previous == identity
            expected[identity['Location']] = identity
    native(['dotnet', builds['probes']['CurrentProtocol']['path'], '--inspect', *sorted(expected)], output / 'loaded-pe-identities.json', timeout=60)
    # The evidence helpers use this explicit sidecar name too.
    (output / 'loaded-pe-identities.exit').write_text('0\n', encoding='utf-8', newline='\n')
    actual = json.loads((output / 'loaded-pe-identities.json').read_text(encoding='utf-8'))
    assert len(actual) == len(expected)
    for entry in actual:
        declared = expected[entry['path']]
        assert entry['sha256'] == declared['sha256'] == sha(Path(entry['path'])) and entry['mvid'] == declared['mvid']


def runtime(registry, output, builds):
    receipt = output / 'trusted-builds.json'; receipt.write_text(json.dumps(builds, indent=2) + '\n', encoding='utf-8', newline='\n')
    old = next(a['path'] for a in builds['historical']['resize']['assemblies'] if Path(a['path']).name == 'OrcaCore.Durable.Hosting.dll')
    results = []
    for group in registry['groups']:
        cell = output / group['id']; cell.mkdir()
        discovery = discover(group, cell)
        required = [p for p in registry['requiredCompileSources'] if p.startswith(str(Path(group['project']).parent).replace('\\', '/') + '/')]
        assert required or group['id'] == 'Hosting'
        assert_compile(group['project'], required, [], cell / 'compile.json')
        env = dict(os.environ, ORCA_R07_PROBES_BUILD_RECEIPT=str(receipt), ORCA_R07_OLD_RESIZE_HOSTING_PATH=old,
            ORCA_R07_OLD_PROTOCOL_WORKER=builds['probes']['OldProtocol']['path'], ORCA_R07_OUTPUT=str(cell / 'old-worker'))
        native(['dotnet', 'test', group['project'], '-c', 'Release', '--no-build', '--no-restore', '--filter', group['runtimeFilter'],
            '--logger', 'trx;LogFileName=native.trx', '--results-directory', str(cell)], cell / 'native.log', env=env)
        result = assert_trx(cell / 'native.trx', group['names'])
        if group['id'] != 'Hosting': stage_identities(cell / 'native.trx', cell, builds)
        results.append({'id': group['id'], 'discovery': discovery, **result})
        print(group['id'], result['passed'], 'exact native rows passed', flush=True)
    assert sum(p['passed'] for p in results) == 107
    legacy = verify_legacy(output, builds); verify_latest_read_cut(output); verify_detached(output); verify_integrity(output); verify_retry_hosted(output)
    verify_admission_and_age(output)
    assert_compile(registry['exclusionProject'], [], registry['excludedSources'], output / 'excluded-compile.json')
    old_directory = Path(next(p['ageWorker']['directory'] for p in legacy if p['provider'] == 'InMemory'))
    wires = current_wire_roundtrips(builds, old_directory, output / 'CurrentWire')
    assert len(wires) == 3
    return {'runtime': results, 'rows': 107, 'isolatedCurrentWireRegressions': wires}


def verify_model_capture(captured, full_index, required):
    rows = json.loads(captured.read_text(encoding='utf-8-sig')); by_path = {p['path']: p['sha256'].lower() for p in rows}
    assert len(rows) == len(by_path) and rows
    committed = {p['path']: p for p in (json.loads(line) for line in full_index.read_text(encoding='utf-8').splitlines())}
    assert set(required) <= set(by_path) <= set(committed), '[R07.ModelCorrespondenceCaptureClosure]'
    for path, digest in by_path.items():
        assert digest == committed[path]['sha256'] == sha(ROOT / path), path
    return {'capturedPaths': len(rows), 'requiredCorrespondencePaths': len(required), 'fullGitPaths': len(committed)}


def model_correspondence(registry, required, full_index):
    runtime_only = registry['runtimeOnlyInputs']; assert runtime_only == ['OrcaCore.slnx']
    dedicated = registry['moduleSpecificInputs']
    assert dedicated == {'.github/workflows/lease-confirmation-race.yml': ['LeaseConfirmationRace']}, '[R07.ReviewedModelInputRoles]'
    assert not set(runtime_only) & set(dedicated) and set(runtime_only) | set(dedicated) <= set(required)
    committed = {p['path']: p for p in (json.loads(line) for line in full_index.read_text(encoding='utf-8').splitlines())}
    for path in runtime_only + list(dedicated):
        assert sha(ROOT / path) == committed[path]['sha256'], path
    return {model['module']: [path for path in required if path not in runtime_only and
        (path not in dedicated or model['module'] in dedicated[path])] for model in registry['models']}


def models(registry, output, revision, required, full_index):
    assert registry['schemaVersion'] == 1 and registry['case'] == 'R07'
    assert [(m['module'], m['count']) for m in registry['models']] == [('ResourcePoolResize', 21), ('LeaseConfirmationRace', 15)]
    correspondence = model_correspondence(registry, required, full_index)
    # Authenticate every suite before any native TLC process is started.
    for model in registry['models']:
        folder = ROOT / model['directory']; module = model['module']
        assert sha(folder / (module + '.tla')) == model['sourceSha256'] and sha(folder / 'profiles.json') == model['profilesSha256']
        closure = ''.join(p.name + ' ' + sha(p) + '\n' for p in sorted(folder.glob('*.cfg'), key=lambda p: p.name))
        assert hashlib.sha256(closure.encode()).hexdigest() == model['configClosureSha256'], '[R07.ReviewedConfigClosure]'
        profiles = json.loads((folder / 'profiles.json').read_text(encoding='utf-8'))
        assert len(profiles) == model['count'] == len({p['name'] for p in profiles})
    results = []
    for model in registry['models']:
        folder = ROOT / model['directory']; module = model['module']
        assert sha(folder / (module + '.tla')) == model['sourceSha256'] and sha(folder / 'profiles.json') == model['profilesSha256']
        closure = ''.join(p.name + ' ' + sha(p) + '\n' for p in sorted(folder.glob('*.cfg'), key=lambda p: p.name))
        assert hashlib.sha256(closure.encode()).hexdigest() == model['configClosureSha256'], '[R07.ReviewedConfigClosure]'
        profiles = json.loads((folder / 'profiles.json').read_text(encoding='utf-8')); assert len(profiles) == model['count'] == len({p['name'] for p in profiles})
        where = output / module
        native(['pwsh', '-NoProfile', '-File', 'scripts/verification/Invoke-TlaModelCheck.ps1', '-ModelDirectory', str(folder),
            '-ModuleName', module, '-OutputDirectory', str(where), '-CheckLivenessAtEnd'], output / (module + '.log'))
        doc = json.loads((where / 'results.json').read_text(encoding='utf-8-sig')); rows = doc['results']
        assert doc['sourceRevision'] == revision and doc['jarSha256'].lower() == '936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88'
        assert doc['tlcRelease'] == 'v1.7.4' and len(rows) == len(profiles) == len({p['profile'] for p in rows})
        assert {p['profile'] for p in rows} == {p['name'] for p in profiles}
        for profile in profiles:
            row = next(p for p in rows if p['profile'] == profile['name']); cell = where / profile['name']
            assert (row['kind'], row['expected']) == (profile['kind'], profile['expected'])
            assert sha(cell / (module + '.tla')) == model['sourceSha256']
            assert sha(cell / profile['config']) == sha(folder / profile['config']) == row['configSha256'].lower()
            log = (cell / 'tlc.log').read_text(encoding='utf-8-sig')
            if profile['kind'] == 'normal':
                assert row['exitCode'] == 0 and row['status'] == 'passed' and not row['violatedProperties'] and not row['temporalViolation']
                assert 'Model checking completed. No error has been found.' in log and re.search(r'\b0 states left on queue\b', row['stateCounts'])
                assert re.search(r'\b[1-9][\d,]* distinct states found', row['stateCounts'])
            elif profile['kind'] in {'mutation', 'witness'}:
                assert row['exitCode'] == 12 and row['status'] == 'expected-counterexample' and row['violatedProperties'] == [profile['expected']] and not row['temporalViolation']
                assert 'The behavior up to this point is:' in log or 'The following behavior constitutes a counter-example:' in log
            else:
                assert (module, profile['name'], profile['expected']) in {('ResourcePoolResize', 'OldNeedsRelease', 'EventuallyDrained'), ('LeaseConfirmationRace', 'DisabledRecovery', 'GapCloses')}
                cfg = (cell / profile['config']).read_text(encoding='utf-8'); cfg = re.sub(r'\(\*.*?\*\)', '', cfg, flags=re.S); cfg = re.sub(r'(?m)\\\*.*$', '', cfg)
                assert re.findall(r'(?m)^PROPERT(?:Y|IES)\s+([^\n]+)', cfg) == [profile['expected']]
                assert not re.search(r'(?m)^INVARIANTS?\s+', cfg)
                assert row['exitCode'] == 13 and row['status'] == 'expected-counterexample' and row['temporalViolation'] is True and not row['violatedProperties']
                assert 'Temporal properties were violated.' in log and re.search(r'State \d+: Stuttering|Back to state', log) and re.search(r'\b0 states left on queue\b', row['stateCounts'])
        own = [str((folder / (module + '.tla')).relative_to(ROOT)).replace('\\', '/'), str((folder / 'profiles.json').relative_to(ROOT)).replace('\\', '/')]
        own += [str(p.relative_to(ROOT)).replace('\\', '/') for p in folder.glob('*.cfg')]
        capture = verify_model_capture(where / 'source-manifest.json', full_index, correspondence[module] + own)
        capture['runtimeOnlyInputs'] = registry['runtimeOnlyInputs']
        capture['moduleSpecificInputs'] = registry['moduleSpecificInputs']
        results.append({'module': module, 'profiles': len(rows), 'capture': capture, 'resultsSha256': sha(where / 'results.json')})
    return results


def main():
    parser = argparse.ArgumentParser(); parser.add_argument('--lane', required=True, choices=['Runtime', 'Models']); parser.add_argument('--output', required=True); args = parser.parse_args()
    assert Path.cwd().resolve() == ROOT and not git('status', '--porcelain=v1', '-z'), 'Clean committed source required.'
    revision, tree = git('rev-parse', 'HEAD').decode().strip(), git('rev-parse', 'HEAD^{tree}').decode().strip()
    base = ROOT / 'verification/tla/resource-coverage'; runtime_path = base / 'R07-runtime-inventory.json'; model_path = base / 'R07-model-inventory.json'
    assert sha(runtime_path) == RUNTIME_SHA and sha(model_path) == MODEL_SHA and sha(base / 'R07-control-inventory.json') == CONTROL_SHA, '[R07.ReviewedInputs]'
    registry = json.loads(runtime_path.read_text(encoding='utf-8')); model = json.loads(model_path.read_text(encoding='utf-8')); inputs = check_inventory(registry)
    output = Path(args.output).resolve(); output.mkdir(parents=True, exist_ok=False)
    index = output / 'current-source-blobs.jsonl'; closure = capture_tree('HEAD', index)
    metadata = {}
    if args.lane == 'Runtime':
        builds = build_probes(output / 'probe-builds'); result = runtime(registry, output, builds)
    else:
        required = [p['path'] for p in inputs] + ['scripts/verification/test_resource_management_qualification.py', 'scripts/verification/test_resource_management_controls.py',
            'verification/tla/resource-coverage/R07-runtime-inventory.json', 'verification/tla/resource-coverage/R07-model-inventory.json']
        result = models(model, output, revision, required, index)
        from test_resource_management_harness import model_capture_probes
        model_capture_probes(output, output / 'model-harness.json')
        metadata['modelInputRoleHarnessSha256'] = sha(output / 'model-harness.json')
    assert not git('status', '--porcelain=v1', '-z') and revision == git('rev-parse', 'HEAD').decode().strip() and tree == git('rev-parse', 'HEAD^{tree}').decode().strip()
    (output / 'qualification.json').write_text(json.dumps({'status': 'passed', 'sourceRevision': revision, 'sourceTree': tree,
        'lane': args.lane, 'sourceClosure': closure, 'results': result, **metadata}, indent=2) + '\n', encoding='utf-8', newline='\n')


if __name__ == '__main__':
    main()
