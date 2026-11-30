"""Two real-provider journeys through a fresh package-only external application."""
from pathlib import Path
import argparse, base64, hashlib, json, os, re, shutil, subprocess, tempfile, time, uuid, zipfile
import xml.etree.ElementTree as E

p = argparse.ArgumentParser()
p.add_argument('--feed', required=True)
p.add_argument('--output', required=True)
p.add_argument('--development', action='store_true')
p.add_argument('--package-source')
a = p.parse_args()
repo, feed, out = Path.cwd(), Path(a.feed).resolve(), Path(a.output).resolve()
sha = lambda data: hashlib.sha256(data).hexdigest()
git = lambda *args: subprocess.check_output(['git', *args], cwd=repo).decode().strip()
source, tree = git('rev-parse', 'HEAD'), git('rev-parse', 'HEAD^{tree}')
if out.exists() or (git('status', '--porcelain') and not a.development):
    raise RuntimeError('Fresh output and clean committed qualification source required')
if a.package_source and not a.development:
    raise RuntimeError('A different package source is allowed only for explicitly nonqualifying development')
package_source = a.package_source or source
out.mkdir(parents=True)

def write(path, value):
    path.write_text(json.dumps(value, indent=2)+'\n', encoding='utf-8', newline='\n')

def native(args, log, cwd=repo, env=None, timeout=300):
    with log.open('wb') as stream:
        result = subprocess.run(args, cwd=cwd, env=env, stdout=stream, stderr=subprocess.STDOUT, timeout=timeout)
    if result.returncode:
        raise RuntimeError((log.name, 'Actual native failure', result.returncode))
    return result.returncode

contract = json.loads((repo/'tests/OrcaCore.DeveloperSurface.Guards/Fixtures/v1-public-contract.json').read_text(encoding='utf-8-sig'))
ids = {row['id'] for row in contract['packages']}
packages = {}
for path in feed.glob('*.nupkg'):
    raw = path.read_bytes()
    with zipfile.ZipFile(path) as z:
        spec = E.fromstring(z.read(next(n for n in z.namelist() if n.endswith('.nuspec'))))
        ident = spec.find('.//{*}id').text
        version = spec.find('.//{*}version').text
        commit = spec.find('.//{*}repository').get('commit')
        if ident not in ids or ident in packages or version != '0.0.0-phase0' or commit != package_source:
            raise RuntimeError(('Wrong exact candidate package', ident, version, commit))
        packages[ident] = dict(id=ident, version=version, sourceRevision=commit, packageSha256=sha(raw),
            sha512=base64.b64encode(hashlib.sha512(raw).digest()).decode(), assemblySha256=sha(z.read('lib/net10.0/'+ident+'.dll')))
if set(packages) != ids or len(packages) != 12:
    raise RuntimeError('Exact twelve-package candidate feed required')
write(out/'packages.json', packages)

templates = repo/'verification/tla/durable-coverage/probes/D07/Consumer'
source_inputs = [dict(path=path.relative_to(repo).as_posix(), sha256=sha(path.read_bytes())) for path in sorted(templates.iterdir()) if path.is_file()]
results = []
with tempfile.TemporaryDirectory(prefix='orca-d07-installed-') as scratch:
    external = Path(scratch).resolve()
    if external.parent != Path(tempfile.gettempdir()).resolve() or not external.name.startswith('orca-d07-installed-'):
        raise RuntimeError('Unexpected owned temporary directory; preserve it')
    if external.is_relative_to(repo.resolve()):
        raise RuntimeError('Consumer must be built outside the repository')
    for path in templates.iterdir():
        if path.is_file(): shutil.copyfile(path, external/path.name)
    project = external/'D07Consumer.csproj'
    xml = E.parse(project)
    if xml.findall('.//ProjectReference') or xml.findall('.//Import') or xml.findall('.//Compile'):
        raise RuntimeError('External consumer must have package references only')
    direct = {row.get('Include'): row.get('Version') for row in xml.findall('.//PackageReference')}
    expected_direct = {ident:'0.0.0-phase0' for ident in ['OrcaCore','OrcaCore.Durable.Hosting','OrcaCore.Providers.PostgreSql','OrcaCore.Providers.SqlServer']}
    expected_direct['Microsoft.Extensions.Hosting'] = '10.0.9'
    if direct != expected_direct:
        raise RuntimeError('Unexpected consumer direct package closure')
    config = E.Element('configuration')
    sources = E.SubElement(config, 'packageSources'); E.SubElement(sources, 'clear')
    E.SubElement(sources, 'add', key='candidate', value=str(feed))
    E.SubElement(sources, 'add', key='external', value='https://api.nuget.org/v3/index.json')
    mapping = E.SubElement(config, 'packageSourceMapping')
    local = E.SubElement(mapping, 'packageSource', key='candidate'); E.SubElement(local, 'package', pattern='OrcaCore*')
    public = E.SubElement(mapping, 'packageSource', key='external'); E.SubElement(public, 'package', pattern='*')
    E.ElementTree(config).write(external/'NuGet.Config', encoding='utf-8', xml_declaration=True)
    cache = external/'fresh-packages'
    if cache.exists(): raise RuntimeError('A fresh restore cache is required')
    native(['dotnet','restore',str(project),'--configfile',str(external/'NuGet.Config'),'--packages',str(cache),'--no-cache'], out/'restore.log', cwd=external)
    assets_path = external/'obj/project.assets.json'
    assets = json.loads(assets_path.read_text(encoding='utf-8-sig'))
    if any(row.get('type') == 'project' for row in assets['libraries'].values()):
        raise RuntimeError('A source/project dependency leaked into the installed consumer')
    if set(map(lambda x: str(Path(x).resolve()), assets['packageFolders'])) != {str(cache.resolve())}:
        raise RuntimeError('Restore used an unexpected package cache')
    restored = {}
    for key, row in assets['libraries'].items():
        ident, version = key.split('/', 1)
        if ident.startswith('OrcaCore'):
            if ident not in packages or version != '0.0.0-phase0' or row.get('sha512','').removeprefix('sha512-') != packages[ident]['sha512']:
                raise RuntimeError(('Restored product bytes differ from exact feed', ident))
            restored[ident] = dict(version=version, sha512=row['sha512'])
    expected_restored = set(expected_direct)-{'Microsoft.Extensions.Hosting'} | {'OrcaCore.Core','OrcaCore.Engine.Durable','OrcaCore.Runtime.Protocol','OrcaCore.Provider.Abstractions'}
    if set(restored) != expected_restored:
        raise RuntimeError(('Wrong installed product dependency closure', sorted(restored)))
    shutil.copyfile(assets_path, out/'project.assets.json')
    shutil.copyfile(external/'NuGet.Config', out/'NuGet.Config.xml')
    write(out/'restore-identities.json', dict(direct=direct, restored=restored, assetsSha256=sha(assets_path.read_bytes()), sourceInputs=source_inputs))
    native(['dotnet','build',str(project),'-c','Release','--no-restore','-warnaserror','--nologo'], out/'build.log', cwd=external)
    dll = external/'bin/Release/net10.0/D07Consumer.dll'
    if not dll.is_file(): raise RuntimeError('Consumer assembly was not built')
    for provider in ['PostgreSQL','SQLServer']:
        folder = out/provider; folder.mkdir()
        run_id = uuid.uuid4().hex
        name = 'oc-d07-'+provider.lower()+'-'+run_id[:12]
        image = 'postgres:17-alpine' if provider == 'PostgreSQL' else 'mcr.microsoft.com/mssql/server:2022-latest'
        port = 5432 if provider == 'PostgreSQL' else 1433
        password = 'D07_TestPassword_2026'
        args = ['docker','run','-d','--name',name,'-p','127.0.0.1::'+str(port)]
        args += ['-e','POSTGRES_USER=orca','-e','POSTGRES_PASSWORD='+password,'-e','POSTGRES_DB=orca'] if provider == 'PostgreSQL' else ['-e','ACCEPT_EULA=Y','-e','MSSQL_SA_PASSWORD='+password,'-e','MSSQL_PID=Developer']
        args.append(image)
        native(args, folder/'container-start.log', timeout=180)
        try:
            ready = False
            limit = time.monotonic()+120
            while time.monotonic() < limit:
                if provider == 'PostgreSQL':
                    query = ['docker','exec','-e','PGPASSWORD='+password,name,'psql','-h','127.0.0.1','-U','orca','-d','orca','-Atqc','SELECT 1']
                else:
                    query = ['docker','exec',name,'/opt/mssql-tools18/bin/sqlcmd','-S','tcp:127.0.0.1,1433','-U','sa','-P',password,'-C','-h','-1','-Q','SET NOCOUNT ON; SELECT 1']
                check = subprocess.run(query, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=15)
                if check.returncode == 0 and check.stdout.strip() == b'1': ready = True; break
                time.sleep(.5)
            if not ready: raise RuntimeError('Actual authenticated TCP SELECT 1 did not succeed')
            (folder/'readiness.log').write_bytes(check.stdout)
            inspect = json.loads(subprocess.check_output(['docker','inspect',name]))[0]
            published = int(inspect['NetworkSettings']['Ports'][str(port)+'/tcp'][0]['HostPort'])
            image_info = json.loads(subprocess.check_output(['docker','image','inspect',inspect['Image']]))[0]
            container = dict(id=inspect['Id'], image=image, imageId=inspect['Image'], repoDigests=image_info.get('RepoDigests',[]), port=published, readinessNativeExit=0)
            write(folder/'container.json', container)
            connection = f'Host=127.0.0.1;Port={published};Database=orca;Username=orca;Password={password}' if provider == 'PostgreSQL' else f'Server=127.0.0.1,{published};Database=master;User Id=sa;Password={password};TrustServerCertificate=True'
            settings = dict(RunId=run_id, Correlation='D07-correlation-'+run_id, EventId='D07-E-'+run_id, Cause='D07-C-'+run_id, OccurredAt='2025-11-02T03:04:05+00:00')
            manifest = folder/'manifest.json'
            stages = []
            for role in ['seed','ingress','recover']:
                write(manifest, settings)
                receipt_path = folder/(role+'.json')
                env = os.environ.copy(); env['ORCACORE_D07_CONNECTION'] = connection
                native(['dotnet',str(dll),role,provider,str(manifest),str(receipt_path)], folder/(role+'.log'), cwd=external, env=env, timeout=180)
                receipt = json.loads(receipt_path.read_text(encoding='utf-8-sig'))
                if (receipt['SchemaVersion'] != 1 or receipt['Role'] != role or receipt['Provider'] != provider or receipt['RunId'] != run_id or
                        receipt['Pid'] <= 0 or receipt['Pid'] == os.getpid() or any(v['Pid'] == receipt['Pid'] for v in stages)):
                    raise RuntimeError('Stage output identity or actual application PID mismatch')
                if len(re.findall(r'^D07 '+provider+' '+role+r' passed in PID '+str(receipt['Pid'])+r'\.$', (folder/(role+'.log')).read_text(encoding='utf-8-sig'), re.M)) != 1:
                    raise RuntimeError('Missing exact native stage acknowledgement')
                if not receipt['Assemblies'] or len({v['Name'] for v in receipt['Assemblies']}) != len(receipt['Assemblies']):
                    raise RuntimeError('Empty or duplicated loaded product assembly identities')
                for assembly in receipt['Assemblies']:
                    location = Path(assembly['Path']).resolve()
                    if not location.is_relative_to(external) or assembly['Name'] not in restored or assembly['Sha256'] != packages[assembly['Name']]['assemblySha256'] or sha(location.read_bytes()) != assembly['Sha256']:
                        raise RuntimeError('Executed product DLL did not come from the exact installed package')
                if role == 'seed':
                    settings.update(InstanceId=receipt['Result']['InstanceId'], DefinitionFingerprint=receipt['Result']['DefinitionFingerprint'])
                elif receipt['Result']['InstanceId'] != settings['InstanceId']:
                    raise RuntimeError('A different workflow instance was used after restart')
                stages.append(receipt)
            recovered = stages[-1]['Result']
            if (recovered['Output']['Value'] != 49 or recovered['Output']['Attempt'] != 1 or recovered['BodyCalls'] != 1 or recovered['PublicDispatchCalls'] != 1 or
                    recovered['OutboundCause'] != settings['EventId'] or recovered['OriginalCause'] != settings['Cause'] or
                    len(recovered['AcknowledgedIds']) != len(recovered['LifecycleRows'])+1 or not recovered['LifecycleRows']):
                raise RuntimeError('Incomplete installed semantic/acknowledgement proof')
            results.append(dict(provider=provider, nativeExits=[0,0,0], stages=stages, container=container))
            print(provider+' installed seed/ingress/recovery journey passed with three distinct native PIDs.', flush=True)
        finally:
            cleanup = subprocess.run(['docker','rm','-f','-v',name], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=60)
            (folder/'container-cleanup.log').write_bytes(cleanup.stdout)
            if cleanup.returncode: raise RuntimeError('Owned consumer container cleanup failed')
if len(results) != 2 or {v['provider'] for v in results} != {'PostgreSQL','SQLServer'}:
    raise RuntimeError('Both real provider journeys required')
if not a.development and (git('status','--porcelain') or git('rev-parse','HEAD') != source):
    raise RuntimeError('Frozen qualification source changed')
write(out/'qualification.json', dict(status='development-only' if a.development else 'passed', sourceRevision=source, sourceTree=tree,
    packageSourceRevision=package_source, count=2, processScope='three graceful native application processes per provider, same live DB; separate D04 controls own hard-kill proof',
    restored=restored, packages=packages, results=results, sourceInputs=source_inputs))
