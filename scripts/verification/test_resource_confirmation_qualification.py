"""R06 exact clean-source confirmation and original-grant qualification."""
if not __debug__:
    raise RuntimeError('Qualification requires enabled assertions.')
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import argparse, hashlib, json, os, re, subprocess, xml.etree.ElementTree as ET
from test_resource_settlement_qualification import ROOT, NS, sha, git, native, assert_trx, assert_compile

RUNTIME_SHA = 'b11e80e13fa167470664af4e4c1edeaf20ef24aa551a88f371e7fe4a0a50501b'
MODEL_SHA = '15f68f59d1bcaa22adcefbe3b226a810012facf14ef2abdef02a603e8ced6967'
CONTROL_SHA = 'aa0fd19f3646c07427adf764a520316e7aeaa6aa45d6e27f1f17f6ffc144c093'


def process_proofs(directory, project, trx):
    controllers = sorted(directory.rglob('controller.json'))
    assert len(controllers) == 6
    expected = {(p, stale, live) for p in ['PostgreSql', 'SqlServer']
                for stale, live in [(True, False), (False, False), (True, True)]}
    found, proofs = set(), []
    binary = (ROOT / project).parent / 'bin/Release/net10.0'
    outer = ET.parse(trx).findall('.//t:UnitTestResult', NS)
    for path in controllers:
        row = json.loads(path.read_text()); cell = path.parent
        assert type(row['stale']) is bool and type(row['keepWinnerAlive']) is bool
        key = row['provider'], row['stale'], row['keepWinnerAlive']
        assert key in expected and key not in found and row['Passed'] is True
        found.add(key)
        assert row['ActualWinnerKill'] is (not row['keepWinnerAlive'])
        pids = [row[k] for k in ['ControllerPid', 'WinnerPid', 'ContenderPid', 'VerifierPid']]
        assert len(set(pids)) == 4 and all(type(p) is int and p > 0 for p in pids)
        for phase in ['winner', 'contender', 'verify'] + ([] if row['keepWinnerAlive'] else ['repair']):
            fact = json.loads((cell / (phase + '.process.json')).read_text())
            assert fact['phase'] == phase and fact['HasExited'] is True
            assert type(fact['Pid']) is int and fact['Pid'] > 0, '[R06.ProcessPid]'
            assert type(fact['NativeExit']) is int, '[R06.ProcessExit]'
            if phase in {'winner', 'contender', 'verify'}:
                assert fact['Pid'] == row[{'winner': 'WinnerPid', 'contender': 'ContenderPid', 'verify': 'VerifierPid'}[phase]]
            else:
                assert fact['Pid'] not in pids and json.loads((cell / 'legacy-repair.json').read_text())['WorkerPid'] == fact['Pid']
            assert fact['EngineSha256'] == sha(binary / 'OrcaCore.Engine.Durable.dll')
            assert fact['HostingTestsSha256'] == sha(binary / 'OrcaCore.Hosting.Tests.dll')
            assert Path(fact['AssemblyPath']).resolve() == (binary / 'OrcaCore.Hosting.Tests.dll').resolve(), '[R06.ProcessLaunch]'
            assert (cell / (phase + '.stdout.log')).is_file() and (cell / (phase + '.stderr.log')).is_file()
            killed = phase == 'winner' and not row['keepWinnerAlive']
            assert fact['Killed'] is killed
            assert (fact['NativeExit'] != 0) if killed else (fact['NativeExit'] == 0)
            if not killed:
                doc = ET.parse(cell / (phase + '.xml'))
                assembly = doc.findall('.//assembly'); tests = doc.findall('.//test')
                assert len(assembly) == len(tests) == 1
                assert Path(assembly[0].get('name', '')).resolve() == (binary / 'OrcaCore.Hosting.Tests.dll').resolve()
                assert tests[0].get('result') == 'Pass' and tests[0].get('method') == 'DatabaseWorker'
                assert tests[0].get('type') == 'OrcaCore.Hosting.Tests.LeaseConfirmationRaceTests', '[R06.WorkerIdentity]'
                assert tests[0].get('name') == 'OrcaCore.Hosting.Tests.LeaseConfirmationRaceTests.DatabaseWorker'
                for name in ['total', 'passed', 'failed', 'skipped', 'errors', 'not-run']:
                    assert int(assembly[0].get(name, '-1')) == (1 if name in {'total', 'passed'} else 0)
        for marker, pid in [('seed.json', row['WinnerPid']), ('committed.json', row['WinnerPid']),
                            ('contender.json', row['ContenderPid']), ('verified.json', row['VerifierPid'])]:
            value = json.loads((cell / marker).read_text())['WorkerPid']
            assert type(value) is int and value == pid
        seed = json.loads((cell / 'seed.json').read_text()); committed = json.loads((cell / 'committed.json').read_text())
        contender = json.loads((cell / 'contender.json').read_text()); verified = json.loads((cell / 'verified.json').read_text())
        assert committed['Version'] == seed['GovernanceVersion'] + 1 and contender['Status'] == 'AlreadyConfirmed'
        assert contender['OwnerJournal'][:len(seed['OwnerJournal'])] == seed['OwnerJournal']
        assert len(contender['OwnerJournal']) == len(seed['OwnerJournal']) + 1
        assert verified['Agreement'] is True and verified['Outcome'] == 'Canonical agreement'
        assert verified['ProviderConfirmationId'] == verified['WorkflowConfirmationId'] == verified['DiagnosticConfirmationId'] == 'confirmation-a'
        assert verified['ConfirmationGovernanceVersion'] == committed['Version'] and verified['WorkflowVersion'] == len(contender['OwnerJournal'])
        assert verified['PromotedTicket'] == committed['PromotedTicket'] and verified['OwnerToken'] == seed['OwnerToken']
        assert verified['GrantCount'] == 1 and verified['ProviderGeneration'] == 2
        if row['stale']:
            assert (cell / 'prepared.json').is_file(), '[R06.PreparedMarker]'
            prepared = json.loads((cell / 'prepared.json').read_text())
            assert prepared['WorkerPid'] == row['ContenderPid'] and prepared['expected'] == seed['GovernanceVersion'], '[R06.PreparedVersion]'
        if row['keepWinnerAlive']:
            assert (cell / 'winner-returned.json').is_file(), '[R06.WinnerReturnMarker]'
            returned = json.loads((cell / 'winner-returned.json').read_text())
            assert returned['WorkerPid'] == row['WinnerPid'] and returned['Status'] == 'Released'
        expected_name = ('OrcaCore.Hosting.Tests.LeaseConfirmationRaceTests.' + row['provider'] +
            'ProcessRestart(stale: ' + str(row['stale']) + ', keepWinnerAlive: ' + str(row['keepWinnerAlive']) + ')')
        result = [r for r in outer if r.get('testName') == expected_name]; assert len(result) == 1
        retained = [line.strip().removeprefix('R06 retained process evidence: ') for line in
            result[0].findtext('t:Output/t:StdOut', '', NS).splitlines() if line.strip().startswith('R06 retained process evidence: ')]
        assert len(retained) == 1 and Path(retained[0]).resolve() == cell.resolve(), '[R06.ControllerDirectory]'
        proofs.append({'schedule': key, 'controllerSha256': sha(path), 'files': [
            {'path': p.relative_to(directory).as_posix(), 'sha256': sha(p)} for p in sorted(cell.iterdir()) if p.is_file()]})
    assert found == expected
    return proofs


def runtime(registry, output):
    results = []
    assert [len(group['names']) for group in registry['groups']] == [10, 10, 10, 6]
    for group in registry['groups']:
        where = output / group['id']; where.mkdir()
        assert_compile(group['project'], group['compiledSources'], group['excludedSources'], where / 'compile.json')
        env = os.environ.copy(); env['ORCA_R06_PROCESS_OUTPUT'] = str(where / 'process-evidence')
        args = ['dotnet', 'test', group['project'], '-c', 'Release', '-warnaserror', '--filter', group['filter'],
                '--logger', 'trx;LogFileName=runtime.trx', '--results-directory', str(where)]
        if group['explicit']: args += ['--', 'xUnit.Explicit=on']
        native(args, where / 'native.log', timeout=1200, env=env)
        result = {'id': group['id'], **assert_trx(where / 'runtime.trx', group['names'])}
        if group['id'] == 'Processes': result['proofs'] = process_proofs(where / 'process-evidence', group['project'], where / 'runtime.trx')
        else:
            rows = ET.parse(where / 'runtime.trx').findall('.//t:UnitTestResult', NS)
            variants = []
            for row in rows:
                facts = []
                for line in row.findtext('t:Output/t:StdOut', '', NS).splitlines():
                    if line.lstrip().startswith('{'):
                        try: facts.append(json.loads(line))
                        except json.JSONDecodeError: pass
                if 'schedule: WrongStableTicket)' in row.get('testName'):
                    names = [f['name'] for f in facts if f.get('phase') == 'R06-malformed-variant-rejected']
                    assert len(names) == len(set(names)) == 14
                    assert set(names) == set(registry['malformedVariants']); variants = names
                if 'schedule: PartialConfirmerRace)' in row.get('testName'):
                    race = [f for f in facts if f.get('phase') == 'R06-native-G-and-W-conflicts']
                    assert len(race) == 1 and race[0]['gConflicts'] == race[0]['wConflicts'] == 1
                    assert race[0]['expectedA'] == race[0]['expectedB'] == race[0]['winnerG'] - 1
                    assert race[0]['expectedW'][0] == race[0]['sentinelW'] - 1
                    assert race[0]['expectedW'][-1] == race[0]['sentinelW'] and race[0]['checkpointSentinel'] == 314159
                    assert race[0]['nativeWConflict'] == ("Append expected version '" + str(race[0]['expectedW'][0]) +
                        "' but actual stream version is '" + str(race[0]['sentinelW']) + "'.")
                    assert all(type(race[0][key]) is str and race[0][key] for key in ['sentinel', 'winnerId', 'loserId'])
                    assert len({race[0][key] for key in ['sentinel', 'winnerId', 'loserId']}) == 3
                if 'schedule: ParentAdvancesDuringConfirmation)' in row.get('testName'):
                    progress = [f for f in facts if f.get('phase') == 'R06-parent-advanced-during-confirmation']
                    assert len(progress) == 1 and progress[0]['after'] > progress[0]['before']
                if 'schedule: NoIndependentAuthority)' in row.get('testName'):
                    observations = [f for f in facts if f.get('phase') == 'R06-no-authority-variant']
                    assert len(observations) == 4 and {f['variant'] for f in observations} == {'Missing', 'Ambiguous', 'MalformedCompeting', 'OnlyAfterObservedW'}
                    proof = [f for f in facts if f.get('phase') == 'R06-isolated-generation-proof-data']; assert len(proof) == 1
                    proof = proof[0]
                    assert type(proof['proofGeneration']) is int and proof['proofGeneration'] == 1 and proof['rejectedOlderGroup'] is True
                    assert proof['nativeW'] == proof['olderOnlyW'] and proof['currentOnlyW'] == proof['olderOnlyW'] + 1
                    original = observations[0]['nativeAcquisition']['Tickets']; resolved = proof['resolved']
                    assert len(original) == len(resolved) == 2 and {t['PoolName'] for t in resolved} == {'X', 'Y'}
                    assert len({t['TicketId'] for t in resolved}) == 2 and not ({t['TicketId'] for t in resolved} & {t['TicketId'] for t in original})
                    for ticket in resolved:
                        prior = next(t for t in original if t['PoolName'] == ticket['PoolName'])
                        assert ticket['ProviderGeneration'] == prior['ProviderGeneration'] + 1
                        assert {k: v for k, v in ticket.items() if k not in {'TicketId', 'ProviderGeneration'}} == {
                            k: v for k, v in prior.items() if k not in {'TicketId', 'ProviderGeneration'}}
            assert len(variants) == 14
            result['malformedVariants'] = variants
        results.append(result)
    assert_compile(registry['exclusionProject'], [], registry['excludedSources'], output / 'excluded-compile.json')
    return results


def models(registry, output, revision, required):
    model = registry['model']; directory = ROOT / model['directory']; module = 'LeaseConfirmationRace'
    assert sha(directory / (module + '.tla')) == model['sourceSha256']
    assert sha(directory / 'profiles.json') == model['profilesSha256']
    closure = ''.join(p.name + ' ' + sha(p) + '\n' for p in sorted(directory.glob('*.cfg'), key=lambda p: p.name))
    assert hashlib.sha256(closure.encode()).hexdigest() == model['configClosureSha256'], '[R06.ConfigClosure]'
    profiles = json.loads((directory / 'profiles.json').read_text()); kinds = [p['kind'] for p in profiles]
    assert {k: kinds.count(k) for k in set(kinds)} == {'normal': 2, 'witness': 10, 'mutation': 2, 'assumption': 1}
    assert (directory / 'DisabledRecovery.cfg').read_text().splitlines()[-1] == 'PROPERTY GapCloses'
    where = output / module
    native(['pwsh', '-NoProfile', '-File', 'scripts/verification/Invoke-TlaModelCheck.ps1', '-ModelDirectory', str(directory),
            '-ModuleName', module, '-OutputDirectory', str(where), '-CheckLivenessAtEnd'], output / 'models.log', timeout=1200)
    result = json.loads((where / 'results.json').read_text(encoding='utf-8-sig')); rows = result['results']
    assert result['sourceRevision'] == revision and result['jarSha256'].lower() == '936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88'
    assert result['tlcRelease'] == 'v1.7.4'
    assert len(rows) == len({r['profile'] for r in rows}) == len(profiles) == 15
    assert {r['profile'] for r in rows} == {p['name'] for p in profiles}
    for profile in profiles:
        row = next(r for r in rows if r['profile'] == profile['name']); run = where / profile['name']
        assert (row['kind'], row['expected']) == (profile['kind'], profile['expected'])
        assert sha(run / (module + '.tla')) == model['sourceSha256']
        assert sha(run / profile['config']) == sha(directory / profile['config']) == row['configSha256'].lower()
        log = (run / 'tlc.log').read_text(encoding='utf-8-sig')
        if profile['kind'] == 'normal':
            assert row['exitCode'] == 0 and row['status'] == 'passed' and not row['violatedProperties'] and not row['temporalViolation']
            assert 'Model checking completed. No error has been found.' in log
            assert re.search(r'\b0 states left on queue\b', row['stateCounts']) and re.search(r'\b[1-9][\d,]* distinct states found', row['stateCounts'])
        elif profile['kind'] in {'mutation', 'witness'}:
            assert row['exitCode'] == 12 and row['status'] == 'expected-counterexample'
            assert row['violatedProperties'] == [profile['expected']] and not row['temporalViolation']
            assert 'The behavior up to this point is:' in log or 'The following behavior constitutes a counter-example:' in log
        else:
            assert profile['name'] == 'DisabledRecovery' and profile['expected'] == 'GapCloses'
            assert row['exitCode'] == 13 and row['status'] == 'expected-counterexample' and row['temporalViolation'] and not row['violatedProperties']
            assert re.search(r'\b0 states left on queue\b', row['stateCounts']) and re.search(r'State \d+: Stuttering|Back to state', log)
    captured = json.loads((where / 'source-manifest.json').read_text(encoding='utf-8-sig'))
    by_path = {r['path']: r['sha256'].lower() for r in captured}; assert len(by_path) == len(captured)
    required = required + [{'path': p, 'sha256': sha(ROOT / p)} for p in [
        'scripts/verification/test_resource_confirmation_qualification.py',
        'scripts/verification/test_resource_confirmation_controls.py',
        'verification/tla/resource-coverage/R06-runtime-inventory.json',
        'verification/tla/resource-coverage/R06-model-inventory.json']]
    for entry in required: assert by_path.get(entry['path']) == entry['sha256'], entry['path']
    # Rehash every captured committed blob, not just the selected protocol registry.
    tree = {line.split(b'\t', 1)[1].decode(): line.split(b'\t', 1)[0].split()[2].decode()
            for line in git('ls-tree', '-r', '-z', 'HEAD').split(b'\0') if line}
    blobs = list(dict.fromkeys(tree[p] for p in by_path))
    data = subprocess.check_output(['git', 'cat-file', '--batch'], cwd=ROOT, input=('\n'.join(blobs) + '\n').encode())
    hashes, position = {}, 0
    for blob in blobs:
        end = data.index(b'\n', position); header = data[position:end].split(); size = int(header[2]); position = end + 1
        assert header[0].decode() == blob and header[1] == b'blob'
        hashes[blob] = hashlib.sha256(data[position:position + size]).hexdigest(); position += size + 1
    for path, digest in by_path.items(): assert hashes[tree[path]] == digest == sha(ROOT / path), path
    return [{'module': module, 'profiles': 15, 'capturedCommittedPaths': len(by_path), 'distinctRehashedBlobs': len(blobs),
             'resultsSha256': sha(where / 'results.json')}]


def main():
    parser = argparse.ArgumentParser(); parser.add_argument('--lane', choices=['Models', 'Runtime'], required=True); parser.add_argument('--output', required=True)
    args = parser.parse_args(); assert Path.cwd().resolve() == ROOT and not git('status', '--porcelain=v1', '-z')
    revision, tree = git('rev-parse', 'HEAD').decode().strip(), git('rev-parse', 'HEAD^{tree}').decode().strip()
    registry_path = ROOT / 'verification/tla/resource-coverage/R06-runtime-inventory.json'
    model_path = ROOT / 'verification/tla/resource-coverage/R06-model-inventory.json'
    assert sha(registry_path) == RUNTIME_SHA and sha(model_path) == MODEL_SHA, '[R06.ReviewedInputs]'
    assert sha(ROOT / 'scripts/verification/test_resource_confirmation_controls.py') == CONTROL_SHA, '[R06.ReviewedInputs]'
    registry = json.loads(registry_path.read_text()); model = json.loads(model_path.read_text()); inputs = registry['sourceInputs'] + registry['bookkeepingInputs']
    assert registry['case'] == model['case'] == 'R06' and len({r['path'] for r in inputs}) == len(inputs)
    for entry in inputs: assert sha(ROOT / entry['path']) == entry['sha256'], entry['path']
    output = Path(args.output).resolve(); output.mkdir(parents=True, exist_ok=False)
    result = runtime(registry, output) if args.lane == 'Runtime' else models(model, output, revision, inputs)
    assert not git('status', '--porcelain=v1', '-z') and revision == git('rev-parse', 'HEAD').decode().strip() and tree == git('rev-parse', 'HEAD^{tree}').decode().strip()
    (output / 'qualification.json').write_text(json.dumps({'status': 'passed', 'sourceRevision': revision, 'sourceTree': tree,
        'lane': args.lane, 'runtimeInventorySha256': RUNTIME_SHA, 'modelInventorySha256': MODEL_SHA, 'results': result}, indent=2) + '\n')


if __name__ == '__main__': main()
