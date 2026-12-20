"""P04: remove native claim attempt comparators in an isolated checkout and require its named failure."""
import argparse
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location('provider_fault_gate', Path(__file__).with_name('provider_fault_qualification.py'))
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)
if not __debug__: raise RuntimeError('Source controls require enabled assertions')

# Release and mark share the settlement predicate. Ignore only the selected
# test disposition's attempt so stale release cannot mask a broken mark check.
POSTGRES = 'src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.cs'
SQL_SERVER = 'src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStateEngine.cs'
CONFIGS = [
    ('PostgreSqlReleaseAttemptIgnored', 'PostgreSql', POSTGRES, 'private async Task<bool> SettleOutboxAsync(',
     'dispatch_attempt = @attempt', "(@state = 'Retryable' or dispatch_attempt = @attempt)", '[P04.StaleRelease]'),
    ('PostgreSqlMarkAttemptIgnored', 'PostgreSql', POSTGRES, 'private async Task<bool> SettleOutboxAsync(',
     'dispatch_attempt = @attempt', "(@state = 'Dispatched' or dispatch_attempt = @attempt)", '[P04.StaleMark]'),
    ('SqlServerReleaseAttemptIgnored', 'SqlServer', SQL_SERVER, 'public Task<bool> ReleaseAsync(OutboxRecordId',
     'CurrentClaim(outboxRecordId, dispatchAttempt)', 'CurrentClaim(outboxRecordId, outbox[outboxRecordId].Write.DispatchAttempt)', '[P04.StaleRelease]'),
    ('SqlServerMarkAttemptIgnored', 'SqlServer', SQL_SERVER, 'public Task<bool> MarkAsync(',
     'CurrentClaim(outboxRecordId, dispatchAttempt)', 'CurrentClaim(outboxRecordId, outbox[outboxRecordId].Write.DispatchAttempt)', '[P04.StaleMark]')
]

def cases():
    result = []
    for name, provider, target, signature, old, new, named in CONFIGS:
        text = (gate.ROOT / target).read_bytes().decode()
        gate.require(text.count(signature) == 1, 'Changed control method anchor: ' + name)
        begin = text.index(signature); end = text.find('\n    public ', begin + len(signature))
        gate.require(end > begin, 'Control method end not found')
        selected = text[begin:end]
        gate.require(selected.count(old) == 1, 'Changed control comparator: ' + name)
        result.append((name, provider, target, selected, selected.replace(old, new), named))
    return result



def source_end(root, head, status, original_index):
    gate.require(head == subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=root).decode().strip(), 'Source control HEAD drift')
    gate.require(status == subprocess.check_output(['git', 'status', '--porcelain=v1', '-z', '--untracked-files=all'], cwd=root), 'Working-state restoration drift')
    gate.require(original_index == gate.source_index(), 'Source restoration drift')


def run(args):
    root = gate.ROOT
    status = subprocess.check_output(['git', 'status', '--porcelain=v1', '-z', '--untracked-files=all'], cwd=root)
    head = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=root).decode().strip()
    gate.require(args.prepared or not status, 'Clean source required')
    gate.require(not args.expected_head or head == args.expected_head, 'Expected HEAD mismatch')
    original_index = gate.source_index()
    out = args.output.resolve(); out.mkdir(parents=True, exist_ok=False)
    (out / 'source-inputs.json').write_bytes((json.dumps(original_index, indent=2) + '\n').encode())
    commands, results = [], []
    for name, provider, target, old, new, discriminator in cases():
        project, owner, prefix, _, _ = gate.profile('P04', provider)
        project_path = f'tests/{project}/{project}.csproj'
        path = root / target
        original = path.read_bytes()
        gate.require(subprocess.check_output(['git', 'show', 'HEAD:' + target], cwd=root) == original, 'Product source is not original HEAD: ' + target)
        text = original.decode()
        gate.require(text.count(old) == 1, 'Mutation anchor changed: ' + name)
        mutated = text.replace(old, new).encode()
        folder = out / name; folder.mkdir()
        expected_name = prefix
        selector = 'FullyQualifiedName=' + expected_name
        def execute(phase, negative=False):
            cell = folder / phase; cell.mkdir()
            gate.launch([args.dotnet, 'test', project_path, '-c', 'Release', '-warnaserror', '--filter', selector,
                         '--logger', 'trx;LogFileName=results.trx', '--results-directory', cell], name + '-' + phase, cell,
                        commands, timeout=600, expected_exit=1 if negative else 0)
            tree = ET.parse(cell / 'results.trx'); counters = tree.find('.//t:Counters', gate.NS).attrib
            gate.require(set(counters) == gate.COUNTERS and all(int(v) == (1 if k in {'total', 'executed', 'failed' if negative else 'passed'} else 0) for k, v in counters.items()), 'Wrong native control counters')
            rows = tree.findall('.//t:UnitTestResult', gate.NS)
            gate.require(len(rows) == 1 and rows[0].attrib['testName'] == expected_name and rows[0].attrib['outcome'] == ('Failed' if negative else 'Passed'), 'Wrong native control row')
            if negative:
                message = rows[0].find('t:Output/t:ErrorInfo/t:Message', gate.NS).text or ''
                stack = rows[0].find('t:Output/t:ErrorInfo/t:StackTrace', gate.NS).text or ''
                gate.require(discriminator in message and 'ProviderDatabaseRestartCertification.Scenario.RecoverAsync' in stack and
                             'TimeoutException' not in message and 'OperationCanceledException' not in message,
                             'Wrong intentional failure: ' + message)
                if provider == 'SqlServer':
                    from provider_restart_validation import validate_sql_cleanup_output
                    stdout = rows[0].find('t:Output/t:StdOut', gate.NS)
                    gate.require(stdout is not None and stdout.text, 'Missing SQL mutant cleanup output')
                    validate_sql_cleanup_output(stdout.text, gate.require, expected_stage='cold-recovery', expected_primary_type='Xunit.Sdk.FalseException')
                    original_text = stdout.text
                    for wrong_type in [None, 'System.NullReferenceException', 'System.OperationCanceledException']:
                        altered = []
                        for line in original_text.splitlines():
                            if line.startswith('P04_SQL_FINAL_CLEANUP='):
                                record = json.loads(line.split('=', 1)[1]); record['primaryErrorType'] = wrong_type
                                line = 'P04_SQL_FINAL_CLEANUP=' + json.dumps(record)
                            altered.append(line)
                        try: validate_sql_cleanup_output('\n'.join(altered), gate.require, expected_stage='cold-recovery', expected_primary_type='Xunit.Sdk.FalseException')
                        except RuntimeError as failure: gate.require('P04 SQL cleanup primary mismatch' in str(failure), 'Wrong SQL ExpectedRed cleanup rejection')
                        else: raise RuntimeError('SQL mutant accepted a substituted primary exception')
                    validate_sql_cleanup_output(original_text, gate.require, expected_stage='cold-recovery', expected_primary_type='Xunit.Sdk.FalseException')
            else:
                binary_dir = root / f'tests/{project}/bin/Release/net10.0'
                gate.validate_results(cell / 'results.trx', provider, prefix, {expected_name}, binary_dir, project, 'P04')
            return {'phase': phase, 'name': expected_name, 'counters': counters, 'trxSha256': gate.sha(cell / 'results.trx')}
        before = execute('before')
        try:
            path.write_bytes(mutated)
            source_patch = subprocess.check_output(['git', 'diff', '--binary', '--', target], cwd=root)
            gate.require(source_patch, 'Empty source mutation')
            patch_path = folder / 'source.patch'; patch_path.write_bytes(source_patch)
            gate.launch(['git', 'apply', '--reverse', '--check', patch_path], name + '-reverse-check', folder, commands, timeout=30)
            negative = execute('mutant', True)
        finally:
            path.write_bytes(original)
        after = execute('after')
        gate.require(path.read_bytes() == original and original_index == gate.source_index(), 'Source restoration drift')
        results.append({'control': name, 'provider': provider, 'target': target, 'sourceSha256': gate.hashlib.sha256(original).hexdigest(),
                        'mutatedSha256': gate.hashlib.sha256(mutated).hexdigest(), 'patchSha256': gate.sha(patch_path),
                        'namedFailure': discriminator, 'before': before, 'mutant': negative, 'after': after})
        print(name + ': named failure, restored passing flanks', flush=True)
    source_end(root, head, status, original_index)
    receipt = {'case': 'P04', 'sourceKind': 'prepared_working_tree' if args.prepared else 'clean_commit', 'baseRevision': head,
               'sourceRevision': None if args.prepared else head, 'sourceInputsSha256': gate.sha(out / 'source-inputs.json'),
               'providers': ['PostgreSql', 'SqlServer'], 'reason': 'Each native release/mark attempt comparator is removed independently while a successor owns the nonterminal claim.',
               'controls': results, 'commands': commands, 'status': 'Passed'}
    (out / 'controls.json').write_bytes((json.dumps(receipt, indent=2) + '\n').encode())


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--prepared', action='store_true')
    parser.add_argument('--expected-head')
    run(parser.parse_args())
