"""P05 compiled provider schedules and named source controls."""
import argparse
import json
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
import provider_fault_qualification as gate

COLD = 'ProducerQueueLoss_ColdHostedSweepAdoptsPersistedPromotion'
RACE = 'StaleAndDuplicateOccurrenceHints_CurrentHintCompetesWithHostedSweep'
HOSTING = 'src/OrcaCore.Durable.Hosting/'
RECOVERY = 'src/OrcaCore.Engine.Durable/Execution/DurableScopedReservationRecovery.cs'
CONTROLS = (
    ('queue', COLD, HOSTING + 'ResourceLeases/SerializedResourceGovernanceAggregate.cs',
     'QueuePromotions(admissions, promoted);', 1, '// P05: omit the local enqueue after committing the promotion.', 'P05.EmittedOwner'),
    ('sweep', COLD, RECOVERY,
     '''var owner = ReadOwner(checkpoint, envelope, obligation);
                if (await TryAdoptAsync(checkpoint, envelope, obligation, owner, processor, clock, cancellationToken)
                        .ConfigureAwait(false)) break;''', 1,
     '_ = ReadOwner(checkpoint, envelope, obligation);', 'P05.ColdSweepAdopted'),
    ('drain', RACE, HOSTING + 'Services/OrcaCoreContinuationPumpHostedService.cs',
     'if (promotionPump is not null)\n            await promotionPump.DrainAsync(value.ContinuationPumpBatchSize, admissionToken, drainToken).ConfigureAwait(false);', 1,
     '_ = promotionPump;', 'P05.CurrentHintProposed'),
    ('stale', RACE, RECOVERY,
     '''var lease = envelope.OwnedObligations.SingleOrDefault(o => o.ObligationId == promoted.ObligationId);
        if (!envelope.InstanceId.Equals(promoted.InstanceId) || lease is null || !IsPendingReservation(lease) ||
            ReadOwner(checkpoint, envelope, lease) != promoted) return;''', 1,
     '''var lease = envelope.OwnedObligations.SingleOrDefault(IsPendingReservation);
        if (!envelope.InstanceId.Equals(promoted.InstanceId) || lease is null) return;
        promoted = ReadOwner(checkpoint, envelope, lease);''', 'P05.StaleHintNoActivation'),
)


def git(*argv):
    return subprocess.check_output(['git', *argv], cwd=gate.ROOT)


def json_write(path, data):
    path.write_text(json.dumps(data, indent=2) + '\n', encoding='utf-8')


def run_tests(dotnet, project, expected, output, negative=None):
    output.mkdir(parents=True, exist_ok=False)
    selector = '|'.join('FullyQualifiedName=' + name.partition('(')[0] for name in sorted(expected))
    settings = [dotnet, 'test', project, '-c', 'Release', '-warnaserror', '--filter', selector]
    commands = []
    listed = gate.launch(settings + ['--list-tests'], 'discovery', output, commands)
    discovered = [line.strip() for line in listed.splitlines()
                  if any(line.strip().startswith(name.partition('(')[0]) for name in expected)]
    gate.require(len(discovered) == len(expected) and set(discovered) == expected,
                 'Unexpected compiled tests: ' + repr(discovered))
    gate.launch(settings + ['--no-build', '--logger', 'trx;LogFileName=results.trx', '--results-directory', output],
                'execution', output, commands, expected_exit=1 if negative else 0)
    path = output / 'results.trx'
    tree = ET.parse(path)
    counters = tree.find('.//t:Counters', gate.NS).attrib
    field = 'failed' if negative else 'passed'
    gate.require(set(counters) == gate.COUNTERS and all(int(value) == (len(expected) if key in
                 {'total', 'executed', field} else 0) for key, value in counters.items()), 'Unexpected TRX counters')
    rows = tree.findall('.//t:UnitTestResult', gate.NS)
    gate.require(len(rows) == len(expected) and {row.attrib['testName'] for row in rows} == expected,
                 'Unexpected TRX tests')
    definitions = {unit.attrib['id']: unit.find('t:TestMethod', gate.NS)
                   for unit in tree.findall('.//t:UnitTest', gate.NS)}
    for row in rows:
        owner, test = row.attrib['testName'].partition('(')[0].rsplit('.', 1)
        method = definitions[row.attrib['testId']]
        gate.require(method.attrib['className'] == owner and method.attrib['name'] == test,
                     'Wrong compiled test owner')
        gate.require(row.attrib['outcome'] == ('Failed' if negative else 'Passed'), 'Unexpected TRX outcome')
        if negative:
            validate_failure(row, negative)
    project_file = gate.ROOT / project
    assembly = project_file.parent / "bin" / "Release" / "net10.0" / (project_file.stem + ".dll")
    return {'tests': sorted(expected), 'trxSha256': gate.sha(path), 'assemblySha256': gate.sha(assembly),
            'counters': counters}


def validate_failure(row, discriminator):
    message = row.findtext('t:Output/t:ErrorInfo/t:Message', namespaces=gate.NS) or ''
    stack = row.findtext('t:Output/t:ErrorInfo/t:StackTrace', namespaces=gate.NS) or ''
    gate.require(discriminator in message and 'PromotionRecoveryCertification.' in stack, 'Wrong failure: ' + message)
    stdout = row.findtext('t:Output/t:StdOut', namespaces=gate.NS) or ''
    trace = [json.loads(line.strip()) for line in stdout.splitlines() if line.strip().startswith('{"phase":')]
    cuts = {(item['phase'], item['data'].get('root')) for item in trace}
    starts = [(item['data']['root'], item['data']['data']['service']) for item in trace if item['phase'] == 'service-start']
    stops = [(item['data']['root'], item['data']['data']['service']) for item in trace if item['phase'] == 'service-stop']
    gate.require(starts and sorted(starts) == sorted(stops), 'P05 unjoined service roots')
    required = {
        'P05.EmittedOwner': ('promotion-applied', 'producer'),
        'P05.ColdSweepAdopted': ('sweep-completed', 'cold-sweep'),
        'P05.CurrentHintProposed': ('inbox-discovered', 'current-hint'),
        'P05.StaleHintNoActivation': ('replay-drained', 'stale-hint'),
    }
    gate.require(required[discriminator] in cuts, 'Missing completed cut for ' + discriminator)
    if discriminator == 'P05.ColdSweepAdopted':
        emitted = [item['data']['data'] for item in trace if item['phase'] == 'emitted-hint' and item['data']['root'] == 'producer']
        gate.require(len(emitted) == 1, 'P05 cold omission lacks emitted durable owner')
        instance = emitted[0]['InstanceId']
        reads = [item['data']['data'] for item in trace if item['phase'] == 'checkpoint-read' and item['data']['root'] == 'cold-sweep']
        proposals = [item for item in trace if item['phase'] == 'acquisition-proposal' and item['data']['root'] == 'cold-sweep']
        gate.require(any(read['id'] == instance for read in reads) and not proposals and
                     ('promotion-applied', 'producer') in cuts, 'P05 cold omission lacks target read or made a proposal')
    if discriminator == 'P05.StaleHintNoActivation':
        gate.require(('acquisition-proposal', 'stale-hint') in cuts, 'No wrong adoption observed')


def profile(args):
    assembly = f'OrcaCore.Providers.{args.provider}.Tests'
    project = f'tests/{assembly}/{assembly}.csproj'
    prefix = '.'.join((assembly, args.provider + 'PromotionRecoveryTests')) + '.'
    return assembly, project, prefix


def all_rows(args):
    _, project, prefix = profile(args)
    expected = {prefix + COLD, prefix + RACE}
    flank = f'OrcaCore.Providers.{args.provider}.Tests.{args.provider}ProviderCertificationTests'
    expected |= {flank + '.PromotedReservation_WakesDrainedSuccessor'
                 + f'(resize: {resize}, cancelBeforeAdoption: {cancel})'
                 for resize, cancel in [(False, False), (True, False), (False, True)]}
    report = {'native': run_tests(args.dotnet, project, expected, args.output / 'positive')}
    if args.provider == 'PostgreSql':
        shared = 'OrcaCore.ProviderCertification'
        before = shared + '.NormalReleaseHostedWakeTests.Promotion_WakesDrainedSuccessorThroughHostedContinuationPump'
        report['normal'] = run_tests(args.dotnet, f'tests/{shared}/{shared}.csproj',
                                     {before + f'(promotion: "{item}")' for item in ('release', 'resize', 'confirm-stop')},
                                     args.output / 'normal')
    return report


def source_controls(args, inputs):
    _, project, prefix = profile(args)
    results = {}
    for name, test, target, needle, count, replacement, discriminator in CONTROLS:
        folder = args.output / name
        path = gate.ROOT / target
        original = path.read_bytes()
        gate.require(git('show', 'HEAD:' + target) == original, 'Product input differs from HEAD: ' + target)
        text = original.decode('utf-8')
        gate.require(text.count(needle) == count, 'Mutation anchor changed: ' + name)
        mutated = text.replace(needle, replacement)
        expected = {prefix + test}
        before = run_tests(args.dotnet, project, expected, folder / 'before')
        try:
            path.write_bytes(mutated.encode())
            patch = folder / 'source.patch'
            patch.write_bytes(git('diff', '--binary', '--', target))
            gate.require(patch.stat().st_size > 0, 'Empty product patch')
            subprocess.run(['git', 'apply', '--reverse', '--check', patch], cwd=gate.ROOT, check=True)
            negative = run_tests(args.dotnet, project, expected, folder / 'mutant', discriminator)
        finally:
            path.write_bytes(original)
        gate.require(gate.source_index() == inputs, 'Source restoration drift')
        after = run_tests(args.dotnet, project, expected, folder / 'after')
        results[name] = {'before': before, 'mutant': negative, 'after': after, 'discriminator': discriminator,
                         'target': target, 'patchSha256': gate.sha(patch), 'restoredSha256': gate.sha(path)}
        print(f'{args.provider} {name}: named failure and passing flanks', flush=True)
    return results


def main(args):
    head = git('rev-parse', 'HEAD').decode().strip()
    status = git('status', '--porcelain=v1', '-z', '--untracked-files=all')
    gate.require(args.expected_head == head, 'Unexpected checkout revision')
    gate.require(args.prepared or not status, 'Clean source required')
    gate.require(not args.output.exists(), 'Output directory already exists')
    args.output = args.output.resolve()
    inputs = gate.source_index()
    args.output.mkdir(parents=True)
    manifest = args.output / 'source-inputs.json'
    json_write(manifest, inputs)
    report = all_rows(args)
    report['sourceControls'] = source_controls(args, inputs)
    gate.require(head == git('rev-parse', 'HEAD').decode().strip() and
                 status == git('status', '--porcelain=v1', '-z', '--untracked-files=all') and
                 inputs == gate.source_index(), 'Qualification changed the source')
    json_write(args.output / 'results.json', dict(case='P05', provider=args.provider, baseRevision=head,
               sourceRevision=None if args.prepared else head, kind='prepared' if args.prepared else 'clean',
               sourceInputsSha256=gate.sha(manifest), **report))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--provider', choices=('PostgreSql', 'SqlServer'), required=True)
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--expected-head', required=True)
    parser.add_argument('--prepared', action='store_true')
    main(parser.parse_args())
