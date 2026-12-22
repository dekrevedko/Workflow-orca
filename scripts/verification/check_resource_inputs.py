"""Report all stale R01 through R07 runtime inputs before starting native qualification.

Run python -B scripts/verification/check_resource_inputs.py from any directory.
This read-only diagnostic uses the working tree, including pending changes. The
individual lanes still require their own checks against a clean reviewed commit.
"""

from collections import defaultdict
from hashlib import sha256
import json
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[2]
COVERAGE = Path('verification/tla/resource-coverage')
SCRIPTS = Path('scripts/verification')
CASES = ('admission', 'resize', 'ownership', 'wake', 'settlement', 'confirmation', 'management')


def script_pins(number, name):
    """Yield (reviewed file, script that authenticates it) in dependency order."""
    inventory = COVERAGE / f'R{number:02}-runtime-inventory.json'
    controls = SCRIPTS / f'test_resource_{name}_controls.py'
    runner = SCRIPTS / (f'Invoke-Resource{name.title()}Qualification.ps1' if number < 5
                        else f'test_resource_{name}_qualification.py')
    if number < 7:
        yield inventory, controls
        if number >= 3:
            yield controls, runner
    yield inventory, runner
    if number == 7:
        # The management controls import the runtime identity from the runner.
        yield runner, controls


def check(root):
    errors = []
    drift = defaultdict(list)
    digests = {}

    def digest(path):
        if path not in digests:
            try:
                digests[path] = sha256((root / path).read_bytes()).hexdigest()
            except OSError as error:
                errors.append(f'{path}: {error}')
                digests[path] = None
        return digests[path]

    for number, name in enumerate(CASES, 1):
        case = f'R{number:02}'
        inventory = COVERAGE / f'{case}-runtime-inventory.json'
        try:
            registry = json.loads((root / inventory).read_bytes())
            if registry['case'] != case or registry['schemaVersion'] != 1:
                errors.append(f'{inventory}: unexpected case or schema')
            seen = set()
            for row in registry['sourceInputs'] + registry.get('bookkeepingInputs', []):
                path = row['path']
                if path in seen:
                    errors.append(f'{case}: duplicate input {path}')
                seen.add(path)
                actual = digest(path)
                if actual != row['sha256']:
                    drift[(path, row['sha256'], actual)].append(case)
        except (OSError, ValueError, KeyError, TypeError) as error:
            errors.append(f'{inventory}: {error}')

        for source, script in script_pins(number, name):
            expected = digest(source)
            if expected is None:
                continue
            try:
                text = (root / script).read_text(encoding='utf-8-sig')
                if text.count(f"'{expected}'") != 1:
                    errors.append(f'{case}: {script} must pin {source} exactly once ({expected})')
            except OSError as error:
                errors.append(f'{script}: {error}')

    for (path, expected, actual), cases in sorted(drift.items()):
        errors.append(f'{",".join(cases)}: {path} expected {expected}, found {actual or "missing"}')
    return errors


if __name__ == '__main__':
    problems = check(ROOT)
    if problems:
        print('\n'.join(problems), file=sys.stderr)
        sys.exit(1)
    print('R01-R07 runtime inputs and script pins match.')
