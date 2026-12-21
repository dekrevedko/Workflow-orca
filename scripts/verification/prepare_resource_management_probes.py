"""Build R07's distinct historical writers and isolated current protocol probe."""
if not __debug__:
    raise RuntimeError('Qualification requires enabled assertions.')
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import argparse, hashlib, json, os, re, subprocess, uuid, zipfile

ROOT = Path(__file__).resolve().parents[2]
OLD_RESIZE = 'c869b408429773b4b6ecf8d1d3273a2ac5115b75'
OLD_PROTOCOL = '58725195c991c3c86ddf8d193e35181d8c8414f4'
PROBES = 'verification/tla/resource-coverage/probes/R07'


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def git(*args):
    return subprocess.check_output(['git', '-c', 'core.longpaths=true', *args], cwd=ROOT)


def native(arguments, log):
    with log.open('wb') as output:
        code = subprocess.run(arguments, cwd=ROOT, stdout=output, stderr=subprocess.STDOUT, timeout=600).returncode
    log.with_suffix(log.suffix + '.exit').write_text(str(code) + '\n', newline='\n')
    assert code == 0, (arguments, code, str(log))


def capture_tree(revision, target):
    """Rehash every blob, retaining every path, including declared model inputs."""
    entries = []
    for row in git('ls-tree', '-r', '-z', revision).split(b'\0'):
        if row:
            meta, path = row.split(b'\t', 1); mode, kind, oid = meta.decode().split()
            assert kind == 'blob'; entries.append((path.decode(), oid))
    assert entries and len({path for path, _ in entries}) == len(entries)
    objects = sorted({oid for _, oid in entries})
    data = subprocess.check_output(['git', 'cat-file', '--batch'], cwd=ROOT, input=('\n'.join(objects) + '\n').encode())
    hashes = {}; position = 0
    for oid in objects:
        end = data.index(b'\n', position); actual, kind, length = data[position:end].decode().split(); size = int(length)
        blob = data[end + 1:end + 1 + size]
        assert actual == oid and kind == 'blob' and len(blob) == size
        assert hashlib.sha1(b'blob ' + str(size).encode() + b'\0' + blob).hexdigest() == oid
        hashes[oid] = (size, hashlib.sha256(blob).hexdigest()); position = end + size + 2
    assert position == len(data)
    target.write_text(''.join(json.dumps({'path': path, 'gitBlob': oid, 'bytes': hashes[oid][0], 'sha256': hashes[oid][1]},
        separators=(',', ':')) + '\n' for path, oid in entries), newline='\n')
    return {'revision': revision, 'paths': len(entries), 'distinctBlobs': len(objects), 'index': str(target), 'sha256': sha(target)}


def build_probes(output):
    """Caller owns the current-source freeze; this function records build facts."""
    assert Path.cwd().resolve() == ROOT
    output = Path(output).resolve()
    assert output.is_relative_to(ROOT / '.codex-run'), 'Use a fresh ignored .codex-run directory.'
    output.mkdir(parents=True, exist_ok=False)
    native(['dotnet', '--version'], output / 'sdk.log')
    sdk = (output / 'sdk.log').read_text().strip()
    policy = json.loads((ROOT / 'global.json').read_text())['sdk']
    requested, selected = tuple(map(int, policy['version'].split('.'))), tuple(map(int, sdk.split('.')))
    assert selected == requested or (policy.get('rollForward') == 'latestFeature' and selected[:2] == requested[:2] and selected >= requested)
    result = {'sdk': sdk, 'sdkPolicy': policy, 'globalJsonSha256': sha(ROOT / 'global.json'),
        'sourceRevision': git('rev-parse', 'HEAD').decode().strip(),
        'sourceTree': git('rev-parse', 'HEAD^{tree}').decode().strip(),
        'sourceClean': not bool(git('status', '--porcelain=v1', '-z')), 'historical': {}, 'probes': {}}
    for role, revision, project in [
        ('resize', OLD_RESIZE, 'OrcaCore.Durable.Hosting'),
        ('protocol', OLD_PROTOCOL, 'OrcaCore.Runtime.Protocol')]:
        directory = output / ('old-' + role)
        native(['git', '-c', 'core.longpaths=true', 'worktree', 'add', '--detach', str(directory), revision], output / (role + '-worktree.log'))
        assert git('-C', str(directory), 'rev-parse', 'HEAD').decode().strip() == revision
        assert not git('-C', str(directory), 'status', '--porcelain=v1', '-z')
        native(['dotnet', 'build', str(directory / ('src/' + project + '/' + project + '.csproj')),
            '-c', 'Release', '-warnaserror', '--no-incremental'], output / (role + '-build.log'))
        binary = directory / ('src/' + project + '/bin/Release/net10.0')
        names = ['OrcaCore.Durable.Hosting', 'OrcaCore.Engine.Durable'] if role == 'resize' else ['OrcaCore.Runtime.Protocol', 'OrcaCore']
        artifacts = [{'path': str(binary / (name + '.dll')), 'sha256': sha(binary / (name + '.dll'))} for name in names]
        assert not git('-C', str(directory), 'status', '--porcelain=v1', '-z')
        result['historical'][role] = {'revision': revision, 'tree': git('-C', str(directory), 'rev-parse', 'HEAD^{tree}').decode().strip(),
            'source': capture_tree(revision, output / (role + '-source-blobs.jsonl')), 'directory': str(binary), 'assemblies': artifacts}
    native(['dotnet', 'build', 'src/OrcaCore.Runtime.Protocol/OrcaCore.Runtime.Protocol.csproj',
        '-c', 'Release', '-warnaserror', '--no-incremental'], output / 'current-protocol-build.log')
    for role, reference in [('OldProtocol', Path(result['historical']['protocol']['directory'])),
                            ('CurrentProtocol', ROOT / 'src/OrcaCore.Runtime.Protocol/bin/Release/net10.0')]:
        project = ROOT / PROBES / role / (role + '.csproj')
        native(['dotnet', 'build', str(project), '-c', 'Release', '-warnaserror', '--no-incremental',
            '-p:ProtocolAssemblyDirectory=' + str(reference)], output / (role + '-build.log'))
        binary = project.parent / 'bin/Release/net10.0'
        for name in ['OrcaCore.Runtime.Protocol', 'OrcaCore']:
            assert (binary / (name + '.dll')).read_bytes() == (reference / (name + '.dll')).read_bytes()
        result['probes'][role] = {'path': str(binary / (role + '.dll')), 'sha256': sha(binary / (role + '.dll')),
            'sources': [{'path': str(p.relative_to(ROOT)), 'sha256': sha(p)} for p in [project, project.parent / 'Program.cs']],
            'assemblies': [{'path': str(binary / (name + '.dll')), 'sha256': sha(binary / (name + '.dll'))}
                for name in ['OrcaCore.Runtime.Protocol', 'OrcaCore']]}
    # Read PE metadata without loading the inspected assemblies into the checker.
    artifacts = [a for role in result['historical'].values() for a in role['assemblies']]
    artifacts += [a for role in result['probes'].values() for a in [role, *role['assemblies']]]
    paths = list(dict.fromkeys(a['path'] for a in artifacts))
    native(['dotnet', result['probes']['CurrentProtocol']['path'], '--inspect', *paths], output / 'pe-identities.json')
    identities = json.loads((output / 'pe-identities.json').read_text())
    assert len(identities) == len(paths) == len({Path(a['path']).resolve() for a in identities})
    for artifact in artifacts:
        identity = next(a for a in identities if Path(a['path']).resolve() == Path(artifact['path']).resolve())
        assert identity['sha256'] == artifact['sha256'] == sha(Path(artifact['path'])) and uuid.UUID(identity['mvid']).int != 0
        artifact['mvid'] = identity['mvid']
    (output / 'build-receipt.json').write_text(json.dumps(result, indent=2) + '\n', newline='\n')
    return result


def validate_invocation(directory, builds, role, *, expected_input=None, expected_native=None):
    """Bind an observed child launch and its loaded DLLs to the trusted build."""
    directory = Path(directory)
    launch = json.loads((directory / 'worker.launch.json').read_text())
    proof = json.loads((directory / 'worker.stdout.json').read_text())
    assert (directory / 'worker.exit').read_text().strip() == '0'
    assert type(launch['workerPid']) is int and type(launch['controllerPid']) is int
    assert launch['workerPid'] > 0 and launch['controllerPid'] > 0 and launch['workerPid'] != launch['controllerPid']
    assert proof['workerPid'] == launch['workerPid'] and proof['nonce'] == launch['nonce'], '[R07.ProbeChildIdentity]'
    assert uuid.UUID(hex=launch['nonce']).hex == launch['nonce']
    worker = builds['probes'][role]
    assert Path(launch['workerPath']).resolve() == Path(proof['worker']['path']).resolve() == Path(worker['path']).resolve()
    assert launch['workerSha256'] == proof['worker']['sha256'] == worker['sha256'] == sha(Path(worker['path'])), '[R07.ProbeWorkerBuild]'
    assert proof['worker']['mvid'] == worker['mvid'], '[R07.ProbeWorkerMvid]'
    protocol = next(a for a in worker['assemblies'] if Path(a['path']).name == 'OrcaCore.Runtime.Protocol.dll')
    assert Path(proof['path']).resolve() == Path(protocol['path']).resolve()
    assert proof['sha256'] == protocol['sha256'] == sha(Path(protocol['path'])), '[R07.ProbeProtocolBuild]'
    assert proof['mvid'] == protocol['mvid'], '[R07.ProbeProtocolMvid]'
    input_path = directory / 'new-Q.json' if role == 'OldProtocol' else Path(expected_input)
    output_path = directory / ('old-rewritten-Q.json' if role == 'OldProtocol' else 'roundtrip.json')
    assert Path(launch['input']).resolve() == input_path.resolve(), '[R07.ProbeInputStage]'
    assert Path(launch['output']).resolve() == output_path.resolve(), '[R07.ProbeOutputStage]'
    assert proof['inputSha256'] == sha(Path(launch['input']))
    assert proof['outputSha256'] == sha(Path(launch['output'])), '[R07.ProbeOutputDigest]'
    for source in worker['sources']:
        assert sha(ROOT / source['path']) == source['sha256']
    if role == 'OldProtocol':
        assert expected_native is not None and type(expected_native['W']) is int and expected_native['W'] > 0
        assert expected_native['outputW'] == expected_native['W'] + 1
        assert proof['inputSha256'] == expected_native['inputSha256'], '[R07.ProbeNativeInput]'
        assert proof['outputSha256'] == expected_native['outputSha256'], '[R07.ProbeNativeOutput]'
        assert proof['memberAbsent'] is True
        trusted = next(a for a in builds['historical']['protocol']['assemblies'] if Path(a['path']).name == 'OrcaCore.Runtime.Protocol.dll')
        assert builds['historical']['protocol']['revision'] == OLD_PROTOCOL and trusted['sha256'] == proof['sha256']
        expected = json.loads(Path(launch['input']).read_bytes())
        assert expected['instanceId'] == proof['InstanceId'] == expected_native['Owner'], '[R07.ProbeNativeOwner]'
        target = [p for p in expected['ownedObligations'] if p.get('protectionToken') == expected_native['token']]
        assert len(target) == 1 and target[0]['leasePhase'] == 'Quarantined' and target[0]['leaseQuarantinedAt'] == expected_native['entryAt'], '[R07.ProbeNativeLease]'
        # The pinned writer predates plan, wait and protected execution binding.
        # This fixture contains just one quarantined lease, never a wait.
        lease, = expected['ownedObligations']
        assert re.fullmatch('[0-9a-f]{64}', expected['planBinding'].pop('contractDigest'))
        assert re.fullmatch('[0-9a-f]{64}', expected['planBinding'].pop('protectedPolicyDigest'))
        assert lease.pop('dependentFiberId') == lease['fiberId'] and lease.pop('dependentScopeId') == lease['scopeId']
        effects = lease.pop('protectedEffects')
        observation, = effects['observations']
        assert observation['verdict'] == 'Uncertain' and effects['pendingExternalWork'] == []
        assert lease.pop('payloadSchemaDigest') is None and lease.pop('waitProofDigest') is None
        assert lease.pop('leaseQuarantinedAt') == expected_native['entryAt']
        assert json.loads(Path(launch['output']).read_bytes()) == expected, '[R07.ExactHistoricalLease]'
    else:
        assert role == 'CurrentProtocol' and proof['memberPresent'] is True
        assert Path(launch['preciseOutput']).resolve() == (directory / 'precise-roundtrip.json').resolve(), '[R07.ProbePreciseStage]'
        assert proof['preciseOutputSha256'] == sha(directory / 'precise-roundtrip.json')
    return {'directory': str(directory), 'launchSha256': sha(directory / 'worker.launch.json'),
        'stdoutSha256': sha(directory / 'worker.stdout.json'), 'workerPid': launch['workerPid'], 'nonce': launch['nonce'],
        'workerSha256': worker['sha256'], 'protocolSha256': proof['sha256'], 'inputSha256': proof['inputSha256'],
        'outputSha256': proof['outputSha256']}


def current_wire_roundtrips(builds, native_old_directory, output):
    """Three separate current-reader checks; not additional native provider rows."""
    output = Path(output); output.mkdir(parents=True, exist_ok=False)
    archive = ROOT / 'verification/tla/resource-coverage/R07-quarantine-age-implementation-evidence.zip'
    assert sha(archive) == 'bc31df58afcea0401e38517c4883326dd32fa49ce88973434ff62ffe8ed3dc77'
    member = '.codex-run/resource-coverage/R07-age-old-protocol/genuine-old-Q.json'
    with zipfile.ZipFile(archive) as packet:
        manifest = json.loads(packet.read('manifest.json'))
        row = next(p for p in manifest['files'] if p['path'] == member)
        old_input = packet.read(member)
        assert len(old_input) == row['bytes'] and hashlib.sha256(old_input).hexdigest() == row['sha256']
    genuine = output / 'genuine-historical-Q.json'; genuine.write_bytes(old_input)
    worker = builds['probes']['CurrentProtocol']; results = []
    for name, input_path, expected in [
        ('genuine-old-missing', genuine, 'null'),
        ('current-populated', Path(native_old_directory) / 'new-Q.json', '2030-01-01T00:00:30+00:00'),
        ('old-rewritten', Path(native_old_directory) / 'old-rewritten-Q.json', 'null')]:
        cell = output / name; cell.mkdir(); nonce = uuid.uuid4().hex
        target = cell / 'roundtrip.json'; precise = cell / 'precise-roundtrip.json'
        args = ['dotnet', worker['path'], str(input_path), expected, nonce, str(target), str(precise)]
        with (cell / 'worker.stdout.json').open('wb') as stdout, (cell / 'worker.stderr.log').open('wb') as stderr:
            process = subprocess.Popen(args, cwd=ROOT, stdout=stdout, stderr=stderr)
            try:
                launch = {'workerPath': worker['path'], 'workerSha256': worker['sha256'], 'workerPid': process.pid,
                    'controllerPid': os.getpid(), 'nonce': nonce, 'input': str(input_path), 'output': str(target), 'preciseOutput': str(precise)}
                (cell / 'worker.launch.json').write_text(json.dumps(launch, indent=2) + '\n', newline='\n')
                code = process.wait(timeout=60)
            finally:
                if process.poll() is None:
                    process.kill(); process.wait(timeout=10)
        (cell / 'worker.exit').write_text(str(code) + '\n', newline='\n'); assert code == 0
        receipt = validate_invocation(cell, builds, 'CurrentProtocol', expected_input=input_path)
        assert Path(launch['preciseOutput']).resolve() == precise.resolve()
        proof = json.loads((cell / 'worker.stdout.json').read_text())
        original, actual, precise_value = [json.loads(p.read_bytes()) for p in [input_path, target, precise]]
        if name in ('genuine-old-missing', 'old-rewritten'):
            # The current writer emits explicit nulls for these three fields on
            # unbound legacy frames. It must not invent any proof or timestamp.
            lease, = original['ownedObligations']
            assert 'contractDigest' not in original['planBinding']
            assert 'payloadSchemaDigest' not in lease and 'waitProofDigest' not in lease
            original['planBinding']['contractDigest'] = None
            lease.update(payloadSchemaDigest=None, waitProofDigest=None)
        assert actual == original
        rows = [p for p in actual['ownedObligations'] if p['protectionToken'] == proof['ProtectionToken']]
        assert len(rows) == 1
        assert rows[0].get('leaseQuarantinedAt') == (None if expected == 'null' else expected)
        if expected == 'null':
            assert 'leaseQuarantinedAt' not in rows[0] and proof['expected'] is None
        else:
            assert proof['expected'] == expected
        assert proof['preciseTicks'] == proof['roundtripTicks'] == 640634547061234567
        assert proof['preciseOffsetTicks'] == proof['roundtripOffsetTicks'] == 198000000000
        assert proof['preciseOutputSha256'] == sha(precise)
        for obligation in original['ownedObligations']:
            if obligation['protectionToken'] == proof['ProtectionToken']:
                obligation['leaseQuarantinedAt'] = '2031-02-03T04:05:06.1234567+05:30'
        assert precise_value == original
        results.append({'case': name, **receipt})
    (output / 'results.json').write_text(json.dumps({'rows': results, 'historicalFixture': {
        'archiveSha256': sha(archive), 'member': member, 'sha256': row['sha256']}}, indent=2) + '\n', newline='\n')
    return results


def main():
    parser = argparse.ArgumentParser(); parser.add_argument('--output', required=True); args = parser.parse_args()
    assert Path.cwd().resolve() == ROOT and not git('status', '--porcelain=v1', '-z'), 'A clean current checkout is required.'
    revision, tree = git('rev-parse', 'HEAD'), git('rev-parse', 'HEAD^{tree}')
    result = build_probes(args.output)
    result['currentSource'] = capture_tree('HEAD', Path(args.output).resolve() / 'current-source-blobs.jsonl')
    assert not git('status', '--porcelain=v1', '-z') and revision == git('rev-parse', 'HEAD') and tree == git('rev-parse', 'HEAD^{tree}')
    (Path(args.output).resolve() / 'build-receipt.json').write_text(json.dumps(result, indent=2) + '\n', newline='\n')


if __name__ == '__main__':
    main()
