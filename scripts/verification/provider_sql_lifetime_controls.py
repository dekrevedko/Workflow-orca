"""P04: remove SQL body-failure preservation and require its nine exact regression failures."""
import argparse
import difflib
import json
from pathlib import Path
import re
import subprocess
import sys
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
import provider_fault_qualification as gate

TARGET = 'src/OrcaCore.Providers.SqlServer/Internal/SqlServerWriteLifetime.cs'
TEST = 'tests/OrcaCore.Providers.SqlServer.Tests/SqlServerWriteLifetimeTests.cs'
PROJECT = 'tests/OrcaCore.Providers.SqlServer.Tests/OrcaCore.Providers.SqlServer.Tests.csproj'
NEEDLE = 'catch (SqlException error) { primary = error; throw; }'


def git(*args):
    return subprocess.check_output(['git', *args], cwd=gate.ROOT)


def source_end(head, status, inputs):
    gate.require(git('rev-parse', 'HEAD').decode().strip() == head and
                 git('status', '--porcelain=v1', '-z', '--untracked-files=all') == status and
                 gate.source_index() == inputs, 'SQL lifetime source restoration drift')


def assertion_lines():
    lines = (gate.ROOT / TEST).read_text().splitlines()
    def line(needle, first=False):
        found = [i + 1 for i, text in enumerate(lines) if needle in text]
        gate.require(bool(found) and (first or len(found) == 1), 'Lifetime assertion anchor changed: ' + needle)
        return found[0]
    return {'identity': line('Assert.Same(expected, escaped);'),
            'diagnostic': line('var diagnostic = Assert.IsType<SqlServerWriteLifetime.CleanupDiagnostics>'),
            'collision': line('Assert.Same(sql, escaped);', first=True)}


def validate_mutant_failure(row, locations):
    name = row.attrib['testName']
    message = row.findtext('t:Output/t:ErrorInfo/t:Message', default='', namespaces=gate.NS).replace('\r\n', '\n')
    stack = row.findtext('t:Output/t:ErrorInfo/t:StackTrace', default='', namespaces=gate.NS)
    collision = name.endswith('ExistingDiagnosticSlot_IsRetainedWithoutMaskingPrimaryOrSkippingDisposal')
    if collision:
        kind = 'collision'
        expected = 'Expected: Microsoft.Data.SqlClient.SqlException (0x80131904): Native SQL collision probe'
        actual = 'Actual:   System.IO.IOException: connection'
    else:
        match = re.search(r'\(body: "Sql", cleanup: ([0-3]), asynchronous: (False|True)\)$', name)
        gate.require(match is not None, 'Wrong lifetime mutant row')
        mask = int(match[1]); kind = 'diagnostic' if mask == 0 else 'identity'
        expected = ('Expected: typeof(OrcaCore.Providers.SqlServer.Internal.SqlServerWriteLifetime+CleanupDiagnostics)'
                    if mask == 0 else 'Expected: Microsoft.Data.SqlClient.SqlException (0x80131904): Native SQL error for document lifetime selection')
        actual = 'Actual:   null' if mask == 0 else 'Actual:   System.IO.IOException: ' + ('transaction' if mask == 1 else 'connection') + ' cleanup'
    lines = message.splitlines()
    gate.require(lines and lines[0] == ('Assert.IsType() Failure: Value is null' if kind == 'diagnostic' else
                                     'Assert.Same() Failure: Values are not the same instance') and
                 expected in lines and actual in lines, 'Wrong lifetime mutant assertion')
    method = name.split('(')[0].rsplit('.', 1)[1]
    gate.require('OrcaCore.Providers.SqlServer.Tests.SqlServerWriteLifetimeTests.' + method + '(' in stack and
                 re.search(r'SqlServerWriteLifetimeTests\.cs:line ' + str(locations[kind]) + r'(?:\s|$)', stack) is not None,
                 'Wrong lifetime mutant assertion location')
    return {'name': name, 'assertion': kind, 'line': locations[kind]}


def run(args):
    head = git('rev-parse', 'HEAD').decode().strip()
    status = git('status', '--porcelain=v1', '-z', '--untracked-files=all')
    gate.require(head == args.expected_head and (args.prepared or not status), 'Wrong SQL lifetime source target')
    out = args.output.resolve(); out.mkdir(parents=True, exist_ok=False)
    inputs = gate.source_index(); path = gate.ROOT / TARGET; original = path.read_bytes()
    if not args.prepared: gate.require(git('show', 'HEAD:' + TARGET) == original, 'SQL lifetime input differs from HEAD')
    text = original.decode(); gate.require(text.count(NEEDLE) == 1, 'Lifetime policy anchor changed')
    (out / 'source-inputs.json').write_bytes((json.dumps(inputs, indent=2) + '\n').encode())
    prefix, expected = gate.write_lifetime_profile()
    red = {name for name in expected if '(body: "Sql",' in name or 'ExistingDiagnosticSlot_' in name}
    gate.require(len(expected) == 49 and len(red) == 9, 'Lifetime selection changed')
    locations = assertion_lines(); commands = []; results = {}

    def execute(phase, negative=False):
        folder = out / phase; folder.mkdir()
        gate.launch([args.dotnet, 'test', PROJECT, '-c', 'Release', '-warnaserror', '--filter', 'FullyQualifiedName~' + prefix,
                     '--logger', 'trx;LogFileName=results.trx', '--results-directory', folder], phase, folder, commands,
                    timeout=600, expected_exit=1 if negative else 0)
        tree = ET.parse(folder / 'results.trx'); rows = tree.findall('.//t:UnitTestResult', gate.NS)
        counters = tree.find('.//t:Counters', gate.NS).attrib
        gate.require(len(rows) == 49 and {row.attrib['testName'] for row in rows} == expected, 'Wrong lifetime test identities')
        failed = {row.attrib['testName'] for row in rows if row.attrib['outcome'] == 'Failed'}
        gate.require(failed == (red if negative else set()) and
                     all(row.attrib['outcome'] in {'Passed', 'Failed'} for row in rows), 'Wrong lifetime failure set')
        gate.require(set(counters) == gate.COUNTERS and all(int(value) ==
            (49 if key in {'total', 'executed'} else len(failed) if key == 'failed' else 49 - len(failed) if key == 'passed' else 0)
            for key, value in counters.items()), 'Wrong lifetime counters')
        definitions = {unit.attrib['id']: unit for unit in tree.findall('.//t:UnitTest', gate.NS)}
        binary = gate.ROOT / 'tests/OrcaCore.Providers.SqlServer.Tests/bin/Release/net10.0'
        dll = (binary / 'OrcaCore.Providers.SqlServer.Tests.dll').as_posix().lower()
        failures = []
        for row in rows:
            unit = definitions[row.attrib['testId']]; method = unit.find('t:TestMethod', gate.NS)
            owner, _, member = row.attrib['testName'].split('(')[0].rpartition('.')
            gate.require(unit.attrib['name'] == row.attrib['testName'] and method.attrib['className'] == owner and
                         method.attrib['name'] == member and all(value.replace('\\', '/').lower() == dll for value in
                         [unit.attrib['storage'], method.attrib['codeBase']]), 'Wrong lifetime compiled owner')
            if row.attrib['outcome'] == 'Failed': failures.append(validate_mutant_failure(row, locations))
        results[phase] = {'trxSha256': gate.sha(folder / 'results.trx'), 'counters': counters, 'failures': failures,
                          'binaries': {p.name: gate.sha(p) for p in sorted(binary.glob('*.dll'))}}

    execute('before')
    try:
        mutated = text.replace(NEEDLE, 'catch (SqlException) { throw; }')
        path.write_bytes(mutated.encode())
        patch = out / 'source.patch'
        patch.write_bytes(''.join(difflib.unified_diff(text.splitlines(keepends=True), mutated.splitlines(keepends=True),
                                                   'a/' + TARGET, 'b/' + TARGET)).encode())
        gate.require(patch.stat().st_size > 0, 'Empty lifetime source patch')
        subprocess.run(['git', 'apply', '--reverse', '--check', str(patch)], cwd=gate.ROOT, check=True)
        execute('mutant', True)
    finally:
        path.write_bytes(original)
        source_end(head, status, inputs)
        (out / 'restoration.json').write_bytes((json.dumps({'restored': True, 'sha256': gate.sha(path)}) + '\n').encode())
    execute('after'); source_end(head, status, inputs)
    (out / 'results.json').write_bytes((json.dumps({'case': 'P04SqlLifetimePolicy', 'status': 'Passed', 'baseRevision': head,
        'sourceRevision': None if args.prepared else head, 'sourceKind': 'prepared' if args.prepared else 'clean',
        'sourceInputsSha256': gate.sha(out / 'source-inputs.json'), 'testSha256': gate.sha(gate.ROOT / TEST),
        'originalSha256': gate.sha(path), 'patchSha256': gate.sha(out / 'source.patch'), 'records': results,
        'restored': True, 'commands': commands, 'limits': 'Actual server-produced SQL primary with deterministic cleanup probes; not an outage or commit-outcome proof.'}, indent=2) + '\n').encode())
    print(json.dumps({'status': 'Passed', 'positiveFlanks': 98, 'namedRed': 9, 'mutantPassed': 40}))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--expected-head', required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--prepared', action='store_true')
    parser.add_argument('--dotnet', default='dotnet')
    run(parser.parse_args())
