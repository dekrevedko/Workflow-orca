"""Challenge the provider-fault evidence gate using actual native artifacts."""
import argparse
import copy
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
from unittest.mock import patch
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location('provider_fault', Path(__file__).with_name('provider_fault_qualification.py'))
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)


def check_record(tree, folder, provider):
    project = f'OrcaCore.Providers.{provider}.Tests'
    prefix = f'{project}.{provider}NativeFaultTests.NativeAbortAfterStaging_PreservesFullFrame_ThenRetries'
    expected = {prefix + f'(domain: "{d}")' for d in gate.DOMAINS}
    tree.write(folder / 'candidate.trx', encoding='utf-8', xml_declaration=True)
    return gate.validate_results(folder / 'candidate.trx', provider, prefix, expected,
                                 gate.ROOT / f'tests/{project}/bin/Release/net10.0', project)


def run_controls(evidence, output):
    require = gate.require
    output.mkdir(parents=True, exist_ok=False)
    records = []
    inputs = []
    for directory in evidence:
        receipt = json.loads((directory / 'qualification.json').read_bytes())
        require(gate.sha(directory / 'results.trx') == receipt['trxSha256'], 'Native TRX receipt hash mismatch')
        require(gate.sha(directory / 'source-inputs.json') == receipt['sourceInputsSha256'], 'Native source manifest hash mismatch')
        inputs.append({'provider': receipt['provider'], 'qualificationSha256': gate.sha(directory / 'qualification.json'),
                       'trxSha256': receipt['trxSha256'], 'sourceInputsSha256': receipt['sourceInputsSha256'],
                       'baseRevision': receipt['baseRevision'], 'sourceRevision': receipt['sourceRevision'], 'sourceKind': receipt['sourceKind']})
        provider = receipt['provider']
        tree = ET.parse(directory / 'results.trx')
        folder = output / provider
        folder.mkdir()
        check_record(tree, folder, provider)
        records.append({'provider': provider, 'control': 'restored native positive', 'outcome': 'Passed'})
        def reject(name, alter, expected_failure):
            candidate = copy.deepcopy(tree)
            alter(candidate)
            try: check_record(candidate, folder, provider)
            except RuntimeError as failure:
                require(expected_failure in str(failure), name + ': wrong rejection ' + str(failure))
            else: raise RuntimeError('Unkilled gate control: ' + name)
            check_record(tree, folder, provider)
            records.append({'provider': provider, 'control': name, 'outcome': 'ExpectedRed', 'namedFailure': expected_failure, 'restoredPositive': True})
        def edit_output(candidate, edit, domain='workflow'):
            result = next(r for r in candidate.findall('.//t:UnitTestResult', gate.NS) if f'domain: "{domain}"' in r.attrib['testName'])
            node = result.find('t:Output/t:StdOut', gate.NS)
            node.text = edit(node.text.replace('\r\n', '\n'))
        reject('missing abort frame', lambda t: edit_output(t, lambda s: '\n'.join(l for l in s.splitlines() if not l.startswith('FRAME_ABORT='))), 'Missing/duplicate cold frame: FRAME_ABORT')
        reject('duplicate native cut', lambda t: edit_output(t, lambda s: s + '\n' + next(l for l in s.splitlines() if l.startswith('domain='))), 'Missing/duplicate native cut')
        reject('zero writer', lambda t: edit_output(t, lambda s: gate.re.sub(r'writer=[0-9]+', 'writer=0', s)), 'Invalid native session/transaction identity')
        reject('missing native error', lambda t: edit_output(t, lambda s: '\n'.join(l for l in s.splitlines() if not l.startswith('NATIVE_ABORT='))), 'Missing/duplicate native failure')
        reject('wrong native error', lambda t: edit_output(t, lambda s: gate.re.sub(r'; state=[^;]+; cause=', '; state=wrong; cause=', s)), 'Wrong native failure discriminator')
        reject('duplicate component control', lambda t: edit_output(t, lambda s: gate.re.sub(r'^COMMITTED_CONTROL=.*$', next(l for l in s.splitlines() if l.startswith('COMMITTED_CONTROL=')), s, flags=gate.re.M)), 'Wrong/duplicate control identity')
        reject('wrong positive assertion', lambda t: edit_output(t, lambda s: s.replace('positiveMember=Payload', 'positiveMember=unrelated')), 'Wrong/duplicate control identity')
        reject('missing DAG replay', lambda t: edit_output(t, lambda s: '\n'.join(l for l in s.splitlines() if not l.startswith('FRAME_REPLAY=')), 'dag'), 'Missing/duplicate cold frame: FRAME_REPLAY')
        reject('malformed frame', lambda t: edit_output(t, lambda s: gate.re.sub(r'^FRAME_ABORT=.*$', 'FRAME_ABORT={"a":"12345678"}', s, flags=gate.re.M)), 'Malformed/truncated cold frame')
        def coherent_retry(s, unrelated=False):
            before = next(l[len('FRAME_BEFORE='):] for l in s.splitlines() if l.startswith('FRAME_BEFORE='))
            old = next(l.split(';')[0].split('=')[1] for l in s.splitlines() if l.startswith('retry='))
            if unrelated:
                frame = json.loads(before)
                key = 'orcacore_schema_migrations' if provider == 'PostgreSql' else 'orcacore_migrations'
                row = json.loads(frame[key][0]); row['oracle'] = 'unrelated-only'; frame[key][0] = json.dumps(row)
                replacement = json.dumps(frame)
            else: replacement = '  ' + before
            new = gate.hashlib.sha256(replacement.encode()).hexdigest()
            s = gate.re.sub(r'^FRAME_(RETRY|REPLAY)=.*$', lambda m: m.group(0).split('=', 1)[0] + '=' + replacement, s, flags=gate.re.M)
            return s.replace(old, new)
        for domain in gate.DOMAINS:
            reject(domain + ' coherently rehashed unchanged retry', lambda t, d=domain: edit_output(t, coherent_retry, d), 'Vacuous retry frame')
            reject(domain + ' unrelated-only retry', lambda t, d=domain: edit_output(t, lambda s: coherent_retry(s, True), d), 'Positive')
        def wrong_owner(t): t.find('.//t:UnitTest/t:TestMethod', gate.NS).set('className', 'Unrelated.Test')
        reject('wrong compiled class', wrong_owner, 'TRX compiled owner binding mismatch')
        def incomplete(t): t.find('.//t:Counters', gate.NS).set('notExecuted', '1')
        reject('skipped row', incomplete, 'Empty/skipped/failed/non-completed native selection')
        def empty(t): t.find('.//t:Counters', gate.NS).set('total', '0')
        reject('empty selection', empty, 'Empty/skipped/failed/non-completed native selection')
        check_record(tree, folder, provider)
    require(records, 'Empty native gate controls')
    commands = []
    gate.launch([sys.executable, '-B', '-c', 'print("joined-positive")'], 'child-positive', output, commands, timeout=10)
    try: gate.launch([sys.executable, '-B', '-c', 'raise SystemExit(7)'], 'child-nonzero', output, commands, timeout=10)
    except RuntimeError as error: require('Native command failed' in str(error), 'Wrong nonzero rejection')
    else: raise RuntimeError('Nonzero child accepted')
    require(commands[-1]['joined'] and commands[-1]['exit'] == 7, 'Nonzero child not joined')
    # A real owned child remains joinable even if the process-tree termination helper fails.
    active_helper = patch.object(gate.subprocess, 'run', side_effect=OSError('intentional tree cleanup failure')) if gate.os.name == 'nt' else patch.object(gate.os, 'killpg', side_effect=OSError('intentional tree cleanup failure'))
    with active_helper:
        try: gate.launch([sys.executable, '-B', '-c', 'import time; time.sleep(10)'], 'child-timeout-fallback', output, commands, timeout=0.1)
        except subprocess.TimeoutExpired: pass
        else: raise RuntimeError('Timeout accepted')
    require(commands[-1]['joined'] and commands[-1]['timedOut'] and commands[-1]['exit'] is not None, 'Timeout fallback failed to join')
    require(any('intentional tree cleanup failure' in e for e in commands[-1]['cleanupErrors']), 'Active OS tree helper failure was not exercised')
    optimized = subprocess.run([sys.executable, '-B', '-O', str(Path(gate.__file__)), '--help'], capture_output=True, timeout=10)
    require(optimized.returncode != 0 and b'Optimized Python is forbidden' in optimized.stderr, 'Optimized assertions accepted')
    result = {'status': 'Passed', 'inputs': inputs, 'nativeArtifactControls': records, 'launcherCommands': commands,
              'optimizedInterpreterRejected': True, 'limits': 'Altered native artifacts exercise gate rejection, not additional provider faults.'}
    (output / 'controls.json').write_bytes((json.dumps(result, indent=2) + '\n').encode())
    print(json.dumps({'status': 'Passed', 'artifactControls': len(records), 'nativeLauncherControls': len(commands)}))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--evidence', type=Path, action='append', required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    run_controls(args.evidence, args.output)
