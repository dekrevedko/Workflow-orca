"""Four supplemental D07 controls; run sequentially in a clean, isolated checkout."""
from pathlib import Path
import argparse
import hashlib
import json
import subprocess
import xml.etree.ElementTree as ET

parser = argparse.ArgumentParser()
parser.add_argument('--output', required=True)
args = parser.parse_args()
repo = Path(__file__).resolve().parents[5]
output = Path(args.output).resolve()

def git(*arguments, data=None):
    return subprocess.run(['git', *arguments], cwd=repo, input=data, stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=True).stdout

def sha(data):
    return hashlib.sha256(data).hexdigest()

def write(path, value):
    path.write_text(json.dumps(value, indent=2) + '\n', encoding='utf-8')

if git('status', '--porcelain=v1', '-z'):
    raise RuntimeError('A clean isolated source checkout is required')
source = git('rev-parse', 'HEAD').decode().strip()
tree = git('rev-parse', 'HEAD^{tree}').decode().strip()
output.mkdir(parents=True, exist_ok=False)
test_path = 'tests/OrcaCore.Engine.Ephemeral.Tests/Execution/ContinuationCommitTests.cs'
prefix = 'OrcaCore.Engine.Ephemeral.Tests.Execution.ContinuationCommitTests.CancellationAfterTimerProgress_DoesNotRestoreTheDischargedTimerBeforeTerminalCommit'
names = {prefix + '(hostGate: False)', prefix + '(hostGate: True)'}
counter_keys = set('total executed passed failed error timeout aborted inconclusive passedButRunAborted notRunnable notExecuted disconnected warning completed inProgress pending'.split())
base = 'src/OrcaCore.Engine.Ephemeral/'
adapter = 'Execution/InMemoryExecutionStateAdapter.cs'
callbacks = 'Execution/InMemoryExecutionStateAdapter.Callbacks.cs'
workflow = 'Execution/WorkflowInstance.cs'

# The reader now checks a logical request both on callback return and again
# before dispatch. A single removed check can leave an equivalent program.
def omit_callback_election(call, only_fault=False):
    predicate = 'if (!lifetime.IsTerminal && instance.IsCancellationRequested)'
    guard = '(!skipElection || physical.IsCompletedSuccessfully)' if only_fault else '!skipElection'
    return [
        (callbacks, 'Func<TState, TResult> evaluate)', 'Func<TState, TResult> evaluate, bool skipElection = false)'),
        (callbacks, predicate, predicate[:-1] + ' && ' + guard + ')'),
        (adapter, call + ').ConfigureAwait(false);', call + ', skipElection: true).ConfigureAwait(false);'),
    ]

end_call = 'return (projectedOutput, instruction.ResolveOutcome(copy));\n                        }'
cases = [
    ('ignore-logical-request', [
        *omit_callback_election('did not return a Boolean value.")'),
        (adapter, '            if (instance.IsCancellationRequested) return;', ''),
        (adapter, 'if (instance.IsCancellationRequested || instance.Lifetime.IsTerminal ||',
                  'if (instance.Lifetime.IsTerminal ||'),
    ], ['Expected following to be 0', 'found 1']),
    ('allow-business-completion', [
        *omit_callback_election(end_call),
        (workflow, 'if (LifecycleMachine.TerminalStatuses.Contains(Status) || IsCancellationRequested) return;',
                   'if (LifecycleMachine.TerminalStatuses.Contains(Status)) return;'),
    ], ['Assert.Throws() Failure', 'No exception was thrown', 'WorkflowOutputUnavailableException']),
    ('allow-business-failure', [
        *omit_callback_election(end_call, only_fault=True),
        (workflow, '            if (IsCancellationRequested) return;', ''),
    ], ['WorkflowInstanceStatus.Cancelled', 'WorkflowInstanceStatus.Failed']),
    ('apply-cancel-after-terminal', [
        ('EphemeralWorkflowEngine.cs', 'InstanceDecisionOrder.Elect(instance.Lifetime.IsTerminal,',
         'InstanceDecisionOrder.Elect(false,'),
    ], ["WorkflowLifecycleException", "Lifecycle trigger 'Cancel'", "status 'Terminated'"]),
]
inputs = sorted({test_path, *[base + edit[0] for _, edits, _ in cases for edit in edits]})
record = dict(status='incomplete', sourceRevision=source, sourceTree=tree, controlCount=4,
              scope='four D07 cancellation controls, separate from the forty durable controls',
              sourceInputs=[dict(path=p, sha256=sha((repo/p).read_bytes())) for p in inputs],
              runnerSha256=sha(Path(__file__).read_bytes()), records=[], error=None)

def run(name, expected_failure, markers=()):
    folder = output/name
    folder.mkdir(exist_ok=True)
    command = ['dotnet', 'test', 'tests/OrcaCore.Engine.Ephemeral.Tests', '-c', 'Release',
               '--filter', 'FullyQualifiedName~' + prefix, '--logger', 'trx;LogFileName=result.trx',
               '--results-directory', str(folder), '--nologo']
    with (folder/'test.log').open('wb') as log:
        native = subprocess.run(command, cwd=repo, stdout=log, stderr=subprocess.STDOUT, timeout=300)
    xml = ET.parse(folder/'result.trx')
    summaries = xml.findall('./{*}ResultSummary')
    if len(summaries) != 1 or summaries[0].get('outcome') != ('Failed' if expected_failure else 'Completed'):
        raise RuntimeError('Wrong or duplicated native summary: ' + name)
    counters = summaries[0].findall('./{*}Counters')
    if len(counters) != 1 or set(counters[0].attrib) != counter_keys:
        raise RuntimeError('Wrong native counter schema: ' + name)
    counts = {key: int(value) for key, value in counters[0].attrib.items()}
    wanted = {key: 0 for key in counter_keys}
    wanted.update(total=2, executed=2, passed=1 if expected_failure else 2, failed=1 if expected_failure else 0)
    rows = xml.findall('./{*}Results/{*}UnitTestResult')
    if counts != wanted or len(rows) != 2 or {row.get('testName') for row in rows} != names:
        raise RuntimeError('Unknown, missing, duplicated, skipped or empty native test rows: ' + name)
    if native.returncode != (1 if expected_failure else 0):
        raise RuntimeError('Wrong native exit: ' + name)
    failures = [row for row in rows if row.get('outcome') != 'Passed']
    message = None
    if expected_failure:
        if len(failures) != 1 or failures[0].get('outcome') != 'Failed' or failures[0].get('testName') != prefix + '(hostGate: False)':
            raise RuntimeError('Wrong assertion owner: ' + name)
        message = failures[0].find('./{*}Output/{*}ErrorInfo/{*}Message').text or ''
        stack = failures[0].find('./{*}Output/{*}ErrorInfo/{*}StackTrace').text or ''
        owner = {
            'ignore-logical-request': 'ContinuationCommitTests.CancellationAfterTimerProgress_DoesNotRestoreTheDischargedTimerBeforeTerminalCommit',
            'allow-business-completion': 'ContinuationCommitTests.AssertCancellationDuringFinalSelector',
            'allow-business-failure': 'ContinuationCommitTests.AssertCancellationDuringFinalSelector',
            'apply-cancel-after-terminal': 'ContinuationCommitTests.AssertEarlierTerminalPreservesAcceptedRequest',
        }[name]
        if owner not in stack:
            raise RuntimeError('Wrong intended stack owner: ' + name)
        if not all(marker in message for marker in markers) or 'TimeoutException' in message:
            raise RuntimeError('Did not reach the exact intended assertion: ' + name + ': ' + message)
    elif failures:
        raise RuntimeError('Positive flank contains a non-passing row')
    result = dict(name=name, nativeExit=native.returncode, counters=counts, failure=message,
                  trxSha256=sha((folder/'result.trx').read_bytes()), command=command)
    return result

try:
    record['records'].append(run('positive-before', False))
    for name, edits, markers in cases:
        paths = sorted({base + relative for relative, _, _ in edits})
        before = {path: (repo/path).read_bytes() for path in paths}
        after = dict(before)
        for relative, old, new in edits:
            path = base + relative
            if before[path].startswith(b'\xef\xbb\xbf') or b'\r' in before[path]:
                raise RuntimeError('Mutation inputs must retain reviewed UTF-8/LF bytes')
            text = after[path].decode('utf-8')
            if text.count(old) != 1:
                raise RuntimeError(f'Mutation anchor drift: {name} {path} {old}')
            after[path] = text.replace(old, new).encode('utf-8')
        folder = output/name
        folder.mkdir()
        try:
            for path in paths:
                if before[path] == after[path]:
                    raise RuntimeError('Empty source mutation for ' + path)
                (repo/path).write_bytes(after[path])
            patch = git('diff', '--binary', 'HEAD', '--', *paths)
            if not patch:
                raise RuntimeError('Empty source mutation')
            (folder/'source.patch').write_bytes(patch)
            reverse = subprocess.run(['git', 'apply', '--reverse', '--check', '-'], input=patch,
                                     cwd=repo, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            (folder/'patch-check.log').write_bytes(reverse.stdout)
            if reverse.returncode:
                raise RuntimeError('Native patch reverse check failed')
            result = run(name, True, markers)
            result.update(files=[dict(path=p, beforeSha256=sha(before[p]), afterSha256=sha(after[p])) for p in paths],
                          patchSha256=sha(patch))
            write(folder/'result.json', result)
            record['records'].append(result)
            print(name + ': exact intended failure and adjacent host pass', flush=True)
        finally:
            for path in paths:
                (repo/path).write_bytes(before[path])
            if any((repo/p).read_bytes() != before[p] for p in paths):
                raise RuntimeError('Source byte restoration failed')
    record['records'].append(run('positive-after', False))
    if git('status', '--porcelain=v1', '-z') or git('rev-parse', 'HEAD').decode().strip() != source:
        raise RuntimeError('Qualification source drift')
    record['status'] = 'passed'
except Exception as error:
    record['error'] = str(error)
    raise
finally:
    write(output/'qualification.json', record)
