"""P06 current-package missing-binding deferral, real PostgreSQL and public ports only.

The controller independently reads native rows after both a filtered poll and a committed claim.
It never writes product tables. This complements the separate preview cutover.
"""
import sys
if not __debug__:
    raise RuntimeError('P06 requires enabled validation; optimized Python is forbidden')
sys.dont_write_bytecode = True

import argparse
import base64
import copy
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import queue
import shutil
import subprocess
import threading
import time
import uuid
import xml.etree.ElementTree as ET
import test_resource_installed_qualification as installed


def require(value, name):
    if not value:
        raise AssertionError(name)


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(',', ':'), ensure_ascii=True)


def sha(raw):
    return hashlib.sha256(raw).hexdigest()


def write(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(canonical(value) + '\n', encoding='utf-8', newline='\n')


PRODUCTS = {'OrcaCore', 'OrcaCore.Core', 'OrcaCore.Durable.Hosting', 'OrcaCore.Engine.Durable',
            'OrcaCore.Provider.Abstractions', 'OrcaCore.Providers.PostgreSql', 'OrcaCore.Runtime.Protocol'}
RELATIONS = set('''dag_run_events dag_run_lease_requests dag_run_nodes dag_run_operations dag_run_subscriptions dag_runs
orcacore_active_wait_projections orcacore_checkpoints orcacore_contract_bindings orcacore_events orcacore_history_projections orcacore_inbox
orcacore_ordinary_budgets orcacore_ordinary_waits
orcacore_execution_store orcacore_instance_authority orcacore_subscription_members orcacore_failure_episodes
orcacore_recovery_receipts orcacore_recovery_audit sequence:orcacore_recovery_audit_position_seq sequence:orcacore_outbox_worker_turn_seq
orcacore_inbox_fanout_targets orcacore_inbox_routes orcacore_instance_projections orcacore_outbox orcacore_pending_start_intents
orcacore_resource_audit orcacore_resource_expired_tickets orcacore_resource_governance_records orcacore_resource_governance_streams
orcacore_resource_pools orcacore_resource_tickets orcacore_resource_waiters orcacore_schema_migrations orcacore_start_idempotency
orcacore_stream_heads orcacore_timers sequence:dag_run_lease_requests_queue_sequence_seq sequence:dag_runs_creation_sequence_seq
sequence:orcacore_inbox_delivery_sequence'''.split())


def prepare(repo, feed, out, external, producer, fixture='PostgreSqlBindingPark', project_name='BindingPark'):
    require(not external.exists() and not external.is_relative_to(repo), 'fresh consumer outside repository build policy')
    external.mkdir(parents=True)
    packages = installed.feed_packages(repo, feed, producer, out)
    source = repo/'eng/qualification'/fixture
    source_hashes = {p.name:sha(p.read_bytes()) for p in source.iterdir() if p.is_file()}
    for path in source.iterdir():
        require(path.is_file() and path.suffix in {'.cs', '.csproj'}, 'exact fixture source files')
        shutil.copyfile(path, external/path.name)
        require(sha((external/path.name).read_bytes()) == source_hashes[path.name], 'exact copied fixture bytes')
    project = external/(project_name+'.csproj')
    xml = ET.parse(project).getroot()
    installed.validate_project(xml)
    direct = {r.get('Include'): r.get('Version') for r in xml.iter('PackageReference')}
    require(direct == {'OrcaCore':'0.0.0-phase0', 'OrcaCore.Durable.Hosting':'0.0.0-phase0',
                      'OrcaCore.Providers.PostgreSql':'0.0.0-phase0', 'Microsoft.Extensions.Hosting':'10.0.9'}, 'exact direct package references')
    config = ET.Element('configuration')
    sources = ET.SubElement(config, 'packageSources'); ET.SubElement(sources, 'clear')
    ET.SubElement(sources, 'add', key='candidate', value=str(out/'package-feed'))
    ET.SubElement(sources, 'add', key='external', value='https://api.nuget.org/v3/index.json')
    mapping = ET.SubElement(config, 'packageSourceMapping')
    one = ET.SubElement(mapping, 'packageSource', key='candidate'); ET.SubElement(one, 'package', pattern='OrcaCore*')
    two = ET.SubElement(mapping, 'packageSource', key='external'); ET.SubElement(two, 'package', pattern='*')
    ET.ElementTree(config).write(external/'NuGet.Config', encoding='utf-8', xml_declaration=True)
    cache = external/'fresh-packages'
    installed.native(['dotnet', 'restore', str(project), '--configfile', str(external/'NuGet.Config'),
                      '--packages', str(cache), '--no-cache'], out/'restore.log', external)
    assets_path = external/'obj/project.assets.json'
    assets = json.loads(assets_path.read_text(encoding='utf-8-sig'))
    require(not any(r.get('type') == 'project' for r in assets['libraries'].values()), 'package-only restored graph')
    require({os.path.normcase(str(Path(p).resolve())) for p in assets['packageFolders']} == {os.path.normcase(str(cache.resolve()))}, 'fresh package cache is sole package folder')
    restored = {}
    for key, row in assets['libraries'].items():
        ident, version = key.split('/', 1)
        if not ident.startswith('OrcaCore'): continue
        require(ident in PRODUCTS and version == '0.0.0-phase0' and row['sha512'].removeprefix('sha512-') == packages[ident]['sha512'], 'exact restored product '+ident)
        package = cache/row['path']/(ident.lower()+'.'+version+'.nupkg')
        require(sha(package.read_bytes()) == packages[ident]['packageSha256'], 'actual restored archive '+ident)
        metadata = json.loads((cache/row['path']/'.nupkg.metadata').read_bytes())
        require(Path(metadata['source']).resolve() == (out/'package-feed').resolve(), 'actual restored package source '+ident)
        restored[ident] = row
    require(set(restored) == PRODUCTS, 'exact seven-package product closure')
    installed.native(['dotnet', 'build', str(project), '-c', 'Release', '--no-restore', '-warnaserror', '--nologo'], out/'build.log', external)
    output = external/'bin/Release/net10.0'; dll = output/(project_name+'.dll')
    for ident in PRODUCTS:
        require(sha((output/(ident+'.dll')).read_bytes()) == packages[ident]['assemblySha256'], 'installed product bytes '+ident)
    installed.measure_metadata(repo, out, external, dll, packages, sha(dll.read_bytes()))
    metadata = json.loads((out/'metadata-receipt.json').read_bytes())
    consumer = only([r for r in metadata['Assemblies'] if r['Name'] == '__consumer__'], 'independent consumer PE measurement')
    consumer_names = [project_name+suffix for suffix in ['.dll','.deps.json','.runtimeconfig.json']]
    consumer['Files'] = {name:sha((output/name).read_bytes()) for name in consumer_names}
    for name in consumer_names:
        shutil.copyfile(output/name, out/name)
    shutil.copyfile(assets_path, out/'project.assets.json')
    write(out/'consumer.json', dict(external=str(external), producer=producer, direct=direct,
        assetsSha256=sha(assets_path.read_bytes()), files={p.name:sha(p.read_bytes()) for p in output.iterdir() if p.is_file()},
        source=source_hashes))
    require(source_hashes == {p.name:sha(p.read_bytes()) for p in source.iterdir()} and
            all(sha((external/name).read_bytes()) == digest for name,digest in source_hashes.items()), 'prepared fixture source did not drift')
    return dll, packages, consumer


class Role:
    def __init__(self, dll, folder, settings, connection, packages, consumer, extra_env=None):
        self.folder = folder; folder.mkdir()
        self.settings = settings; self.packages = packages; self.dll = dll; self.consumer = consumer
        self.manifest = folder/'manifest.json'; self.receipt = folder/'receipt.json'
        write(self.manifest, settings)
        self.before = sha(self.manifest.read_bytes()); self.executable = sha(dll.read_bytes())
        require(self.executable == consumer['Sha256'] and all(sha((dll.parent/name).read_bytes()) == digest for name,digest in consumer['Files'].items()), 'immutable original consumer/host manifests at launch')
        self.events = []; self.lines = queue.Queue(); self.error = (folder/'stderr.log').open('wb')
        env = os.environ.copy(); env['ORCA_BINDING_CONNECTION'] = connection
        if extra_env: env.update(extra_env)
        self.launched = dt.datetime.now(dt.timezone.utc)
        try:
            self.child = subprocess.Popen(['dotnet', str(dll), settings['Role'], str(self.manifest), str(self.receipt)],
                cwd=dll.parent, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self.error,
                text=True, encoding='utf-8', creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
        except BaseException:
            self.error.close(); raise
        self.launch = dict(pid=self.child.pid, role=settings['Role'], nonce=settings['Nonce'], controllerPid=os.getpid(),
            startedAt=self.launched.isoformat(), manifestSha256=self.before, consumerSha256=self.executable,
            argv=['dotnet', str(dll), settings['Role'], str(self.manifest), str(self.receipt)], joined=False, killedOnFailure=False)
        try:
            write(folder/'launch.json', self.launch)
            self.reader = threading.Thread(target=self._read, daemon=True); self.reader.start()
        except BaseException:
            self.child.kill(); self.child.wait(timeout=10); self.error.close(); raise

    def _read(self):
        with (self.folder/'stdout.jsonl').open('w', encoding='utf-8', newline='\n') as output:
            for line in self.child.stdout:
                output.write(line); output.flush(); self.lines.put(line)
        self.lines.put(None)

    def until(self, kind, timeout=60):
        deadline = time.monotonic()+timeout
        while True:
            for event in self.events:
                if event['Kind'] == kind: return event['Value']
            remaining = deadline-time.monotonic(); require(remaining > 0, 'bounded role event '+kind)
            line = self.lines.get(timeout=remaining)
            require(line is not None, 'native role exited before '+kind+'; see '+str(self.folder/'stderr.log'))
            value = json.loads(line)
            require(value['Pid'] == self.child.pid, 'controller-observed event PID')
            self.events.append(value)

    def send(self, command):
        self.child.stdin.write(command+'\n'); self.child.stdin.flush()

    def join(self, stop=False):
        if stop: self.send('stop')
        try: code = self.child.wait(timeout=35)
        except subprocess.TimeoutExpired:
            self.launch['killedOnFailure'] = True; self.child.kill(); self.child.wait(timeout=10); raise
        finally:
            self.reader.join(timeout=5); require(not self.reader.is_alive(), 'joined stdout reader'); self.error.close()
            self.launch.update(joined=True, nativeExit=self.child.returncode)
            write(self.folder/'launch.json', self.launch)
        require(code == 0, 'graceful joined native role '+self.settings['Role']+'; see '+str(self.folder/'stderr.log'))
        # Collect every remaining observer event after the reader has joined.
        while not self.lines.empty():
            line = self.lines.get()
            if line is not None:
                event = json.loads(line); require(event['Pid'] == self.child.pid, 'joined event PID'); self.events.append(event)
        receipt = json.loads(self.receipt.read_bytes())
        validate_receipt(receipt, self.settings, self.launch, self.packages, self.dll, self.consumer)
        require(self.before == sha(self.manifest.read_bytes()) and self.executable == sha(self.dll.read_bytes()), 'unchanged launched bytes')
        return receipt

    def close(self):
        gate = self.settings.get('Gate')
        if gate: Path(gate).write_text('release', encoding='ascii')
        if self.child.poll() is None:
            try: self.send('stop'); self.child.wait(timeout=30)
            except (OSError, subprocess.TimeoutExpired):
                self.launch['killedOnFailure'] = True; self.child.kill(); self.child.wait(timeout=10)
        self.reader.join(timeout=5); require(not self.reader.is_alive(), 'cleanup stdout reader joined'); self.error.close()
        self.child.stdin.close(); self.child.stdout.close()
        self.launch.update(joined=True, nativeExit=self.child.returncode)
        write(self.folder/'launch.json', self.launch)


def validate_receipt(receipt, settings, launch, packages, dll, consumer):
    require(receipt['Pid'] == launch['pid'] and receipt['Role'] == settings['Role'] and receipt['Nonce'] == settings['Nonce'] and
            receipt['Schema'] == settings['Schema'] and receipt['ManifestSha256'] == launch['manifestSha256'] and receipt['Disposed'], 'role launch/receipt identity')
    require(all(receipt[key] == settings.get(key) for key in ['Input','InstanceId','EventId']), 'role receipt original arguments')
    start = dt.datetime.fromisoformat(receipt['StartedAt'].replace('Z', '+00:00'))
    launched = dt.datetime.fromisoformat(launch['startedAt'])
    require(abs((start-launched).total_seconds()) < 10, 'observed process start boundary')
    required_host = settings['Role'] in {'preflight','seed','missing','compatible','drain'}
    require(receipt['Started'] == required_host and receipt['Stopped'] == required_host, 'actual role host start/stop')
    require(Path(receipt['Consumer']['Path']).resolve() == dll.resolve() and receipt['Consumer']['Sha256'] == consumer['Sha256'] and
            receipt['Consumer']['Mvid'] == consumer['Mvid'] and
            all(sha((dll.parent/name).read_bytes()) == digest for name,digest in consumer['Files'].items()), 'independently bound original consumer provenance')
    rows = receipt['Assemblies']; require({r['Name'] for r in rows} == PRODUCTS and len(rows) == len(PRODUCTS), 'mandatory loaded product closure')
    for row in rows:
        name = row['Name']; path = (dll.parent/(name+'.dll')).resolve()
        require(Path(row['Path']).resolve() == path and row['Sha256'] == packages[name]['assemblySha256'] and
                row['Mvid'] == packages[name]['assemblyMvid'] and sha(path.read_bytes()) == row['Sha256'], 'independently bound loaded provenance '+name)


class Database:
    def __init__(self, out, label='p06-binding', image='postgres:17'):
        self.out = out; self.container = None; self.password = uuid.uuid4().hex; self.admin_password = uuid.uuid4().hex; self.port = None
        self.run = uuid.uuid4().hex; self.cidfile = out/'owned-container.cid'
        self.label = label; self.image = image
        self.anonymous_volumes = []

    @staticmethod
    def volume_mounts(inspect):
        return sorted([dict(name=m.get('Name',''),destination=m['Destination']) for m in inspect['Mounts'] if m['Type']=='volume'],key=lambda m:m['name'])

    @staticmethod
    def validate_volume_mounts(volumes):
        require(len([m for m in volumes if m['destination']=='/var/lib/postgresql/data'])==1 and
                all(len(m['name'])==64 and all(c in '0123456789abcdef' for c in m['name']) for m in volumes),'owned anonymous PGDATA mount identity')

    def command(self, args, input=None, env=None):
        result = subprocess.run(args, input=input, env=env, text=True, encoding='utf-8', stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=45)
        require(result.returncode == 0, 'owned native database command: '+result.stderr[-1500:])
        return result.stdout.strip()

    def start(self):
        env = os.environ.copy(); env['POSTGRES_PASSWORD'] = self.admin_password
        self.container = self.command(['docker','run','-d','--rm','--cidfile',str(self.cidfile),
            '--label','orcacore.qualification='+self.label,'--label','orcacore.qualification.run='+self.run,
            '-e','POSTGRES_PASSWORD','-p','127.0.0.1::5432',self.image,
            '-c','fsync=on','-c','full_page_writes=on','-c','synchronous_commit=on'], env=env)
        require(len(self.container) == 64 and all(c in '0123456789abcdef' for c in self.container), 'owned full container ID')
        inspect = json.loads(self.command(['docker','inspect', self.container]))[0]
        self.port = int(inspect['NetworkSettings']['Ports']['5432/tcp'][0]['HostPort'])
        self.anonymous_volumes = self.volume_mounts(inspect)
        write(self.out/'container.json', dict(id=self.container, image=inspect['Image'], label=inspect['Config']['Labels'], port=self.port,anonymousVolumes=self.anonymous_volumes))
        self.validate_volume_mounts(self.anonymous_volumes)
        for _ in range(120):
            ready = subprocess.run(['docker','exec', self.container,'pg_isready','-h','127.0.0.1','-U','postgres'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=10)
            if ready.returncode == 0: break
            time.sleep(.25)
        else: raise AssertionError('PostgreSQL readiness bound')
        self.sql("create role binding_app login password '"+self.password+"';")
        identity = self.sql("select jsonb_build_object('version',version(),'system',system_identifier::text,'fsync',current_setting('fsync'), 'fullPageWrites',current_setting('full_page_writes'),'synchronousCommit',current_setting('synchronous_commit'), 'appRole', (select jsonb_build_object('superuser',rolsuper,'createRole',rolcreaterole,'createDatabase',rolcreatedb,'replication',rolreplication,'login',rolcanlogin) from pg_roles where rolname='binding_app')) from pg_control_system();")
        identity = json.loads(identity)
        require(identity['fsync'] == identity['fullPageWrites'] == identity['synchronousCommit'] == 'on', 'native durability settings')
        require(identity['appRole'] == dict(superuser=False,createRole=False,createDatabase=False,replication=False,login=True), 'restricted native app role')
        write(self.out/'database-identity.json', identity)

    def sql(self, sql):
        return self.command(['docker','exec','-i',self.container,'psql','-X','-qAt','-v','ON_ERROR_STOP=1','-U','postgres','-d','postgres'], sql)

    def connection(self):
        return f'Host=127.0.0.1;Port={self.port};Database=postgres;Username=binding_app;Password={self.password};Pooling=false;Timeout=10;Command Timeout=15'

    def frame(self, schema, path):
        require(schema.replace('_','').isalnum() and schema == schema.lower(), 'controlled SQL schema')
        raw = self.sql("""
create function pg_temp.frame(s text) returns jsonb language plpgsql as $$
declare r record; values_json jsonb; result jsonb := '{}'::jsonb;
begin
  for r in select tablename as name, false as seq from pg_tables where schemaname=s
    union all select sequencename, true from pg_sequences where schemaname=s order by name
  loop
    if r.seq then execute format('select jsonb_build_array(jsonb_build_object(''last_value'', last_value, ''is_called'', is_called)) from %I.%I',s,r.name) into values_json;
    else execute format('select coalesce(jsonb_agg(v order by v::text),''[]''::jsonb) from (select to_jsonb(t) v from %I.%I t) x',s,r.name) into values_json;
    end if;
    result := result || jsonb_build_object(case when r.seq then 'sequence:'||r.name else r.name end,values_json);
  end loop;
  return result;
end $$;
begin isolation level repeatable read read only;
set local timezone='UTC';
select pg_temp.frame('"""+schema+"""');
commit;
""")
        frame = json.loads(raw); require(set(frame) == RELATIONS, 'exact native table/sequence frame including empties')
        write(path, frame); return frame

    def close(self):
        if not self.container and self.cidfile.exists(): self.container = self.cidfile.read_text(encoding='ascii').strip()
        if not self.container:
            self.container = self.command(['docker','ps','-aq','--no-trunc','--filter','label=orcacore.qualification.run='+self.run]) or None
        if self.container:
            require(len(self.container) == 64 and all(c in '0123456789abcdef' for c in self.container), 'owned cleanup identifier')
            inspect = json.loads(self.command(['docker','inspect',self.container]))[0]
            require(inspect['Config']['Labels'].get('orcacore.qualification.run') == self.run, 'owned cleanup label')
            volumes = self.volume_mounts(inspect); errors = []; removed = False; volume_receipts = []
            try:
                self.validate_volume_mounts(volumes)
                require(not self.anonymous_volumes or volumes==self.anonymous_volumes,'owned volume identities unchanged since creation')
            except BaseException as error: errors.append(error)
            # A metadata check after ownership must not bypass disposal. Docker -v
            # removes this container's anonymous volumes; named/bind data is not pruned.
            command = ['docker','rm','-f','-v',self.container]
            try:
                result = self.command(command)
                require(result == self.container, 'owned container removed')
                remaining = self.command(['docker','ps','-aq','--no-trunc','--filter','id='+self.container])
                require(not remaining, 'owned container absent after join'); removed = True
            except BaseException as error: errors.append(error)
            for volume in volumes:
                receipt = dict(volume,removed=False)
                try:
                    require(len(volume['name'])==64 and all(c in '0123456789abcdef' for c in volume['name']),'owned volume query identifier')
                    for attempt in range(5):
                        names = self.command(['docker','volume','ls','-q','--filter','name='+volume['name']]).splitlines()
                        if volume['name'] not in names: receipt['removed'] = True; break
                        time.sleep(.1)
                    require(receipt['removed'],'owned anonymous volume absent after removal')
                except BaseException as error: errors.append(error)
                volume_receipts.append(receipt)
            write(self.out/'cleanup.json',dict(container=self.container,removed=removed,command=command,
                anonymousVolumes=volume_receipts,errors=[str(error) for error in errors]))
            if errors: raise BaseExceptionGroup('owned database cleanup failed',errors)


def wait_frame(database, schema, path, predicate, timeout=45):
    deadline = time.monotonic()+timeout
    while True:
        frame = database.frame(schema, path)
        if predicate(frame): return frame
        require(time.monotonic() < deadline, 'bounded native phase '+path.name)
        time.sleep(.15)


def rows_equal(actual, expected, name):
    require(set(actual) == set(expected), name+' complete relation set')
    for table in expected:
        require(sorted(map(canonical, actual[table])) == sorted(map(canonical, expected[table])), name+' '+table)


def only(rows, name):
    require(len(rows) == 1, name+' exactly one row'); return rows[0]


def binary(value):
    require(isinstance(value, str) and value.startswith('\\x'), 'native bytea encoding')
    return bytes.fromhex(value[2:])


def instant(value):
    return dt.datetime.fromisoformat(value.replace('Z', '+00:00'))


TURN = 'sequence:orcacore_outbox_worker_turn_seq'


def verify_catalog(frame, definitions, name):
    # Both qualification clients use int inputs and exactly one typed event per definition.
    rows = frame['orcacore_contract_bindings']
    catalog = {}
    for row in rows:
        key = binary(row['key_bytes'])
        require(binary(row['key_digest']).hex() == sha(key), name+' key digest')
        catalog[key.decode('utf-16-le')] = row['canonical']
    require(len(catalog) == len(rows) == 2*len(definitions), name+' exact key count')
    schema = '{"format":1,"codec":"orcacore-json-v1","type":{"kind":"int32","nullable":false}}'
    for descriptor, event, writer in definitions:
        key = uuid.UUID(descriptor['definition_id']).hex+'/'+str(descriptor['definition_version'])
        require('definition/'+key in catalog and catalog.get('event/1/'+event) == schema, name+' exact keys and schema')
        raw = catalog['definition/'+key]
        binding = json.loads(raw)
        manifest = binding['manifest']
        require(binding['plan'] == descriptor['fingerprint'] and manifest['mode'] == 'durable' and
                binding['digest'] == sha(json.dumps(manifest, separators=(',',':')).encode()), name+' plan and contract digest')
        wire = only(manifest['events'], name+' event')
        require(wire['name'] == event and wire['version'] == 1 and wire['writer'] is writer and
                not wire['signalOnly'] and wire['schema'] == json.loads(schema), name+' typed event')
        starts = [r['payload'] for r in frame['orcacore_events'] if r['event_type'] == 'WorkflowStartedEvent' and
                  r['payload']['definitionId'] == descriptor['definition_id']]
        require(starts, name+' start proof')
        for start in starts:
            row = only([r for r in frame['orcacore_start_idempotency'] if r['instance_id'] == start['instanceId']], name+' start')
            require(start['contractDigest'] == row['contract_digest'] == binding['digest'] and
                    start['inputSchemaDigest'] == row['input_schema_digest'] == sha(schema.encode()), name+' start digests')


def match_metadata(expected, actual, instance, continued, resumed):
    # One ingress turn takes and releases the original owner, leaving a pending drive.
    def owner(frame):
        return only([r for r in frame['orcacore_instance_authority'] if r['instance_id'] == instance], 'matched owner')
    previous, observed = owner(expected), owner(actual)
    prior, current = (json.loads(r['payload']) for r in [previous, observed])
    require(not prior['DrivePending'] and prior['Current'] is None and prior['RecoverAt'] is None and
            instant(current['Floor']) >= instant(prior['Floor']) and instant(current['Until']) > instant(current['Floor']),
            'matched owner granted and released')
    prior.update(Epoch=prior['Epoch']+1, Until=current['Until'], Floor=current['Floor'],
                 RecoverAt=current['Floor'], DrivePending=True)
    require(current == prior and instant(observed['recover_at']) == instant(current['RecoverAt']), 'matched owner exact wake')
    previous.update(payload=observed['payload'], recover_at=observed['recover_at'])
    sequence = only(expected[TURN], 'matched worker sequence')
    turn = sequence['last_value']
    require(sequence['is_called'] and continued['worker_turn'] == turn+1 and resumed['worker_turn'] == turn+2 and
            continued['worker_instance_id'] == instance and resumed['worker_instance_id'] is None, 'matched worker order')
    sequence.update(last_value=turn+2)


def event_after(before, after, kind, instance, version):
    prior = {r['event_id']:r for r in before['orcacore_events']}
    event = only([r for r in after['orcacore_events'] if r['event_id'] not in prior], kind)
    payload = event['payload']
    require(event['event_type'] == kind and event['stream_id'] == instance and event['version'] == version and
            payload['instanceId'] == instance and payload['eventId'] == event['event_id'] and
            payload['commandId'] == payload['causationId'] and payload['eventId'] != payload['commandId'], kind+' identity/version/causation')
    uuid.UUID(payload['commandId']); uuid.UUID(payload['eventId'])
    require(instant(payload['occurredAt']) == instant(event['occurred_at']), kind+' native UTC occurrence precision')
    return event


def lifecycle(row, name, event, projection):
    require(row['kind'] == 'workflow-lifecycle-v1' and row['instance_id'] == event['stream_id'] and row['state'] == 'Pending' and
            row['dispatch_attempt'] == 0 and all(row[k] is None for k in ['claimed_until','poison_code','poison_detail',
                'dag_run_owner','dag_run_subscription_id','recipient_host_id','observer_version']), name+' exact fresh outbox metadata')
    p = event['payload']
    expected = dict(version=1, publicationId=row['outbox_record_id'], lifecycleName=name, sourceEventId=event['event_id'],
        sourceEventType=event['event_type'], sourceStreamVersion=event['version'], commitStreamVersion=event['version'],
        instanceId=event['stream_id'], definitionId=projection['definition_id'], definitionVersion=projection['definition_version'],
        committedStatus=projection['status'], parentInstanceId=p['parentInstanceId'], rootInstanceId=p['rootInstanceId'],
        commandId=p['commandId'], causationId=p['causationId'], occurredAt=p['occurredAt'], stepPath=None,
        errorSummary=p.get('errorSummary'), stepOperationId=None, attemptNumber=None)
    require(json.loads(binary(row['payload'])) == expected, name+' exact lifecycle payload binding')


def verify_case(proof):
    require(proof['arm'] in {'missing','compatible'}, 'recognized binding arm')
    before, matched, claimed, final = [proof[k] for k in ['before','matched','claimed','final']]
    require(all(set(f) == RELATIONS for f in [before,matched,claimed,final]), 'mandatory native relation coverage')
    instance = proof['instance']; continuation = proof['continuation']; input_value = proof['seed']['Input']
    start = only([r for r in before['orcacore_events'] if r['event_type'] == 'WorkflowStartedEvent'], 'original start')['payload']
    wait = only(before['orcacore_active_wait_projections'], 'original active wait')
    require(wait['instance_id'] == instance and wait['event_name'] == 'p06.binding.release' and wait['event_contract_version'] == 1 and
            wait['correlation_id'] == 'binding-'+str(input_value) and wait['status'] == 'Active', 'original business wait binding')
    checkpoint = only(before['orcacore_checkpoints'], 'original checkpoint')
    require(checkpoint['instance_id'] == instance and checkpoint['content_type'] == 'application/vnd.orcacore.durable-envelope.v2+json', 'original V2 checkpoint')
    envelope = json.loads(binary(checkpoint['payload'])); binding = envelope['planBinding']
    require(envelope['envelopeVersion'] == 2 and envelope['instanceId'] == instance and proof['seed']['Result']['InstanceId'] == instance,
            'original checkpoint/seed instance identity')
    require(binding['definitionId'] == start['definitionId'] and binding['definitionVersion'] == start['definitionVersion'] and
            binding['planFingerprint'] == start['definitionFingerprint'], 'original checkpoint/start descriptor binding')
    registration = dict(definition_id=start['definitionId'], definition_version=start['definitionVersion'],
                        fingerprint=start['definitionFingerprint'])
    verify_catalog(before, [(registration, 'p06.binding.release', False)], 'original registered definition binding')
    require(json.loads(base64.b64decode(start['inputPayload'])) == input_value and
            all(r['state'] == 'Dispatched' for r in before['orcacore_outbox']), 'original typed start and drained outbox')
    original_version = only(before['orcacore_stream_heads'], 'original stream head')['stream_version']
    projection = only(before['orcacore_instance_projections'], 'original projection')
    require(projection['instance_id'] == instance and projection['stream_version'] == original_version and projection['status'] == 'Waiting' and
            projection['definition_id'] == start['definitionId'] and projection['definition_version'] == start['definitionVersion'] and
            checkpoint['stream_version'] == original_version and start['instanceId'] == instance and start['idempotencyKey'] == proof['seed']['Nonce'], 'original head/projection/start binding')
    require(only(before['orcacore_start_idempotency'], 'original start key') == dict(idempotency_key=proof['seed']['Nonce'],instance_id=instance,
            definition_id=start['definitionId'],definition_version=start['definitionVersion'],definition_fingerprint=start['definitionFingerprint'],
            input_fingerprint=start['inputFingerprint'], input_schema_digest=start['inputSchemaDigest'],
            contract_digest=start['contractDigest']), 'exact original start idempotency row')
    match = event_after(before, matched, 'WorkflowWaitMatchedEvent', instance, original_version+1)
    mp = match['payload']; inbox = only(matched['orcacore_inbox'], 'matched inbox')
    route = 'direct|'+instance+'|1|'+base64.b64encode(b'p06.binding.release').decode()+'|'+base64.b64encode(wait['correlation_id'].encode()).decode()
    require(mp['waitId'] == wait['wait_id'] and mp['matchedEventId'] == proof['event'] and mp['eventName'] == wait['event_name'] and
            mp['eventContractVersion'] == 1 and mp['correlationId'] == wait['correlation_id'] and
            json.loads(base64.b64decode(mp['payload'])) == input_value and mp['payloadContentType'] == 'orcacore-json-v1' and
            mp['originalCausationEventId'] is None and instant(mp['originalOccurredAt']) == instant(inbox['occurred_at']), 'original match event/wait/payload')
    require(inbox['event_id'] == proof['event'] and inbox['instance_id'] == instance and inbox['route_instance_id'] == instance and
            inbox['state'] == 'Applied' and inbox['route_key'] == route and inbox['route_kind'] == 'direct' and
            inbox['event_name'] == wait['event_name'] and inbox['event_contract_version'] == 1 and inbox['correlation_id'] == wait['correlation_id'] and
            json.loads(binary(inbox['payload'])) == input_value and inbox['payload_content_type'] == 'orcacore-json-v1' and
            inbox['poison_code'] is None and inbox['poison_detail'] is None and inbox['acceptance_sequence'] == 1, 'native Applied direct inbox')
    require(inbox['causation_event_id'] is None and inbox['route_definition_id'] is None and inbox['route_definition_version'] is None and
            inbox['start_idempotency_key'] is None and inbox['workflow_input_content_type'] is None and inbox['workflow_input_payload'] is None and
            inbox['handoff_failure_count'] == 0 and inbox['handoff_retry_not_before'] is None and
            instant(inbox['occurred_at']) == instant(proof['workerSettings']['OccurredAt']), 'exact original ingress fields')
    expected = copy.deepcopy(before)
    expected['orcacore_events'].append(match); expected['orcacore_active_wait_projections'] = []
    expected['orcacore_stream_heads'][0]['stream_version'] = original_version+1
    projected = expected['orcacore_instance_projections'][0]
    projected.update(status='Running', stream_version=original_version+1, updated_at=match['occurred_at'], last_active_at=match['occurred_at'])
    expected['orcacore_inbox'] = [inbox]
    require(not before['orcacore_inbox'], 'no prior inbox rows')
    route_rows = expected['orcacore_inbox_routes']
    for row in route_rows:
        row['revision'] += 2 if row['route_key'] == route else 1
    route_rows.append(dict(route_key='direct-target|'+instance, revision=0))
    expected['sequence:orcacore_inbox_delivery_sequence'] = [dict(last_value=1, is_called=True)]
    prior_outbox = {r['outbox_record_id']:r for r in before['orcacore_outbox']}
    fresh = [r for r in matched['orcacore_outbox'] if r['outbox_record_id'] not in prior_outbox]
    require(len(fresh) == 2, 'only matched Continue and InstanceResumed added')
    continued = only([r for r in fresh if r['kind'] == 'continue'], 'matched continuation')
    require(continued['outbox_record_id'] == continuation and continued['instance_id'] == instance and continued['state'] == 'Pending' and
            continued['dispatch_attempt'] == 0 and all(continued[k] is None for k in ['claimed_until','poison_code','poison_detail',
                'dag_run_owner','dag_run_subscription_id','recipient_host_id','observer_version']), 'exact unclaimed matched continuation')
    require(json.loads(binary(continued['payload'])) == dict(instanceId=instance, occurredAt=mp['occurredAt'], notBefore=None), 'matched continuation payload')
    resumed = only([r for r in fresh if r['kind'] == 'workflow-lifecycle-v1'], 'matched lifecycle')
    lifecycle(resumed, 'InstanceResumed', match, projected)
    expected['orcacore_outbox'].extend(fresh)
    match_metadata(expected, matched, instance, continued, resumed)
    rows_equal(matched, expected, 'ingress exact frame')

    ledger_before = [json.loads(line) for line in proof['ledgerBefore'].splitlines()]
    ledger_after = [json.loads(line) for line in proof['ledgerAfter'].splitlines()]
    require(any(r['Phase'] == 'init' for r in ledger_before) and sum(r['Phase'] == 'enter' for r in ledger_before) == 1 and
            all(r['Phase'] in {'init','enter'} and r['Pid'] == proof['seed']['Pid'] and r['Nonce'] == proof['seed']['Nonce'] for r in ledger_before), 'seed author ledger')
    if proof['arm'] == 'missing':
        verify_deferral(proof, start, binding, ledger_before, ledger_after)
        return

    claim = proof['claim']; require(claim is not None, 'actual committed claim evidence')
    require(claim['ContinueId'] == continuation and claim['InstanceId'] == instance and claim['DispatchAttempt'] == 1 and
            claim['NotBefore'] is None and claim['OccurredAt'] == mp['occurredAt'] and claim['PayloadSha256'] == sha(binary(continued['payload'])), 'original claim identity/payload')
    hours, minutes, seconds = map(float, claim['LeaseDuration'].split(':'))
    lease = dt.timedelta(hours=hours, minutes=minutes, seconds=seconds)
    expected = copy.deepcopy(matched)
    claimed_row = only([r for r in expected['orcacore_outbox'] if r['outbox_record_id'] == continuation], 'claimed record')
    observed_claim = only([r for r in claimed['orcacore_outbox'] if r['outbox_record_id'] == continuation], 'native claimed record')
    # Provider time, not the consumer's wall clock, determines the lease boundary.
    require(lease == dt.timedelta(minutes=5) and
            instant(proof['dbBefore']) <= instant(observed_claim['claimed_until'])-lease <= instant(proof['dbAfter']),
            'actual native lease bounded by independent provider samples')
    sequence = only(expected[TURN], 'claim worker sequence')
    sequence['last_value'] += 1
    claimed_row.update(state='Claimed', dispatch_attempt=1, claimed_until=observed_claim['claimed_until'],
                       worker_turn=sequence['last_value'])
    rows_equal(claimed, expected, 'committed claim exact frame')
    verify_compatible(proof, mp, ledger_before, ledger_after)


def verify_deferral(proof, start, binding, ledger_before, ledger_after):
    continuation = proof['continuation']
    marks = [e for e in proof['workerEvents'] if e['Kind'] in {'mark','mark-poisoned','release'} and e['Value']['Id'] == continuation]
    skipped = [r['Value'] for r in proof['workerEvents'] if r['Kind'] == 'skipped']
    require(skipped == [dict(ContinueId=continuation, InstanceId=proof['instance'], Count=0)], 'missing binding observed filtered poll')
    require(proof['claim'] is None and not marks and not any(r['Kind']=='claim' for r in proof['workerEvents']),
            'missing binding never claims or settles')
    rows_equal(proof['claimed'], proof['matched'], 'filtered poll exact frame')
    rows_equal(proof['final'], proof['matched'], 'deferred exact frame')
    require(ledger_after == ledger_before, 'missing binding executes no author callback')
    missing = [r['Value'] for r in proof['workerEvents'] if r['Kind'] == 'missing-reference']
    require(len(missing) == 1 and missing[0]['Code'] == 'WF-DEFINITION-NOT-REGISTERED' and
            missing[0]['DefinitionId'] == start['definitionId'] and missing[0]['DefinitionVersion'] == start['definitionVersion'] and
            missing[0]['DefinitionFingerprint']['Value'] == binding['planFingerprint'], 'actual empty catalog exact reference failure')


def verify_compatible(proof, match, ledger_before, ledger_after):
    final = proof['final']; instance = proof['instance']
    prior = {r['event_id']:r for r in proof['claimed']['orcacore_events']}
    actual_events = {r['event_id']:r for r in final['orcacore_events']}
    require(all(actual_events.get(ident) == row for ident,row in prior.items()), 'compatible preserves original immutable event prefix')
    new_events = sorted([r for r in final['orcacore_events'] if r['event_id'] not in prior], key=lambda r:r['version'])
    require([r['event_type'] for r in new_events] == ['WorkflowExecutionPositionChangedEvent','WorkflowResumeConsumedEvent',
            'WorkflowStepCompletedEvent','WorkflowCompletedEvent','WorkflowTerminalEvent'] and
            all(r['stream_id'] == instance and r['payload']['instanceId'] == instance for r in new_events) and
            [r['version'] for r in new_events] == list(range(match_version:=proof['claimed']['orcacore_stream_heads'][0]['stream_version']+1,match_version+5)), 'compatible exact terminal fact sequence')
    resumed = [r for r in final['orcacore_events'] if r['event_type'] == 'WorkflowResumeConsumedEvent']
    require(len(resumed) == 1 and resumed[0]['stream_id'] == instance and resumed[0]['payload']['waitId'] == match['waitId'], 'compatible consumes original wait once')
    require(not any(r['event_type'] in {'WorkflowParkedEvent','WorkflowFailedEvent'} for r in final['orcacore_events']), 'compatible terminal has no park/failure')
    projection = only(final['orcacore_instance_projections'], 'compatible terminal projection')
    require(projection['instance_id'] == instance and projection['status'] == 'Completed' and not final['orcacore_active_wait_projections'], 'compatible original instance completed')
    require(ledger_after[:len(ledger_before)] == ledger_before and [r['Phase'] for r in ledger_after[len(ledger_before):]] == ['resume','output'] and
            all(r['Pid'] == proof['worker']['Pid'] and r['Nonce'] == proof['worker']['Nonce'] for r in ledger_after[len(ledger_before):]), 'compatible resume/output exactly once in cold worker')
    output = dict(Number=proof['seed']['Input'], EnteredPid=proof['seed']['Pid'], ResumedPid=proof['worker']['Pid'])
    require(proof['worker']['Result'] == output and proof['cold']['Result'] == output, 'compatible cold typed original output')
    require(final['orcacore_inbox'] == proof['claimed']['orcacore_inbox'], 'compatible exact original Applied inbox')
    outbox = {r['outbox_record_id']:r for r in final['orcacore_outbox']}
    claimed_turn = only(proof['claimed'][TURN], 'compatible claimed turn')['last_value']
    for row in proof['claimed']['orcacore_outbox']:
        expected = dict(row)
        if row['state'] != 'Dispatched': expected.update(state='Dispatched', claimed_until=None, dispatch_attempt=1)
        if row['state'] == 'Pending':
            actual = outbox.get(row['outbox_record_id'])
            require(actual and actual['worker_turn'] > claimed_turn, 'compatible lifecycle newly claimed')
            expected.update(worker_turn=actual['worker_turn'])
        require(outbox.get(row['outbox_record_id']) == expected, 'compatible preserves and settles original outbox '+row['kind'])
    require(outbox and all(r['state'] == 'Dispatched' and r['claimed_until'] is None for r in outbox.values()), 'compatible continuations and lifecycle settled')
    verify_turns(proof['claimed'], final)
    marks = [r['Value'] for r in proof['workerEvents'] if r['Kind'] in {'mark','mark-poisoned','release'} and r['Value']['Id'] == proof['continuation']]
    require(marks == [dict(Id=proof['continuation'],Attempt=1,State='Dispatched',Applied=True)], 'compatible original continue successful matching mark')
    head = only(final['orcacore_stream_heads'], 'compatible final head')
    checkpoint = only(final['orcacore_checkpoints'], 'compatible final checkpoint')
    require(head == dict(instance_id=instance,stream_version=new_events[-1]['version']) and
            checkpoint['instance_id'] == instance and checkpoint['stream_version'] == head['stream_version'] == projection['stream_version'] and
            checkpoint['status'] == 'Completed', 'compatible final head/projection/checkpoint agree')
    old_envelope = json.loads(binary(proof['claimed']['orcacore_checkpoints'][0]['payload']))
    envelope = json.loads(binary(checkpoint['payload']))
    require(envelope['instanceId'] == instance and envelope['envelopeVersion'] == 2 and envelope['planBinding'] == old_envelope['planBinding'] and
            not checkpoint['runtime_state']['pendingResumes'] and not checkpoint['runtime_state']['activeWaits'] and
            not checkpoint['runtime_state']['activeTimers'] and not checkpoint['runtime_state']['activeResourceTickets'], 'compatible original binding with no pending obligations')
    expected_routes = copy.deepcopy(proof['claimed']['orcacore_inbox_routes'])
    only([r for r in expected_routes if r['route_key'] == 'direct-target|'+instance], 'compatible terminal target revision')['revision'] += 1
    require(sorted(map(canonical,final['orcacore_inbox_routes'])) == sorted(map(canonical,expected_routes)), 'compatible exact terminal target route revision')
    verify_terminal_owners(proof['claimed'], final)
    allowed = {'orcacore_events','orcacore_stream_heads','orcacore_checkpoints','orcacore_instance_projections',
               'orcacore_outbox','orcacore_inbox_routes','orcacore_instance_authority',TURN}
    for table in RELATIONS-allowed:
        require(final[table] == proof['claimed'][table], 'compatible unrelated relation preserved '+table)


def verify_turns(before, final):
    # An insert and every successful claim each consume one turn in these isolated runs.
    def count(frame):
        attempts = [r['dispatch_attempt'] for r in frame['orcacore_outbox']]
        require(all(type(n) is int and n >= 0 for n in attempts), 'valid dispatch attempt counters')
        return len(attempts) + sum(attempts)
    initial = only(before[TURN], 'original turn')['last_value']
    require(type(initial) is int and initial > 0 and before[TURN][0]['is_called'] is True, 'valid original worker sequence')
    total = initial + count(final) - count(before)
    prior = {r['outbox_record_id']:r for r in before['orcacore_outbox']}
    current = {r['outbox_record_id']:r for r in final['orcacore_outbox']}
    require(len(prior) == len(before['orcacore_outbox']) and len(current) == len(final['orcacore_outbox']) and
            prior.keys() <= current.keys(), 'original outbox identities retained')
    for ident, row in current.items():
        old = prior.get(ident)
        turn = row['worker_turn']
        # Settling an already claimed row keeps its turn. Inserting or reclaiming
        # must use a fresh value from this run's sequence.
        require(type(turn) is int and 0 < turn <= total and row['dispatch_attempt'] > 0,
                'worker turn in original or fresh range')
        if old is None or row['dispatch_attempt'] > old['dispatch_attempt']:
            require(turn > initial, 'fresh worker turn must follow original sequence')
        else:
            require(turn == old['worker_turn'] <= initial and row['dispatch_attempt'] == old['dispatch_attempt'],
                    'previous worker turn and attempt retained')
    turns = [r['worker_turn'] for r in final['orcacore_outbox']]
    require(final[TURN] == [dict(last_value=total, is_called=True)] and max(turns) == total and
            len(turns) == len(set(turns)), 'exact consumed worker turns')


def verify_terminal_owners(before, final):
    def owners(frame):
        rows = frame['orcacore_instance_authority']
        result = {r['instance_id']:r for r in rows}
        require(len(rows) == len(result), 'unique instance authorities')
        return result
    original, current = owners(before), owners(final)
    store = only(before['orcacore_execution_store'], 'execution store')['incarnation']
    require(current.keys() == original.keys() == {r['instance_id'] for r in before['orcacore_instance_projections']},
            'original owners preserved')
    for instance, row in current.items():
        prior = original[instance]
        old, new = (json.loads(r['payload']) for r in [prior, row])
        require(row == dict(prior, payload=row['payload'], recover_at=None) and
                new['Store'] == store and new['Instance'] == instance and
                all(old[k] == new[k] for k in ['Store','Instance','Partition','Activation','Control','ControlRevision','WorkflowDeadline']) and
                (row == prior if old['Terminal'] else new['Epoch'] > old['Epoch']) and
                instant(new['Floor']) >= instant(old['Floor']) and new['Terminal'] is True and
                all(new[k] is False for k in ['DrivePending','Reserved','PendingFailure','CleanupPending','Purged']) and
                all(new[k] is None for k in ['Current','RecoverAt','AcknowledgeBy']) and not new['Attempts'],
                'terminal owner retains activation and has no wake or grant')
        activity = new['Activity']
        require(all(activity.get(k) == v for k,v in old['Activity'].items()) and
                (old['Terminal'] or len(activity) == 2), 'original activity and both business steps retained')
        for key, evidence in activity.items():
            dispatch = evidence['Dispatch']
            grant = dispatch['Grant']
            require(dispatch['Id'] == key and grant['Instance'] == instance and grant['Store'] == store and
                    0 < grant['Epoch'] <= new['Epoch'] and evidence['Returned'] is not None and
                    instant(evidence['Returned']) <= instant(new['Floor']), 'terminal activity returned under original owner')


def leak_reservation(proof):
    row = proof['final']['orcacore_instance_authority'][0]
    row['payload'] = canonical(dict(json.loads(row['payload']), Reserved=True))


def invalidate_fresh_turn(proof):
    initial = proof['claimed'] if 'claimed' in proof else proof['beforeIngress']
    original = {r['outbox_record_id'] for r in initial['orcacore_outbox']}
    next(r for r in proof['final']['orcacore_outbox'] if r['outbox_record_id'] not in original)['worker_turn'] = -1


def negative_controls(runs, packages, dll, consumer):
    original = only([r for r in runs if r['arm'] == 'missing'], 'missing positive control')
    controls = []
    def rejected(name, mutate, property_name, positive=original):
        candidate = copy.deepcopy(positive); mutate(candidate)
        try: verify_case(candidate)
        except AssertionError as error:
            require(str(error).startswith(property_name), 'exact intended artifact failure '+name+': '+str(error))
            controls.append(dict(name=name, decision='ExpectedRed', property=str(error)))
        else: raise AssertionError('survived artifact control '+name)
        verify_case(positive)
    compatible = only([r for r in runs if r['arm'] == 'compatible'], 'compatible positive control')
    rejected('missing-claim', lambda p:p.update(claim=None), 'actual committed claim evidence', compatible)
    rejected('missing-poll', lambda p:p.update(workerEvents=[r for r in p['workerEvents'] if r['Kind']!='skipped']), 'missing binding observed filtered poll')
    rejected('changed-contract-key', lambda p:p['before']['orcacore_contract_bindings'][0].update(key_digest='\\x'+'00'*32), 'original registered definition binding key digest')
    rejected('incorrect-turn', lambda p:p['final'][TURN][0].update(last_value=0), 'exact consumed worker turns', compatible)
    rejected('invalid-fresh-turn', invalidate_fresh_turn, 'worker turn in original or fresh range', compatible)
    rejected('leaked-terminal-reservation', leak_reservation, 'terminal owner retains activation', compatible)
    rejected('unexpected-park', lambda p:p['final']['orcacore_events'].append(dict(event_type='WorkflowParkedEvent')), 'deferred exact frame orcacore_events')
    rejected('wrong-binding', lambda p:p['final']['orcacore_contract_bindings'][0].update(canonical='foreign'), 'deferred exact frame orcacore_contract_bindings')
    rejected('wrong-route-revision', lambda p:next(r for r in p['final']['orcacore_inbox_routes'] if r['route_key'].startswith('direct|')).update(revision=-1), 'deferred exact frame orcacore_inbox_routes')
    rejected('poisoned-inbox', lambda p:p['final']['orcacore_inbox'][0].update(state='Poisoned'), 'deferred exact frame orcacore_inbox')
    rejected('checkpoint-write', lambda p:p['final']['orcacore_checkpoints'][0].update(runtime_state={}), 'deferred exact frame orcacore_checkpoints')
    rejected('lost-retry', lambda p:next(r for r in p['final']['orcacore_outbox'] if r['outbox_record_id']==p['continuation']).update(state='Dispatched'), 'deferred exact frame orcacore_outbox')
    rejected('false-retry', lambda p:p['workerEvents'].append(dict(Kind='mark', Value=dict(Id=p['continuation'], State='Retryable', Applied=True))), 'missing binding never claims or settles')
    rejected('duplicate-author-entry', lambda p:p.update(ledgerAfter=p['ledgerAfter']+canonical(dict(Phase='resume',Pid=p['worker']['Pid']))+'\n'), 'missing binding executes no author callback')
    rejected('compatible-lost-continue', lambda p:p['final'].update(orcacore_outbox=[r for r in p['final']['orcacore_outbox'] if r['outbox_record_id']!=p['continuation']]), 'compatible preserves and settles original outbox continue', compatible)
    rejected('compatible-substituted-inbox', lambda p:p['final']['orcacore_inbox'][0].update(event_id='foreign-event'), 'compatible exact original Applied inbox', compatible)
    rejected('compatible-lost-history-prefix', lambda p:p['final'].update(orcacore_events=[r for r in p['final']['orcacore_events'] if r['event_type']!='WorkflowStartedEvent']), 'compatible preserves original immutable event prefix', compatible)
    rejected('compatible-wrong-target-revision', lambda p:next(r for r in p['final']['orcacore_inbox_routes'] if r['route_key'].startswith('direct-target|')).update(revision=0), 'compatible exact terminal target route revision', compatible)
    receipt = copy.deepcopy(original['worker']); receipt['Assemblies'][0]['Sha256'] = '0'*64
    # Reuse the real launch/manifest and exercise the same receipt validator.
    try:
        validate_receipt(receipt, original['workerSettings'], original['workerLaunch'], packages, dll, consumer)
    except AssertionError as error:
        require(str(error).startswith('independently bound loaded provenance'), 'intended foreign loaded-byte assertion')
        controls.append(dict(name='foreign-loaded-provenance',decision='ExpectedRed',property=str(error)))
    else: raise AssertionError('survived foreign provenance control')
    verify_case(original)
    validate_receipt(original['worker'], original['workerSettings'], original['workerLaunch'], packages, dll, consumer)
    for field,value in [('Sha256','0'*64),('Mvid',str(uuid.UUID(int=0)))]:
        receipt = copy.deepcopy(original['worker']); receipt['Consumer'][field] = value
        try: validate_receipt(receipt, original['workerSettings'], original['workerLaunch'], packages, dll, consumer)
        except AssertionError as error:
            require(str(error) == 'independently bound original consumer provenance', 'intended foreign consumer identity assertion')
            controls.append(dict(name='foreign-consumer-'+field.lower(),decision='ExpectedRed',property=str(error)))
        else: raise AssertionError('survived foreign consumer '+field)
        validate_receipt(original['worker'], original['workerSettings'], original['workerLaunch'], packages, dll, consumer)
    return controls


def execute_cases(dll, packages, consumer, out):
    database = Database(out); children = []; runs = []
    def role(folder, settings):
        child = Role(dll, folder, settings, database.connection(), packages, consumer); children.append(child); return child
    try:
        database.start()
        for arm in ['missing', 'compatible']:
            folder = out/arm; folder.mkdir()
            schema = 'binding_'+arm
            database.sql('create schema '+schema+' authorization binding_app;')
            ledger = folder/'author.jsonl'; ledger.write_bytes(b'')
            settings = dict(Role='preflight', Nonce=uuid.uuid4().hex, Schema=schema, Ledger=str(ledger), Input=41)
            preflight = role(folder/'preflight', settings); preflight.join()
            settings = dict(settings, Role='seed', Nonce=uuid.uuid4().hex)
            seed = role(folder/'seed', settings); seed_result = seed.until('seed'); seed.until('ready')
            seeded = wait_frame(database, schema, folder/'seed-draining.json', lambda f:
                len(f['orcacore_active_wait_projections']) == 1 and all(r['state'] == 'Dispatched' for r in f['orcacore_outbox']))
            seed_receipt = seed.join(stop=True)
            before = database.frame(schema, folder/'before-ingress.json'); ledger_before = ledger.read_bytes()
            write(folder/'seed-ledger.json', json.loads('['+','.join(ledger_before.decode().splitlines())+']'))
            instance = seed_result['InstanceId']; event = 'binding-release-'+uuid.uuid4().hex
            occurred = dt.datetime.now(dt.timezone.utc).isoformat()
            settings = dict(settings, Role='ingress', Nonce=uuid.uuid4().hex, InstanceId=instance, EventId=event, OccurredAt=occurred)
            ingress = role(folder/'ingress', settings); ingress.until('accepted'); ingress_receipt = ingress.join()
            matched = database.frame(schema, folder/'matched.json')
            pending = [r for r in matched['orcacore_outbox'] if r['kind'] == 'continue' and r['state'] == 'Pending']
            require(len(pending) == 1, 'one new pending matched continuation')
            continuation = pending[0]['outbox_record_id']; gate = folder/'release-claim'
            settings = dict(settings, Role=arm, Nonce=uuid.uuid4().hex, Gate=str(gate), ContinueId=continuation)
            db_before = database.sql('select clock_timestamp();')
            worker = role(folder/'worker', settings)
            claim = None
            if arm == 'missing': worker.until('skipped')
            else: claim = worker.until('claim')
            worker.until('ready')
            db_after = database.sql('select clock_timestamp();')
            claimed = database.frame(schema, folder/'claimed.json')
            require(instant(db_after) < instant(db_before)+dt.timedelta(minutes=4), 'release claim well inside actual five-minute lease')
            gate.write_text('release', encoding='ascii')
            if arm == 'compatible':
                worker.send('output'); worker.until('output')
                settled = wait_frame(database, schema, folder/'settled-poll.json', lambda f:
                    all(r['state'] == 'Dispatched' for r in f['orcacore_outbox'] if r['kind'] == 'continue'))
            worker_receipt = worker.join(stop=True)
            drain_receipt = None
            if arm == 'compatible':
                drainer = role(folder/'drain', dict(settings, Role='drain', Nonce=uuid.uuid4().hex, Gate=None))
                drainer.until('ready')
                wait_frame(database, schema, folder/'drained-poll.json', lambda f:all(r['state'] == 'Dispatched' for r in f['orcacore_outbox']))
                drain_receipt = drainer.join(stop=True)
            final = database.frame(schema, folder/'final.json')
            # A cold, unstarted compatible host reads a completed typed output. It
            # must not execute another author callback or write any native row.
            cold_receipt = None
            if arm == 'compatible':
                cold = role(folder/'cold', dict(settings, Role='cold', Nonce=uuid.uuid4().hex, Gate=None))
                cold.until('output'); cold_receipt = cold.join()
                cold_frame = database.frame(schema, folder/'cold.json')
                require(cold_frame == final, 'cold typed output read leaves all rows and sequences unchanged')
            proof = dict(arm=arm, instance=instance, event=event, continuation=continuation, claim=claim,
                before=before, matched=matched, claimed=claimed, final=final, dbBefore=db_before, dbAfter=db_after,
                ledgerBefore=ledger_before.decode(), ledgerAfter=ledger.read_text(encoding='utf-8'),
                workerEvents=worker.events, workerSettings=settings, workerLaunch=worker.launch,
                seed=seed_receipt, ingress=ingress_receipt, worker=worker_receipt, drain=drain_receipt, cold=cold_receipt)
            write(folder/'proof.json', proof)
            verify_case(proof)
            runs.append(proof)
        require(len(children) == 10 and all(r.launch['joined'] and r.launch['nativeExit'] == 0 and not r.launch['killedOnFailure'] for r in children), 'all ten mandatory roles gracefully joined')
        controls = negative_controls(runs, packages, dll, consumer)
    finally:
        errors = []; primary = sys.exc_info()[1]
        for child in reversed(children):
            try: child.close()
            except BaseException as error: errors.append(error)
        try: database.close()
        except BaseException as error: errors.append(error)
        if errors: raise BaseExceptionGroup('native cleanup failures', ([primary] if primary else [])+errors)
    write(out/'qualification.json', dict(schemaVersion=1, decision='passed', arms=[r['arm'] for r in runs],
        controls=controls, scope='Current-package PostgreSQL continuation missing-binding deferral and compatible cold typed-output flank; no preview migration or release credit'))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--repo', type=Path, required=True); parser.add_argument('--feed', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True); parser.add_argument('--external', type=Path, required=True)
    parser.add_argument('--producer', required=True)
    args = parser.parse_args()
    repo = args.repo.resolve(); out = args.output.resolve(); require(not out.exists(), 'fresh evidence output'); out.mkdir(parents=True)
    dll, packages, consumer = prepare(repo, args.feed.resolve(), out, args.external.resolve(), args.producer)
    write(out/'prepared.json', dict(dll=str(dll), productProducer=args.producer, controllerSha256=sha(Path(__file__).read_bytes())))
    # Native cases and the exact frame oracle are defined below. A successful
    # preparation alone never produces a qualification receipt.
    execute_cases(dll, packages, consumer, out)


if __name__ == '__main__':
    main()
