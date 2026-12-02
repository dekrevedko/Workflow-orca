"""R08: external installed-package operator journey on two real SQL providers."""
import sys
if not __debug__:
    raise RuntimeError('R08 requires enabled validation; optimized Python is forbidden')
sys.dont_write_bytecode = True

import argparse
import base64
import copy
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import time
import uuid
import xml.etree.ElementTree as E
import zipfile
import test_resource_installed_evidence as check


def write(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(check.canonical(value) + '\n', encoding='utf-8', newline='\n')


def native(args, log, cwd, env=None, timeout=300):
    with log.open('wb') as stream:
        result = subprocess.run(args, cwd=cwd, env=env, stdout=stream, stderr=subprocess.STDOUT, timeout=timeout)
    log.with_suffix('.exit').write_text(str(result.returncode) + '\n', encoding='utf-8')
    check.require(result.returncode == 0, log.name + ' native exit ' + str(result.returncode))


def captured(args, cwd, env, stdout_path, stderr_path, launch_path, launch, timeout=300):
    """Every operation after successful Popen is protected by kill/reap."""
    with stdout_path.open('wb') as stdout, stderr_path.open('wb') as stderr:
        child = subprocess.Popen(args, cwd=cwd, env=env, stdout=stdout, stderr=stderr,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
        try:
            launch['pid'] = child.pid
            write(launch_path, launch)
            try: child.wait(timeout=timeout)
            except subprocess.TimeoutExpired: launch['timedOut'] = True; raise
        finally:
            if child.poll() is None:
                launch['killedOnFailure'] = True; child.kill()
            launch['nativeExit'] = child.wait(timeout=30); launch['joined'] = True
            write(launch_path, launch)
    return launch


def validate_project(xml):
    forbidden = {'ProjectReference', 'Import', 'Compile'}
    check.require(not any(element.tag.rsplit('}', 1)[-1] in forbidden for element in xml.iter()), 'package-only external project; no import/linked compile/source reference')


def source_index(repo, out, clean):
    git = lambda *a: subprocess.check_output(['git', *a], cwd=repo)
    entries = [v for v in git('ls-tree', '-r', '-z', 'HEAD').split(b'\0') if v]
    oids = list(dict.fromkeys(v.split(b'\t', 1)[0].split()[2] for v in entries))
    batch = subprocess.run(['git', 'cat-file', '--batch'], cwd=repo, input=b'\n'.join(oids)+b'\n', stdout=subprocess.PIPE, check=True).stdout
    offset = 0; hashes = {}
    for oid in oids:
        end = batch.index(b'\n', offset); actual, kind, size = batch[offset:end].split(); start = end+1; size = int(size)
        check.require(actual == oid and kind == b'blob', 'complete blob source index')
        hashes[oid.decode()] = check.sha(batch[start:start+size]); offset = start+size+1
    check.require(offset == len(batch), 'complete Git batch')
    rows = []
    for entry in entries:
        meta, name = entry.split(b'\t', 1); mode, kind, oid = meta.decode().split(); name = name.decode()
        actual = check.sha((repo/name).read_bytes())
        if clean: check.require(actual == hashes[oid], 'current Git/working bytes: '+name)
        rows.append(dict(path=name, mode=mode, kind=kind, gitOid=oid, gitSha256=hashes[oid], workingSha256=actual))
    out.write_text(''.join(check.canonical(v)+'\n' for v in rows), encoding='utf-8', newline='\n')
    return rows


def feed_packages(repo, feed, expected_source, out):
    contract = json.loads((repo/'tests/OrcaCore.DeveloperSurface.Guards/Fixtures/v1-public-contract.json').read_text(encoding='utf-8-sig'))
    ids = {r['id'] for r in contract['packages']}; packages = {}
    destination = out/'package-feed'; destination.mkdir()
    for path in sorted(feed.glob('*.nupkg')):
        raw = path.read_bytes()
        with zipfile.ZipFile(path) as z:
            spec = E.fromstring(z.read(next(n for n in z.namelist() if n.endswith('.nuspec'))))
            ident = spec.find('.//{*}id').text; version = spec.find('.//{*}version').text
            commit = spec.find('.//{*}repository').get('commit')
            check.require(ident in ids and ident not in packages and version == '0.0.0-phase0' and commit == expected_source, 'exact installed candidate package/source '+ident)
            names = [n for n in z.namelist() if n.startswith('lib/') and n.endswith('.dll')]
            check.require(len(names) == 1 and Path(names[0]).name == ident+'.dll', 'exact package product library')
            packages[ident] = dict(id=ident, version=version, sourceRevision=commit, file=path.name,
                packageSha256=check.sha(raw), sha512=base64.b64encode(__import__('hashlib').sha512(raw).digest()).decode(),
                assemblySha256=check.sha(z.read(names[0])), lib=names[0])
        shutil.copyfile(path, destination/path.name)
    check.require(set(packages) == ids and len(packages) == 12, 'all twelve exact candidate packages')
    write(out/'packages.json', packages)
    return packages


def prepare_external(repo, feed, out, packages):
    external = Path(tempfile.mkdtemp(prefix='orca-r08-installed-')).resolve()
    check.require(not external.is_relative_to(repo), 'consumer outside repository build policy')
    source = repo/'verification/tla/resource-coverage/probes/R08/Consumer'
    for name in ['R08Consumer.csproj', 'Program.cs']: shutil.copyfile(source/name, external/name)
    project = external/'R08Consumer.csproj'; xml = E.parse(project).getroot()
    validate_project(xml)
    direct = {r.get('Include'):r.get('Version') for r in xml.iter('PackageReference')}
    expected_direct = {i:'0.0.0-phase0' for i in ['OrcaCore', 'OrcaCore.Durable.Hosting', 'OrcaCore.Providers.PostgreSql', 'OrcaCore.Providers.SqlServer']}
    expected_direct['Microsoft.Extensions.Hosting'] = '10.0.9'
    check.require(direct == expected_direct, 'exact direct package closure')
    config = E.Element('configuration'); sources = E.SubElement(config, 'packageSources'); E.SubElement(sources, 'clear')
    E.SubElement(sources, 'add', key='candidate', value=str(feed)); E.SubElement(sources, 'add', key='external', value='https://api.nuget.org/v3/index.json')
    mapping = E.SubElement(config, 'packageSourceMapping')
    one = E.SubElement(mapping, 'packageSource', key='candidate'); E.SubElement(one, 'package', pattern='OrcaCore*')
    two = E.SubElement(mapping, 'packageSource', key='external'); E.SubElement(two, 'package', pattern='*')
    E.ElementTree(config).write(external/'NuGet.Config', encoding='utf-8', xml_declaration=True)
    cache = external/'fresh-packages'; check.require(not cache.exists(), 'fresh external package cache')
    native(['dotnet', 'restore', str(project), '--configfile', str(external/'NuGet.Config'), '--packages', str(cache), '--no-cache'], out/'restore.log', external)
    assets_path = external/'obj/project.assets.json'; assets = json.loads(assets_path.read_text(encoding='utf-8-sig'))
    check.require(not any(r.get('type') == 'project' for r in assets['libraries'].values()), 'no restored source projects')
    check.require({str(Path(p).resolve()) for p in assets['packageFolders']} == {str(cache)}, 'only fresh restore cache')
    restored = {}
    for key, row in assets['libraries'].items():
        ident, version = key.split('/', 1)
        if not ident.startswith('OrcaCore'): continue
        check.require(ident in packages and version == '0.0.0-phase0' and row.get('sha512', '').removeprefix('sha512-') == packages[ident]['sha512'], 'restored exact product '+ident)
        nupkg = cache/row['path']/(ident.lower()+'.'+version+'.nupkg')
        check.require(check.sha(nupkg.read_bytes()) == packages[ident]['packageSha256'], 'actual fresh restored nupkg bytes')
        restored[ident] = dict(version=version, sha512=row['sha512'])
    expected = set(expected_direct)-{'Microsoft.Extensions.Hosting'} | {'OrcaCore.Core', 'OrcaCore.Engine.Durable', 'OrcaCore.Runtime.Protocol', 'OrcaCore.Provider.Abstractions'}
    check.require(set(restored) == expected, 'exact eight restored product packages')
    native(['dotnet', 'build', str(project), '-c', 'Release', '--no-restore', '-warnaserror', '--nologo'], out/'build.log', external)
    saved = out/'installed-assemblies'; saved.mkdir()
    output = external/'bin/Release/net10.0'
    for ident in expected:
        dll = output/(ident+'.dll')
        check.require(check.sha(dll.read_bytes()) == packages[ident]['assemblySha256'], 'installed output matches package lib '+ident)
        shutil.copyfile(dll, saved/dll.name)
    for name in ['R08Consumer.dll', 'R08Consumer.deps.json', 'R08Consumer.runtimeconfig.json']: shutil.copyfile(output/name, saved/name)
    for name in ['R08Consumer.csproj', 'Program.cs', 'NuGet.Config']: shutil.copyfile(external/name, out/name)
    shutil.copyfile(assets_path, out/'project.assets.json')
    write(out/'restore-identities.json', dict(external=str(external), retainedExternal=True, direct=direct, restored=restored,
        assetsSha256=check.sha(assets_path.read_bytes()), consumerSha256=check.sha((output/'R08Consumer.dll').read_bytes())))
    consumer_sha = check.sha((output/'R08Consumer.dll').read_bytes())
    return external, output/'R08Consumer.dll', restored, consumer_sha


def measure_metadata(repo, out, external, dll, packages, consumer_sha):
    libraries = out/'package-libraries'; libraries.mkdir(); files = {}
    for ident, row in packages.items():
        with zipfile.ZipFile(out/'package-feed'/row['file']) as z: raw = z.read(row['lib'])
        check.require(check.sha(raw) == row['assemblySha256'], 'actual package metadata measurement bytes')
        target = libraries/(ident+'.dll'); target.write_bytes(raw); files[ident] = str(target)
    files['__consumer__'] = str(dll)
    manifest = out/'metadata-input.json'; result_path = out/'metadata-receipt.json'; write(manifest, files)
    launch = dict(controllerPid=os.getpid(), consumerSha256=consumer_sha, manifestSha256=check.sha(manifest.read_bytes()), joined=False, timedOut=False)
    captured(['dotnet', str(dll), 'inspect-pe', str(manifest), str(result_path)], external, os.environ.copy(),
        out/'metadata-stdout.log', out/'metadata-stderr.log', out/'metadata-launch.json', launch)
    check.require(launch['nativeExit'] == 0 and not launch['timedOut'] and check.sha(dll.read_bytes()) == consumer_sha, 'independent metadata native process/executable')
    raw = result_path.read_bytes(); result = json.loads(raw)
    check.require(result['Pid'] == launch['pid'] and len(result['Assemblies']) == len(files) and
        {r['Name'] for r in result['Assemblies']} == set(files), 'metadata controller-observed PID and exact complete file set')
    for row in result['Assemblies']:
        expected = consumer_sha if row['Name'] == '__consumer__' else packages[row['Name']]['assemblySha256']
        check.require(row['Sha256'] == expected and str(uuid.UUID(row['Mvid'])) == row['Mvid'], 'independently read PE tables and byte identity')
        if row['Name'] != '__consumer__': packages[row['Name']]['assemblyMvid'] = row['Mvid']
    write(out/'packages.json', packages)
    return dict(nativeExit=launch['nativeExit'], pid=launch['pid'], receiptSha256=check.sha(raw), consumerSha256=consumer_sha)


def run_role(external, dll, folder, settings, connection, packages, prior, consumer_sha):
    role = settings['Role']; manifest = folder/(role+'-manifest.json'); receipt_path = folder/(role+'-receipt.json')
    check.require(not manifest.exists() and not receipt_path.exists(), 'immutable fresh role files')
    write(manifest, settings); before = check.sha(manifest.read_bytes()); executable = check.sha(dll.read_bytes())
    check.require(executable == consumer_sha, 'every launch uses original built consumer bytes')
    env = os.environ.copy(); env['ORCACORE_R08_CONNECTION'] = connection
    launch = dict(controllerPid=os.getpid(), manifestSha256=before, consumerSha256=executable, joined=False, timedOut=False)
    captured(['dotnet', str(dll), role, settings['Provider'], str(manifest), str(receipt_path)], external, env,
        folder/(role+'-stdout.log'), folder/(role+'-stderr.log'), folder/(role+'-launch.json'), launch)
    (folder/(role+'.exit')).write_text(str(launch['nativeExit'])+'\n', encoding='utf-8')
    check.require(launch['nativeExit'] == 0 and not launch['timedOut'], role+' actual graceful native exit0 required')
    check.require(before == check.sha(manifest.read_bytes()) and executable == check.sha(dll.read_bytes()), 'launch bytes unchanged')
    raw = receipt_path.read_bytes(); receipt = json.loads(raw)
    stdout = (folder/(role+'-stdout.log')).read_text(encoding='utf-8-sig')
    acknowledgement = 'R08 '+settings['Provider']+' '+role+' passed in PID '+str(launch['pid'])+'.'
    check.require(stdout.splitlines().count(acknowledgement) == 1, 'exact actual PID acknowledgement')
    check.common(receipt, launch, settings, packages, external, role, prior, consumer_sha)
    return dict(role=role, receipt=receipt, launch=launch, manifest=settings, receiptSha256=check.sha(raw), artifactDirectory=str(folder))


def provider_journey(provider, repo, out, external, dll, packages, consumer_sha):
    folder = out/provider; folder.mkdir(); run = uuid.uuid4().hex; name = 'oc-r08-'+provider.lower()+'-'+run[:12]
    image = 'postgres:17-alpine' if provider == 'PostgreSQL' else 'mcr.microsoft.com/mssql/server:2022-latest'
    port = 5432 if provider == 'PostgreSQL' else 1433; password = 'R08_TestPassword_2026!'
    args = ['docker', 'run', '-d', '--name', name, '--label', 'oc.r08.run='+run, '-p', '127.0.0.1::'+str(port)]
    args += ['-e', 'POSTGRES_USER=orca', '-e', 'POSTGRES_PASSWORD='+password, '-e', 'POSTGRES_DB=orca'] if provider == 'PostgreSQL' else ['-e', 'ACCEPT_EULA=Y', '-e', 'MSSQL_SA_PASSWORD='+password, '-e', 'MSSQL_PID=Developer']
    args.append(image); started = False
    try:
        native(args, folder/'container-start.log', repo, timeout=180); started = True
        limit = time.monotonic()+150; ready = None
        while time.monotonic() < limit:
            query = ['docker', 'exec', '-e', 'PGPASSWORD='+password, name, 'psql', '-h', '127.0.0.1', '-U', 'orca', '-d', 'orca', '-Atqc', 'SELECT 1'] if provider == 'PostgreSQL' else ['docker', 'exec', name, '/opt/mssql-tools18/bin/sqlcmd', '-S', 'tcp:127.0.0.1,1433', '-U', 'sa', '-P', password, '-C', '-h', '-1', '-Q', 'SET NOCOUNT ON; SELECT 1']
            ready = subprocess.run(query, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=20)
            if ready.returncode == 0 and ready.stdout.strip() == b'1': break
            time.sleep(.5)
        check.require(ready is not None and ready.returncode == 0 and ready.stdout.strip() == b'1', 'actual authenticated TCP SELECT1 readiness')
        (folder/'readiness.log').write_bytes(ready.stdout); (folder/'readiness.exit').write_text('0\n', encoding='utf-8')
        info = json.loads(subprocess.check_output(['docker', 'inspect', name]))[0]
        image_info = json.loads(subprocess.check_output(['docker', 'image', 'inspect', info['Image']]))[0]
        published = int(info['NetworkSettings']['Ports'][str(port)+'/tcp'][0]['HostPort'])
        container = dict(id=info['Id'], image=image, imageId=info['Image'], repoDigests=image_info.get('RepoDigests', []), port=published, readinessNativeExit=0)
        write(folder/'container.json', container)
        connection = f'Host=127.0.0.1;Port={published};Database=orca;Username=orca;Password={password}' if provider == 'PostgreSQL' else f'Server=127.0.0.1,{published};Database=master;User Id=sa;Password={password};TrustServerCertificate=True'
        settings = dict(RunId=run, Nonce=uuid.uuid4().hex, Role='seed', Provider=provider, DatabaseRoute=info['Id'], Partition='r08-'+run,
            Correlation='r08-'+run, Confirmation=run+'-C', Shrink=run+'-S', Restore=run+'-R', GrantEvent=run+'-grant')
        seeded = run_role(external, dll, folder, settings, connection, packages, None, consumer_sha)
        proof = check.seed(seeded['receipt'], seeded['launch'], settings, packages, external, consumer_sha)
        probes = check.prerequisite_probes(seeded['receipt'], seeded['launch'], settings, packages, external, consumer_sha)
        write(folder/'prerequisite-probes.json', probes)
        operator = copy.deepcopy(settings); operator.update(Role='operate', Nonce=uuid.uuid4().hex, PriorReceiptSha256=seeded['receiptSha256'], Seed=proof)
        operated = check.authorize_and_launch(seeded['receipt'], seeded['launch'], settings, packages, external, consumer_sha,
            lambda _: run_role(external, dll, folder, operator, connection, packages, seeded['receiptSha256'], consumer_sha))
        op = check.operation(operated['receipt'], operated['launch'], operator, packages, external, proof, seeded['receiptSha256'], consumer_sha)
        verifier = copy.deepcopy(operator); verifier.update(Role='verify', Nonce=uuid.uuid4().hex, PriorReceiptSha256=operated['receiptSha256'], Operate=op)
        verified = run_role(external, dll, folder, verifier, connection, packages, operated['receiptSha256'], consumer_sha)
        check.verification(verified['receipt'], verified['launch'], verifier, packages, external, op, operated['receiptSha256'], consumer_sha)
        stages = [seeded, operated, verified]; check.complete(stages, packages, external, consumer_sha)
        damaged = copy.deepcopy(stages); del damaged[-1]['receipt']
        try: check.complete(damaged, packages, external, consumer_sha)
        except RuntimeError as error: probes.append(dict(name='missing-cold-stage', rejected=True, error=str(error)))
        else: raise RuntimeError('Dropped cold stage survived final aggregator')
        result = dict(provider=provider, container=container, stages=stages, harnessProbes=probes)
        write(folder/'provider-qualification.json', result)
        print(provider+' installed seed/operator/cold verification passed.', flush=True)
        return result
    finally:
        # Never treat interrupted/failed fixture or cleanup as a qualified journey.
        observed = subprocess.run(['docker', 'inspect', name], stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=30)
        if observed.returncode == 0:
            owned = json.loads(observed.stdout)[0]
            check.require(owned['Config']['Labels'].get('oc.r08.run') == run and owned['Name'] == '/'+name, 'exact owned container before cleanup')
            cleanup = subprocess.run(['docker', 'rm', '-f', '-v', name], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=60)
            (folder/'container-cleanup.log').write_bytes(cleanup.stdout)
            (folder/'container-cleanup.exit').write_text(str(cleanup.returncode)+'\n', encoding='utf-8')
            check.require(cleanup.returncode == 0, 'owned SQL fixture cleanup')
        else:
            check.require(not started, 'started owned SQL fixture disappeared before cleanup')


def main():
    parser = argparse.ArgumentParser(); parser.add_argument('--feed', required=True); parser.add_argument('--output', required=True)
    parser.add_argument('--development', action='store_true'); parser.add_argument('--package-source')
    args = parser.parse_args(); repo = Path.cwd(); feed = Path(args.feed).resolve(); out = Path(args.output).resolve()
    git = lambda *a: subprocess.check_output(['git', *a], cwd=repo)
    source = git('rev-parse', 'HEAD').decode().strip(); tree = git('rev-parse', 'HEAD^{tree}').decode().strip()
    clean = not git('status', '--porcelain=v1', '-z')
    check.require(not out.exists() and (clean or args.development), 'fresh output and clean committed source')
    check.require(not args.package_source or args.development, 'alternate package source only in explicit nonqualifying development')
    out.mkdir(parents=True); package_source = args.package_source or source
    for key, value in [('MSBUILDDISABLENODEREUSE', '1'), ('DOTNET_CLI_USE_MSBUILD_SERVER', '0'), ('UseSharedCompilation', 'false')]: os.environ[key] = value
    rows = source_index(repo, out/'source-index.jsonl', clean)
    packages = feed_packages(repo, feed, package_source, out)
    external, dll, restored, consumer_sha = prepare_external(repo, feed, out, packages)
    metadata = measure_metadata(repo, out, external, dll, packages, consumer_sha)
    results = [provider_journey(provider, repo, out, external, dll, packages, consumer_sha) for provider in ['PostgreSQL', 'SQLServer']]
    foreign = results[0]['stages'][:-1]+results[1]['stages'][-1:]
    try: check.complete(foreign, packages, external, consumer_sha)
    except RuntimeError as error: write(out/'foreign-cold-probe.json', dict(rejected=True, error=str(error), scope='Genuine successful foreign provider/run cold stage spliced with intact launch and raw receipt'))
    else: raise RuntimeError('Genuine foreign cold stage survived aggregation')
    check.require(git('rev-parse', 'HEAD').decode().strip() == source and git('rev-parse', 'HEAD^{tree}').decode().strip() == tree, 'source HEAD/tree stable')
    if not args.development:
        check.require(not git('status', '--porcelain=v1', '-z'), 'source stays clean')
        for row in rows: check.require(check.sha((repo/row['path']).read_bytes()) == row['workingSha256'], 'source byte closeout '+row['path'])
    write(out/'qualification.json', dict(schemaVersion=1, case='R08-installed', status='development-only' if args.development else 'passed',
        sourceRevision=source, sourceTree=tree, sourceClean=clean, packageSourceRevision=package_source, count=2,
        nativeApplicationExecutions=6, metadataHelperExecutions=1, metadata=metadata, consumerSha256=consumer_sha,
        processScope='Three graceful native processes per real provider, plus one BCL PE-table measurement process; fixture-owned Task settlement, no arbitrary external-stop guarantee',
        restored=restored, packages=packages, results=results, sourcePaths=len(rows), distinctGitBlobs=len({r['gitOid'] for r in rows})))


if __name__ == '__main__':
    main()
