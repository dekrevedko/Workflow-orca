"""R05 clean-source provider, process and bounded-model qualification."""
if not __debug__:
    raise RuntimeError('Qualification requires enabled Python assertions.')
from pathlib import Path
import argparse
import hashlib
import json
import os
import re
import subprocess
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
NS = {'t': 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}
COUNTERS = {'total', 'executed', 'passed', 'failed', 'error', 'timeout', 'aborted',
            'inconclusive', 'passedButRunAborted', 'notRunnable', 'notExecuted',
            'disconnected', 'warning', 'completed', 'inProgress', 'pending'}
RUNTIME_SHA = '9124888dd3d7750739b594e72360fe03f385cd4d464ed02b6db2f4306272546d'
MODELS_SHA = '1ad93e647c8911ace1f90e09e55d441aed8592483135e1bc644f2b8e41be9bbd'
CONTROLS_SHA = 'eabf791ba2e58a6216aab07c0e3eefcfef6b41a84463f83263b9cf3368813a57'


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def git(*args):
    return subprocess.check_output(['git', *args], cwd=ROOT)


def native(args, log, timeout=900, env=None):
    with log.open('wb') as stream:
        code = subprocess.run(args, cwd=ROOT, stdout=stream, stderr=subprocess.STDOUT,
                              timeout=timeout, env=env).returncode
    log.with_suffix(log.suffix + '.exit').write_text(str(code) + '\n')
    assert code == 0, (args, code, str(log))
    return code


def assert_trx(path, names):
    doc = ET.parse(path)
    rows = doc.findall('.//t:UnitTestResult', NS)
    actual = [row.get('testName') for row in rows]
    assert len(actual) == len(set(actual)) == len(names) == len(set(names))
    assert set(actual) == set(names), (set(actual) - set(names), set(names) - set(actual))
    assert all(row.get('outcome') == 'Passed' for row in rows)
    summaries = doc.findall('.//t:ResultSummary', NS)
    assert len(summaries) == 1 and summaries[0].get('outcome') in {'Completed', 'Passed'}
    counter_rows = summaries[0].findall('t:Counters', NS)
    assert len(counter_rows) == 1
    counters = counter_rows[0].attrib
    assert set(counters) == COUNTERS
    counters = {key: int(value) for key, value in counters.items()}
    assert all(value == (len(names) if key in {'total', 'executed', 'passed'} else 0)
               for key, value in counters.items()), counters
    return {'passed': len(rows), 'counters': counters, 'trxSha256': sha(path)}


def assert_compile(project, required, excluded, output):
    native(['dotnet', 'msbuild', project, '-getItem:Compile', '-p:Configuration=Release'], output)
    items = json.loads(output.read_text(encoding='utf-8-sig'))['Items']['Compile']
    paths = {Path(item['FullPath']).resolve().relative_to(ROOT).as_posix() for item in items}
    assert set(required) <= paths, set(required) - paths
    assert not (set(excluded) & paths), set(excluded) & paths


def assert_process(proof_path, group, output):
    proof = json.loads(proof_path.read_text(encoding='utf-8'))
    directory = proof_path.parent
    assert type(proof['expired']) is bool and proof['killed'] is True and proof['externalTaskJoined'] is True
    assert proof['seedExitCode'] != 0 and proof['recoveryExitCode'] == 0
    pids = [proof[k] for k in ['seedPid', 'recoveredPid', 'externalActorPid']]
    assert all(type(pid) is int and pid > 0 for pid in pids) and len(set(pids)) == 3
    assert re.fullmatch(r'r05-[0-9a-f]{32}', proof['nonce']) and directory.name == proof['nonce']
    binary = (ROOT / group['project']).parent / 'bin/Release/net10.0'
    assert proof['EngineHash'] == sha(binary / 'OrcaCore.Engine.Durable.dll')
    assert proof['CertificationHash'] == sha(binary / 'OrcaCore.ProviderCertification.dll')
    marker_rows = []
    for name, pid in [('entered.json', pids[0]), ('boundary.json', pids[1]), ('recovered.json', pids[1])]:
        marker = json.loads((directory / name).read_text())
        assert marker['WorkerPid'] == pid and marker['Nonce'] == proof['nonce']
        assert marker['EngineHash'] == proof['EngineHash'] and marker['CertificationHash'] == proof['CertificationHash']
        marker_rows.append(marker)
    assert len({r['Instance'] for r in marker_rows}) == 1
    worker_type = f"OrcaCore.Providers.{group['id']}.Tests.{group['id']}ResourceSettlementProcessWorker"
    xml = ET.parse(directory / 'recover-xunit.xml')
    assemblies = xml.findall('.//assembly')
    assert len(assemblies) == 1
    for key in ['total', 'passed', 'failed', 'skipped', 'errors', 'not-run']:
        assert int(assemblies[0].get(key, '-1')) == (1 if key in {'total', 'passed'} else 0)
    tests = xml.findall('.//test')
    assert len(tests) == 1 and tests[0].get('result') == 'Pass'
    assert tests[0].get('type') == worker_type and tests[0].get('method') == 'DatabaseWorker'
    expected_phases = ['01-before-kill-job-running', '02-after-death-before-recovery',
        '03-live-recovery-entry-or-native-expired-failure', '04-recovered-worker-joined-before-external-stop',
        '05-confirmed-after-actual-job-join-and-rival-progress']
    snapshots = []
    for index, phase in enumerate(expected_phases):
        snapshot = json.loads((directory / (phase + '.json')).read_text())
        assert snapshot['phase'] == phase and snapshot['firstPid'] == pids[0]
        assert snapshot['HasExited'] is (index > 0) and snapshot['KillIssued'] is (index > 0)
        assert snapshot['job']['Phase'] == ('Returned' if index == 4 else 'Running')
        assert snapshot['job']['Effects'] == (0 if index == 0 else 1)
        envelope = json.loads(snapshot['workflow'])
        assert envelope['instanceId'] == marker_rows[0]['Instance']
        lease = [r for r in envelope['ownedObligations'] if r.get('protectionToken') == proof['physical'][0]['Token']]
        assert len(lease) == 1
        if index in {2, 3}:
            assert lease[0]['leasePhase'] == ('Quarantined' if proof['expired'] or index == 3 else 'AmbiguousHeld')
        if index == 4:
            assert lease[0]['leasePhase'] == 'Released' and lease[0]['acceptedConfirmationId'] == proof['nonce'] + '-joined'
        if index < 4:
            tickets = json.loads(snapshot['governance'])['State']['Tickets']
            assert {r['TicketId'] for r in tickets if r['InstanceId'] == marker_rows[0]['Instance']} == {
                r['TicketId'].replace('-', '') for r in proof['original']}
            assert not any(r['Kind'] == 'external-job-return' for r in snapshot['physical'])
        snapshots.append(snapshot)
    original = sorted(proof['original'], key=lambda r: r['PoolName'])
    promoted = sorted(proof['promoted'], key=lambda r: r['PoolName'])
    assert [(r['PoolName'], r['Count']) for r in original] == [('X', 1), ('Y', 2)]
    assert [(r['PoolName'], r['Count']) for r in promoted] == [('X', 1), ('Y', 2)]
    assert original[0]['ProviderGeneration'] != original[1]['ProviderGeneration']
    assert all(new['ProviderGeneration'] == old['ProviderGeneration'] + 1 and new['TicketId'] != old['TicketId']
               for old, new in zip(original, promoted))
    physical = proof['physical']
    assert all(r['Nonce'] == proof['nonce'] for r in physical)
    counts = {'physical-entry': 1 if proof['expired'] else 2, 'physical-return': 0 if proof['expired'] else 1,
              'external-job-entry': 1, 'external-effect-after-submitter-death': 1, 'external-job-return': 1,
              'rival-entry': 1, 'rival-effect': 1, 'rival-return': 1}
    for kind, count in counts.items():
        assert sum(r['Kind'] == kind for r in physical) == count, kind
    entries = [r for r in physical if r['Kind'] == 'physical-entry']
    assert entries[0]['Pid'] == pids[0] and entries[0]['Instance'] == marker_rows[0]['Instance']
    if not proof['expired']:
        recovered = entries[1]
        assert recovered['Pid'] == pids[1] and recovered['LeasePhase'] == 'AmbiguousHeld'
        assert all(recovered[key] == entries[0][key] for key in ['Instance', 'Token', 'Operation', 'Ordinal', 'Deadline'])
    required = ['seed-body-checkpoint.json', 'seed-body-envelope.json', 'seed-commits.jsonl', 'recover-commits.jsonl',
                'seed.stdout.log', 'seed.stderr.log', 'recover.stdout.log', 'recover.stderr.log', 'resume']
    assert all((directory / name).is_file() for name in required)
    artifacts = [{'path': p.relative_to(output).as_posix(), 'sha256': sha(p)}
                 for p in sorted(directory.rglob('*')) if p.is_file()]
    return {'provider': group['id'], 'expired': proof['expired'], 'nonce': proof['nonce'], 'pids': pids,
            'proofSha256': sha(proof_path), 'artifacts': artifacts}


def runtime(registry, output):
    groups = registry['groups']
    assert [group['id'] for group in groups] == ['InMemory', 'PostgreSql', 'SqlServer', 'Hosted']
    assert [len(group['names']) for group in groups] == [33, 21, 21, 20]
    results = []
    for group in groups:
        where = output / group['id']
        where.mkdir()
        native(['dotnet', 'build', group['project'], '-c', 'Release', '-warnaserror', '--nologo'], where / 'build.log')
        assert_compile(group['project'], group['compiledSources'], group['excludedSources'], where / 'compile.json')
        env = os.environ.copy()
        env['ORCA_R05_OUTPUT'] = str(where / 'process-evidence')
        args = ['dotnet', 'test', group['project'], '-c', 'Release', '--no-build', '--no-restore',
                '--filter', group['filter'], '--logger', 'trx;LogFileName=runtime.trx',
                '--results-directory', str(where)]
        if group['explicit']:
            args += ['--', 'xUnit.Explicit=on']
        native(args, where / 'runtime.log', timeout=1800, env=env)
        result = {'id': group['id'], **assert_trx(where / 'runtime.trx', group['names'])}
        if group['id'] in {'PostgreSql', 'SqlServer'}:
            proofs = list((where / 'process-evidence').rglob('verified.json'))
            assert len(proofs) == 2, proofs
            checked = [assert_process(p, group, output) for p in proofs]
            assert {p['expired'] for p in checked} == {False, True} and len({p['nonce'] for p in checked}) == 2
            result['processProofs'] = checked
        results.append(result)
    assert_compile(registry['exclusionProject'], [], registry['excludedSources'], output / 'excluded-compile.json')
    return results


def models(registry, output, revision, source_inputs):
    assert [(m['module'], m['count']) for m in registry['models']] == [('LeaseDispatch', 30), ('LateProtectedStep', 7)]
    # Validate the complete reviewed set before launching the first checker process.
    for model in registry['models']:
        directory = ROOT / model['directory']
        module = model['module']
        assert sha(directory / (module + '.tla')) == model['sourceSha256'], '[R05.ReviewedInputs] Model source changed'
        assert sha(directory / 'profiles.json') == model['profilesSha256'], '[R05.ReviewedInputs] Model manifest changed'
        cfgs = ''.join(p.name + ' ' + sha(p) + '\n' for p in sorted(directory.glob('*.cfg'), key=lambda p: p.name))
        assert hashlib.sha256(cfgs.encode()).hexdigest() == model['configClosureSha256'], '[R05.ConfigClosure] Reviewed config bytes changed'
        profiles = json.loads((directory / 'profiles.json').read_text(encoding='utf-8'))
        assert len(profiles) == model['count']
        assert len({p['name'] for p in profiles}) == len(profiles)
        if module == 'LeaseDispatch':
            kinds = [p['kind'] for p in profiles]
            assert {kind: kinds.count(kind) for kind in set(kinds)} == {'normal': 1, 'mutation': 12, 'witness': 17}
            for profile in profiles:
                config = (directory / profile['config']).read_text(encoding='utf-8')
                faults = re.findall(r'^\s*Fault\s*=\s*"([^"]+)"\s*$', config, re.M)
                goals = re.findall(r'^\s*Goal\s*=\s*"([^"]+)"\s*$', config, re.M)
                assert len(faults) == len(goals) == 1, '[R05.ProfileRole] Fault and Goal must be explicit'
                fault, goal = faults[0], goals[0]
                role = 'normal' if fault == goal == 'None' else 'mutation' if fault != 'None' and goal == 'None' else 'witness' if fault == 'None' and goal != 'None' else 'invalid'
                assert profile['kind'] == role, '[R05.ProfileRole] Experiment kind must match its actual Fault/Goal'
        if module == 'LateProtectedStep':
            assert re.search(r'^PROPERTIES AfterProofProgress EventualReuse\s*$', (directory / 'Progress.cfg').read_text(), re.M)
    results = []
    for model in registry['models']:
        directory = ROOT / model['directory']
        module = model['module']
        profiles = json.loads((directory / 'profiles.json').read_text(encoding='utf-8'))
        where = output / module
        native(['pwsh', '-NoProfile', '-File', 'scripts/verification/Invoke-TlaModelCheck.ps1',
                '-ModelDirectory', str(directory), '-ModuleName', module, '-OutputDirectory', str(where),
                '-TimeoutSeconds', '1800' if module == 'LeaseDispatch' else '600',
                '-HeapMb', '4096', '-CheckLivenessAtEnd'],
               output / (module + '.log'), timeout=2400)
        doc = json.loads((where / 'results.json').read_text(encoding='utf-8-sig'))
        assert doc['sourceRevision'] == revision
        assert doc['jarSha256'].lower() == '936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88'
        assert doc['tlcRelease'] == 'v1.7.4'
        rows = doc['results']
        assert len(rows) == len(profiles) and {r['profile'] for r in rows} == {p['name'] for p in profiles}
        assert len({r['profile'] for r in rows}) == len(rows)
        for profile in profiles:
            row = next(r for r in rows if r['profile'] == profile['name'])
            assert (row['kind'], row['expected']) == (profile['kind'], profile['expected'])
            run = where / profile['name']
            assert sha(run / (module + '.tla')) == model['sourceSha256']
            assert sha(run / profile['config']) == sha(directory / profile['config']) == row['configSha256'].lower()
            log = (run / 'tlc.log').read_text(encoding='utf-8-sig')
            if profile['kind'] == 'normal':
                assert row['exitCode'] == 0 and row['status'] == 'passed'
                assert 'Model checking completed. No error has been found.' in log
                assert re.search(r'\b0 states left on queue\b', row['stateCounts'])
                assert not row['violatedProperties'] and not row['temporalViolation']
                assert re.search(r'\b[1-9][\d,]* distinct states found', row['stateCounts'])
            elif profile['kind'] in {'mutation', 'witness'}:
                assert row['exitCode'] == 12 and row['status'] == 'expected-counterexample'
                assert row['violatedProperties'] == [profile['expected']] and not row['temporalViolation']
                assert 'The behavior up to this point is:' in log or 'The following behavior constitutes a counter-example:' in log
            else:
                assert (module, profile['name'], profile['expected']) == ('LateProtectedStep', 'NoExternalResolution', 'EventualReuse')
                cfg = (run / profile['config']).read_text()
                cfg = re.sub(r'\(\*.*?\*\)', '', cfg, flags=re.S)
                cfg = re.sub(r'(?m)\\\*.*$', '', cfg)
                assert re.findall(r'(?m)^PROPERT(?:Y|IES)\s+([^\n]+)', cfg) == ['EventualReuse']
                assert row['exitCode'] == 13 and row['status'] == 'expected-counterexample'
                assert row['temporalViolation'] is True and not row['violatedProperties']
                assert re.search(r'\b0 states left on queue\b', row['stateCounts'])
                assert 'Temporal properties were violated.' in log and re.search(r'State \d+: Stuttering|Back to state', log)
        captured = json.loads((where / 'source-manifest.json').read_text(encoding='utf-8-sig'))
        by_path = {r['path']: r['sha256'].lower() for r in captured}
        assert len(by_path) == len(captured)
        required = source_inputs + [{'path': p, 'sha256': sha(ROOT / p)} for p in [
            'scripts/verification/test_resource_settlement_qualification.py',
            'scripts/verification/test_resource_settlement_controls.py', '.github/workflows/resource-governance.yml']]
        for source in required:
            assert by_path.get(source['path']) == source['sha256'], source['path']
        results.append({'module': module, 'profiles': len(rows), 'resultsSha256': sha(where / 'results.json')})
    return results


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--lane', required=True, choices=['Models', 'Runtime'])
    parser.add_argument('--output', required=True)
    args = parser.parse_args()
    assert Path.cwd().resolve() == ROOT
    assert not git('status', '--porcelain=v1', '-z'), 'Clean committed target required'
    revision = git('rev-parse', 'HEAD').decode().strip()
    tree = git('rev-parse', 'HEAD^{tree}').decode().strip()
    runtime_path = ROOT / 'verification/tla/resource-coverage/R05-runtime-inventory.json'
    model_path = ROOT / 'verification/tla/resource-coverage/R05-model-inventory.json'
    assert sha(runtime_path) == RUNTIME_SHA and sha(model_path) == MODELS_SHA, '[R05.ReviewedInputs] Runtime/model inventory changed'
    assert sha(ROOT / 'scripts/verification/test_resource_settlement_controls.py') == CONTROLS_SHA, '[R05.ReviewedInputs] Source controls changed'
    registry = json.loads(runtime_path.read_text(encoding='utf-8'))
    model_registry = json.loads(model_path.read_text(encoding='utf-8'))
    assert registry['schemaVersion'] == model_registry['schemaVersion'] == 1
    assert registry['case'] == model_registry['case'] == 'R05'
    inputs = registry['sourceInputs'] + registry['bookkeepingInputs']
    assert len({s['path'] for s in inputs}) == len(inputs)
    for source in inputs:
        assert sha(ROOT / source['path']) == source['sha256'], source['path']
    output = Path(args.output).resolve()
    output.mkdir(parents=True, exist_ok=False)
    results = runtime(registry, output) if args.lane == 'Runtime' else models(model_registry, output, revision, inputs)
    assert not git('status', '--porcelain=v1', '-z')
    assert git('rev-parse', 'HEAD').decode().strip() == revision and git('rev-parse', 'HEAD^{tree}').decode().strip() == tree
    (output / 'qualification.json').write_text(json.dumps({'status': 'passed', 'sourceRevision': revision,
        'sourceTree': tree, 'lane': args.lane, 'runtimeInventorySha256': RUNTIME_SHA,
        'modelInventorySha256': MODELS_SHA, 'results': results}, indent=2) + '\n')


if __name__ == '__main__':
    main()
