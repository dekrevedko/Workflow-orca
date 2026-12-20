"""R07 evidence-validator rejection probes; no product or original evidence mutation."""
if not __debug__:
    raise RuntimeError('Harness qualification requires enabled assertions.')
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import argparse, copy, json, shutil, subprocess, tempfile, xml.etree.ElementTree as ET
from unittest.mock import patch
import test_resource_management_evidence as evidence
import test_resource_management_qualification as qualification
import test_resource_management_controls as controls
from test_resource_settlement_qualification import ROOT, NS, assert_trx


def execute(directory, output):
    directory, output = Path(directory).resolve(), Path(output).resolve()
    builds = json.loads((directory / 'probe-builds/build-receipt.json').read_text(encoding='utf-8'))
    registry = json.loads((ROOT / 'verification/tla/resource-coverage/R07-runtime-inventory.json').read_text(encoding='utf-8'))
    target = directory / 'InMemory/native.trx'
    original = ET.parse(target)
    parse = ET.parse
    results = []
    retained = [directory / 'admission-age-proofs.json', directory / 'legacy-proof-results.json',
                directory / 'Hosting/pacing-proofs.json', directory / 'retry-hosted-proof-results.json']
    for provider in ['InMemory', 'PostgreSql', 'SqlServer']:
        native = list((directory / provider / 'old-worker').rglob('expected-native.json'))
        assert len(native) == 1
        retained.extend(native)
        retained.append(directory / provider / 'proof.json')
    retained_bytes = {path: path.read_bytes() for path in retained}

    def reject(name, action, marker=''):
        try:
            action()
        except (AssertionError, RuntimeError) as error:
            assert marker in str(error), (name, marker, str(error))
            results.append({'id': name, 'status': 'rejected', 'discriminator': marker})
        else:
            raise AssertionError(('Harness accepted damaged evidence', name))

    def changed(case, transform):
        tree = copy.deepcopy(original)
        row = next(r for r in tree.findall('.//t:UnitTestResult', NS) if
            ('.ExhaustedResizeLeavesNoMutationAndSameOperationCanBeRetried' in r.get('testName') if case == 'Retry' else
             r.get('testName').endswith('(schedule: ' + case + ')')))
        stdout = row.find('t:Output/t:StdOut', NS)
        facts = [json.loads(line) for line in stdout.text.splitlines() if line.startswith('{')]
        transform(facts)
        stdout.text = '\n'.join(json.dumps(fact) for fact in facts)
        return tree

    def check(tree, validator, source=target):
        def substituted(path, *args, **kwargs):
            return tree if Path(path).resolve() == source else parse(path, *args, **kwargs)
        with patch.object(ET, 'parse', substituted):
            validator()

    evidence.verify_admission_and_age(directory, read_only=True)
    evidence.verify_legacy(directory, builds, read_only=True)
    evidence.verify_retry_hosted(directory, read_only=True)
    read_bytes = Path.read_bytes
    with patch.object(Path, 'read_bytes', lambda path: b'{}\n' if path == retained[0] else read_bytes(path)):
        reject('mismatched-retained-proof', lambda: evidence.verify_admission_and_age(directory, read_only=True), '[R07.RetainedProofMismatch]')
    names = next(g['names'] for g in registry['groups'] if g['id'] == 'InMemory')
    assert_trx(target, names)
    tree = copy.deepcopy(original)
    parent = tree.find('.//t:Results', NS); parent.remove(parent[0])
    reject('missing-native-row', lambda: check(tree, lambda: assert_trx(target, names)))
    tree = copy.deepcopy(original)
    tree.find('.//t:Counters', NS).set('passed', '19')
    reject('wrong-native-counter', lambda: check(tree, lambda: assert_trx(target, names)))
    tree = copy.deepcopy(original)
    tree.find('.//t:UnitTestResult', NS).set('testName', 'Unlisted.Successful.Test')
    reject('wrong-native-name', lambda: check(tree, lambda: assert_trx(target, names)))

    def held(facts):
        raw = next(p for p in facts if p['phase'] == 'R07-native-B2-reserved-before-W-acquisition-raw-native')
        workflow = json.loads(raw['workflow'])
        next(p for p in workflow['ownedObligations'] if p.get('leasePhase') == 'Queued')['leasePhase'] = 'Held'
        raw['workflow'] = json.dumps(workflow)
    reject('B2-native-phase', lambda: check(changed('AdmissionVisibility', held), lambda: evidence.verify_admission_and_age(directory, read_only=True)), '[R07.NativeAdmissionPhase]')

    def parent_time(facts):
        row = next(p for p in facts if p['phase'] == 'R07-Q-time-after-parent-cold-root')
        row['get']['QuarantinedAt'] = '2030-01-01T00:05:30+00:00'
    reject('cold-age-query', lambda: check(changed('QuarantineAge', parent_time), lambda: evidence.verify_admission_and_age(directory, read_only=True)), '[R07.RawAgeGet]')
    def missing_age(facts):
        facts.remove(next(p for p in facts if p['phase'] == 'R07-Q-time-after-parent-existing-root-raw-native'))
    reject('missing-age-native', lambda: check(changed('QuarantineAge', missing_age), lambda: evidence.verify_admission_and_age(directory, read_only=True)), '[R07.RawAgeObservation]')

    def duplicate_write(facts):
        writes = [p for p in facts if p['phase'] == 'R07-legacy-native-old-write']
        index = facts.index(next(p for p in writes if p['id'] == 'legacy-B'))
        facts[index] = copy.deepcopy(writes[0])
    reject('duplicate-old-write', lambda: check(changed('LegacyResizeReplay', duplicate_write), lambda: evidence.verify_legacy(directory, builds, read_only=True)), '[R07.UniqueLegacyWrites]')
    def duplicate_call(facts):
        next(p for p in facts if p['phase'] == 'R07-legacy-public-call' and p['label'] == 'cold-A')['label'] = 'warm-A'
    reject('duplicate-warm-call', lambda: check(changed('LegacyResizeReplay', duplicate_call), lambda: evidence.verify_legacy(directory, builds, read_only=True)), '[R07.UniqueLegacyCalls]')
    def no_contracts(facts):
        next(p for p in facts if p['phase'] == 'R07-actual-old-resize-writer')['sharedContracts'] = []
    reject('missing-shared-contracts', lambda: check(changed('LegacyResizeReplay', no_contracts), lambda: evidence.verify_legacy(directory, builds, read_only=True)), '[R07.SharedContracts]')
    def no_mark(facts):
        facts.remove(next(p for p in facts if p['phase'] == 'R07-legacy-native-old-mark'))
    reject('missing-old-mark', lambda: check(changed('LegacyResizeReplay', no_mark), lambda: evidence.verify_legacy(directory, builds, read_only=True)))
    def wrong_conflict(facts):
        next(p for p in facts if p['phase'] == 'R07-legacy-public-call' and p['scenario'] == 'mixed-null' and p['label'] == 'warm-Conflict-Y')['result']['RecordedCapacity'] += 1
    reject('mixed-writer-wrong-conflict', lambda: check(changed('LegacyResizeReplay', wrong_conflict), lambda: evidence.verify_legacy(directory, builds, read_only=True)), '[R07.LegacyConflict]')
    def missing_label(facts):
        next(p for p in facts if p['phase'] == 'R07-legacy-public-call' and p['label'] == 'cold-Conflict-Y')['label'] = 'unused-call'
    reject('missing-required-legacy-call', lambda: check(changed('LegacyResizeReplay', missing_label), lambda: evidence.verify_legacy(directory, builds, read_only=True)), '[R07.RequiredLegacyCalls]')
    def premature_merge(facts):
        next(p for p in facts if p['phase'] == 'R07-Q-unbound-parked')['MergeCalls'] = 1
    reject('unbound-parent-ran', lambda: check(changed('QuarantineAge', premature_merge), lambda: evidence.verify_admission_and_age(directory, read_only=True)), '[R07.UnboundPark]')
    def wrong_rebound(facts):
        rebound = next(p for p in facts if p['phase'] == 'R07-Q-rebound-before-parent-raw-native')
        frame = json.loads(rebound['workflow'])
        frame['planBinding']['contractDigest'] = '0' * 64
        rebound['workflow'] = json.dumps(frame)
    reject('rebound-wrong-contract', lambda: check(changed('QuarantineAge', wrong_rebound), lambda: evidence.verify_admission_and_age(directory, read_only=True)), '[R07.ExactRebound]')
    def foreign_worker(facts):
        next(p for p in facts if p['phase'] == 'R07-actual-old-writer-native-parent-chain')['directory'] = str(directory / 'PostgreSql/old-worker/old-protocol-foreign')
    reject('foreign-worker-cell', lambda: check(changed('QuarantineAge', foreign_worker), lambda: evidence.verify_legacy(directory, builds, read_only=True)), '[R07.ProviderWorkerCell]')
    def no_retry(facts):
        next(p for p in facts if p['phase'] == 'R07-native-exhausted-retry')['attempts'] = []
    reject('empty-native-CAS-trace', lambda: check(changed('Retry', no_retry), lambda: evidence.verify_retry_hosted(directory, read_only=True)), '[R07.ExactNativeRetryAttempts]')
    def wrong_retry(facts):
        next(p for p in facts if p['phase'] == 'R07-native-exhausted-retry')['attempts'][0]['ActualConflict'] += 1
    reject('wrong-native-CAS-version', lambda: check(changed('Retry', wrong_retry), lambda: evidence.verify_retry_hosted(directory, read_only=True)), '[R07.NativeRetryCAS]')
    host_path = directory / 'Hosting/native.trx'
    host_tree = parse(host_path)
    rows = [r for r in host_tree.findall('.//t:UnitTestResult', NS) if '.OperationalSweep_FailurePacing(' in r.get('testName')]
    stopping = next(r for r in rows if r.get('testName').endswith('True)'))
    recovering = next(r for r in rows if r.get('testName').endswith('False)'))
    recovering.find('t:Output/t:StdOut', NS).text = stopping.findtext('t:Output/t:StdOut', '', NS)
    reject('duplicate-host-stop-transcript', lambda: check(host_tree, lambda: evidence.verify_retry_hosted(directory, read_only=True), host_path), '[R07.HostedNamedMode]')
    host_tree = parse(host_path)
    row = next(r for r in host_tree.findall('.//t:UnitTestResult', NS) if '.OperationalSweep_FailurePacing(' in r.get('testName') and r.get('testName').endswith('False)'))
    stdout = row.find('t:Output/t:StdOut', NS)
    facts = [json.loads(line) for line in stdout.text.splitlines() if line.startswith('{')]
    next(p for p in facts if p['phase'] == 'R07-hosted-pacing-result')['timers'][1]['Period'] = '00:00:00'
    stdout.text = '\n'.join(json.dumps(p) for p in facts)
    reject('wrong-host-period', lambda: check(host_tree, lambda: evidence.verify_retry_hosted(directory, read_only=True), host_path), '[R07.HostedTimerSchedule]')

    with tempfile.TemporaryDirectory(prefix='R07-harness-') as temporary:
        root = Path(temporary)
        model = json.loads((ROOT / 'verification/tla/resource-coverage/R07-model-inventory.json').read_text(encoding='utf-8'))
        for item in model['models']:
            shutil.copytree(ROOT / item['directory'], root / item['directory'])
        role_paths = ['OrcaCore.slnx', '.github/workflows/resource-governance.yml', '.github/workflows/lease-confirmation-race.yml']
        role_index = root / 'role-index.jsonl'
        indexed = []
        for path in role_paths:
            target_role = root / path; target_role.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / path, target_role)
            indexed.append({'path': path, 'sha256': qualification.sha(target_role)})
        role_index.write_text(''.join(json.dumps(p) + '\n' for p in indexed), encoding='utf-8', newline='\n')
        calls = []
        class NativeReached(RuntimeError):
            pass
        def native(*args, **kwargs):
            calls.append(args)
            raise NativeReached('native reached after complete preflight')
        with patch.object(qualification, 'ROOT', root), patch.object(qualification, 'native', native):
            try:
                qualification.models(model, root / 'models', 'unused', role_paths, role_index)
            except NativeReached:
                pass
            assert len(calls) == 1
            calls.clear()
            cfg = root / model['models'][1]['directory'] / 'Source.cfg'
            text = cfg.read_text(encoding='utf-8')
            assert text.count('INVARIANTS TypeOK ') == 1
            cfg.write_text(text.replace('INVARIANTS TypeOK ', 'INVARIANTS ', 1), encoding='utf-8', newline='\n')
            reject('second-model-weakened-config', lambda: qualification.models(model, root / 'models', 'unused', role_paths, role_index), '[R07.ReviewedConfigClosure]')
            assert not calls and not (root / 'models').exists()

    with tempfile.TemporaryDirectory(prefix='R07-inventory-') as temporary:
        root = Path(temporary)
        for name in ['runtime', 'model', 'control']:
            source = ROOT / ('verification/tla/resource-coverage/R07-' + name + '-inventory.json')
            destination = root / source.relative_to(ROOT)
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)
            expected = {'runtime': qualification.RUNTIME_SHA, 'model': qualification.MODEL_SHA, 'control': qualification.CONTROL_SHA}[name]
            assert qualification.sha(destination) == expected
        runtime = root / 'verification/tla/resource-coverage/R07-runtime-inventory.json'
        assert qualification.sha(runtime) == qualification.RUNTIME_SHA
        changed_registry = json.loads(runtime.read_text(encoding='utf-8'))
        changed_registry['groups'][-1]['project'] = changed_registry['groups'][1]['project']
        runtime.write_text(json.dumps(changed_registry, indent=2) + '\n', encoding='utf-8', newline='\n')
        def clean_git(*args):
            return b'' if args[0] == 'status' else b'head-or-tree\n'
        with patch.object(qualification, 'ROOT', root), patch.object(qualification, 'git', clean_git), patch.object(Path, 'cwd', return_value=root), \
             patch.object(sys, 'argv', ['qualification', '--lane', 'Runtime', '--output', str(root / 'result')]):
            reject('reassigned-provider-project', qualification.main, '[R07.ReviewedInputs]')
        assert not (root / 'result').exists()

    for name in ['qualification', 'controls', 'harness']:
        script = ROOT / ('scripts/verification/test_resource_management_' + name + '.py')
        run = subprocess.run([sys.executable, '-O', str(script), '--help'], capture_output=True, text=True)
        assert run.returncode != 0 and 'enabled assertions' in run.stderr
        results.append({'id': name + '-optimized-python', 'status': 'rejected'})
    output.parent.mkdir(parents=True, exist_ok=True)
    assert not output.exists()
    assert all(path.read_bytes() == before for path, before in retained_bytes.items())
    output.write_text(json.dumps({'status': 'passed', 'scope': 'Read-only raw-parser and function-level model/provider preflight rejection probes; optimized-Python checks launch real entrypoints. No clean-candidate or additional product runtime credit.', 'probes': results}, indent=2) + '\n', encoding='utf-8', newline='\n')
    return results


def model_capture_probes(directory, output):
    directory, output = Path(directory).resolve(), Path(output).resolve()
    runtime = json.loads((ROOT / 'verification/tla/resource-coverage/R07-runtime-inventory.json').read_text(encoding='utf-8'))
    model = json.loads((ROOT / 'verification/tla/resource-coverage/R07-model-inventory.json').read_text(encoding='utf-8'))
    required = [p['path'] for p in runtime['sourceInputs'] + runtime['bookkeepingInputs']] + [
        'scripts/verification/test_resource_management_qualification.py', 'scripts/verification/test_resource_management_controls.py',
        'verification/tla/resource-coverage/R07-runtime-inventory.json', 'verification/tla/resource-coverage/R07-model-inventory.json']
    full = directory / 'current-source-blobs.jsonl'
    roles = qualification.model_correspondence(model, required, full)
    rejected = []
    originals = {}
    with tempfile.TemporaryDirectory(prefix='R07-model-capture-') as temporary:
        root = Path(temporary)
        for item in model['models']:
            module = item['module']; source = directory / module / 'source-manifest.json'
            originals[source] = source.read_bytes()
            own = [str(p.relative_to(ROOT)).replace('\\', '/') for p in (ROOT / item['directory']).iterdir() if p.suffix in {'.tla', '.cfg'} or p.name == 'profiles.json']
            expected = roles[module] + own
            qualification.verify_model_capture(source, full, expected)
            rows = json.loads(source.read_text(encoding='utf-8-sig'))
            targets = ['.github/workflows/resource-governance.yml']
            if module == 'LeaseConfirmationRace': targets.append('.github/workflows/lease-confirmation-race.yml')
            for target in targets:
                assert sum(p['path'] == target for p in rows) == 1
                candidate = root / 'capture.json'
                candidate.write_text(json.dumps([p for p in rows if p['path'] != target]), encoding='utf-8', newline='\n')
                try:
                    qualification.verify_model_capture(candidate, full, expected)
                except AssertionError as error:
                    assert '[R07.ModelCorrespondenceCaptureClosure]' in str(error)
                    rejected.append({'module': module, 'removedRequiredPath': target})
                else:
                    raise AssertionError('Missing model correspondence was accepted')
        wrong = copy.deepcopy(model)
        wrong['moduleSpecificInputs']['.github/workflows/lease-confirmation-race.yml'] = ['ResourcePoolResize']
        try:
            qualification.model_correspondence(wrong, required, full)
        except AssertionError as error:
            assert '[R07.ReviewedModelInputRoles]' in str(error)
            rejected.append({'wrongModuleRole': 'rejected'})
        else:
            raise AssertionError('Unreviewed model input role was accepted')
    assert len(rejected) == 4 and all(p.read_bytes() == raw for p, raw in originals.items()) and not output.exists()
    output.write_text(json.dumps({'status': 'passed', 'scope': 'Read-only function-level rejection probes over actual two-module captures', 'rejected': rejected}, indent=2) + '\n', encoding='utf-8', newline='\n')
    return rejected


def control_probes(directory, output):
    directory, output = Path(directory).resolve(), Path(output).resolve()
    entries = json.loads((ROOT / 'verification/tla/resource-coverage/R07-control-inventory.json').read_text(encoding='utf-8'))['controls']
    for index, entry in enumerate(entries):
        cell = directory / (str(index + 1).zfill(2) + '-' + entry['id'].replace('/', '-')) / 'fault'
        controls.validate_failure(entry, cell / 'native.trx', int((cell / 'native.exit').read_text()))
    first = directory / ('01-' + entries[0]['id'].replace('/', '-')) / 'fault/native.trx'
    original = ET.parse(first)
    original.find('.//t:StackTrace', NS).text = 'Unrelated.But.Nonempty.Frame()'
    with patch.object(ET, 'parse', return_value=original):
        try:
            controls.validate_failure(entries[0], first, 1)
        except AssertionError as error:
            assert entries[0]['marker'] in str(error)
        else:
            raise AssertionError('Harness accepted unrelated failure frame')
    rejected = ['unrelated-nonempty-stack']
    index, entry = next((i, e) for i, e in enumerate(entries) if e['id'].endswith('/RealConflictReportedCommitted'))
    trx = directory / (str(index + 1).zfill(2) + '-' + entry['id'].replace('/', '-')) / 'fault/native.trx'
    tree = ET.parse(trx)
    stdout = tree.find('.//t:UnitTestResult/t:Output/t:StdOut', NS)
    facts = [json.loads(line) for line in stdout.text.splitlines() if line.startswith('{')]
    next(p for p in facts if p['phase'] == 'R07-native-retry-call-outcome')['errorType'] = 'System.IO.IOException'
    stdout.text = '\n'.join(json.dumps(p) for p in facts)
    with patch.object(ET, 'parse', return_value=tree):
        try:
            controls.validate_failure(entry, trx, 1)
        except AssertionError as error:
            assert '[R07.FalseAppliedAfterNativeConflict]' in str(error)
            rejected.append('exceptional-false-applied-control')
        else:
            raise AssertionError('Harness accepted unrelated exceptional control outcome')
    with tempfile.TemporaryDirectory(prefix='R07-freshness-') as temporary:
        root = Path(temporary)
        for variant in ['output', 'builds', 'index']:
            target = root / variant / 'controls'; target.parent.mkdir()
            _, index, builds = controls.fresh_paths(target)
            occupied = {'output': target, 'builds': builds, 'index': index}[variant]
            occupied.write_bytes(b'retained prior evidence\n')
            try:
                controls.fresh_paths(target)
            except AssertionError as error:
                assert '[R07.FreshControlPaths]' in str(error) and occupied.read_bytes() == b'retained prior evidence\n'
                rejected.append('reused-' + variant)
            else:
                raise AssertionError('Harness accepted reused control path')
    assert not output.exists()
    output.write_text(json.dumps({'status': 'passed', 'validatedFaults': 43, 'rejected': rejected}, indent=2) + '\n', encoding='utf-8', newline='\n')
    return rejected


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument('--runtime-output')
    source.add_argument('--controls-output')
    parser.add_argument('--output', required=True)
    args = parser.parse_args()
    probes = execute(args.runtime_output, args.output) if args.runtime_output else control_probes(args.controls_output, args.output)
    print(len(probes), 'harness rejection probes passed')
