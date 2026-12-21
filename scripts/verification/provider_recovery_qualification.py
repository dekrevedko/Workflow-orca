"""P07 installed-package cold restore of admitted held/queued PostgreSQL work."""
import sys
if not __debug__: raise RuntimeError('P07 requires enabled validation')
sys.dont_write_bytecode = True
import argparse
import base64
import copy
import datetime as dt
import json
import os
from pathlib import Path
import queue
import subprocess
import time
import uuid
import provider_binding_qualification as shared
from provider_binding_qualification import require, canonical, sha, write, only, binary, instant


SCHEMA = 'p07_workflows'
PHASES = ['enter-41','resume-41','enter-42','resume-42']


class Database(shared.Database):
    def __init__(self, out, label, image):
        out.mkdir(); super().__init__(out, label=label, image=image)

    def restrict(self):
        self.sql('revoke connect on database postgres from public; grant connect,create on database postgres to binding_app;')

    def start(self):
        super().start()
        info=json.loads(self.command(['docker','inspect',self.container]))[0]
        self.store=dict(system=json.loads((self.out/'database-identity.json').read_bytes())['system'],container=self.container,image=info['Image'],
            database='postgres',databaseOid=int(self.sql("select oid from pg_database where datname='postgres';")),schema=SCHEMA,writerRole='binding_app',
            serverVersionNum=int(self.sql("show server_version_num;")),dataMounts=[{k:m[k] for k in ['Type','Name','Source','Destination'] if k in m}
                for m in info['Mounts'] if m['Destination']=='/var/lib/postgresql/data'])
        require(self.store['serverVersionNum']//10000==17 and len(self.store['dataMounts'])==1 and
                self.store['dataMounts'][0]['Type']=='volume' and self.store['dataMounts'][0].get('Name'),'native PostgreSQL17 owned backing volume')
        require(self.anonymous_volumes==[dict(name=self.store['dataMounts'][0]['Name'],destination=self.store['dataMounts'][0]['Destination'])],
                'P07 store backing matches recorded cleanup ownership')
        write(self.out/'store-identity.json',self.store)

    def fence(self, path):
        self.sql("alter role binding_app nologin;")
        self.sql("select pg_terminate_backend(pid) from pg_stat_activity where datname='postgres' and usename='binding_app' and pid<>pg_backend_pid();")
        value = json.loads(self.sql("select jsonb_build_object('canLogin',(select rolcanlogin from pg_roles where rolname='binding_app'),'sessions',(select count(*) from pg_stat_activity where datname='postgres' and usename='binding_app'));"))
        require(value == dict(canLogin=False,sessions=0), 'native workflow writer fence')
        result = subprocess.run(['docker','exec',self.container,'psql','-X','-qAt','-U','binding_app','-d','postgres','-c','select 1'],
            stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8',timeout=15)
        require(result.returncode != 0 and 'not permitted to log in' in result.stderr, 'real NOLOGIN connection rejection')
        value.update(deniedExit=result.returncode,deniedDiagnostic=result.stderr.strip(),scope='workflow database postgres and binding_app; independent sink is outside this fence')
        write(path,value); return value

    def unfence(self, rotate=False):
        if rotate:
            self.password = uuid.uuid4().hex
            self.sql("alter role binding_app password '"+self.password+"';")
        self.sql('alter role binding_app login;')

    def sink_sql(self, sql):
        return self.command(['docker','exec','-i',self.container,'psql','-X','-qAt','-v','ON_ERROR_STOP=1','-U','postgres','-d','p07_effects'],sql)

    def create_sink(self):
        self.sink_password = uuid.uuid4().hex
        self.sql("create role p07_sink login password '"+self.sink_password+"';")
        self.sql('create database p07_effects owner p07_sink;')
        self.sql('revoke connect on database p07_effects from public; grant connect on database p07_effects to p07_sink;')
        self.sink_sql('''set role p07_sink;
            create table effects(event_id text primary key,origin text not null,correlation text not null,value int not null);
            create table attempts(sequence bigint generated always as identity primary key,event_id text not null,origin text not null,
                correlation text not null,value int not null,pid int not null,nonce text not null,accepted bool not null);
            create table ack_gate(allow_ack bool not null); insert into ack_gate values(false);''')
        privileges = json.loads(self.sql("select jsonb_build_object('sinkCanConnectWorkflow',has_database_privilege('p07_sink','postgres','CONNECT'),'workflowCanConnectSink',has_database_privilege('binding_app','p07_effects','CONNECT'),'sinkSuperuser',(select rolsuper from pg_roles where rolname='p07_sink'));"))
        require(privileges == dict(sinkCanConnectWorkflow=False,workflowCanConnectSink=False,sinkSuperuser=False), 'separate restricted sink and workflow privileges')
        write(self.out/'sink-privileges.json',privileges)

    def sink_connection(self):
        return f'Host=127.0.0.1;Port={self.port};Database=p07_effects;Username=p07_sink;Password={self.sink_password};Pooling=false;Timeout=10;Command Timeout=15'

    def sink_frame(self, path):
        frame = json.loads(self.sink_sql("select jsonb_build_object('effects',(select coalesce(jsonb_agg(to_jsonb(t) order by event_id),'[]'::jsonb) from effects t),'attempts',(select coalesce(jsonb_agg(to_jsonb(t) order by sequence),'[]'::jsonb) from attempts t),'gate',(select jsonb_agg(to_jsonb(t)) from ack_gate t));"))
        write(path,frame); return frame

    def ownership(self, path):
        value = json.loads(self.sql("select jsonb_build_object('schemaOwner',(select pg_get_userbyid(nspowner) from pg_namespace where nspname='"+SCHEMA+"'),'tables',(select jsonb_agg(jsonb_build_object('table',tablename,'owner',tableowner) order by tablename) from pg_tables where schemaname='"+SCHEMA+"'));"))
        tables = sorted(name for name in shared.RELATIONS if not name.startswith('sequence:'))
        require(value['schemaOwner'] == 'binding_app' and value['tables'] == [dict(table=name, owner='binding_app') for name in tables],
                'restored schema and table ownership')
        write(path,value); return value


def wait_any(workers, kind, timeout=60):
    deadline = time.monotonic()+timeout
    while True:
        for worker in workers:
            while True:
                try: line = worker.lines.get_nowait()
                except queue.Empty: break
                require(line is not None, 'live worker before '+kind)
                event = json.loads(line); require(event['Pid']==worker.child.pid,'physical event actual PID'); worker.events.append(event)
            for event in worker.events:
                if event['Kind']==kind: return worker,event['Value']
        require(time.monotonic()<deadline,'bounded physical entry '+kind); time.sleep(.025)


def governance(frame):
    row = max(frame['orcacore_resource_governance_records'],key=lambda r:r['sequence'])
    return json.loads(binary(row['payload']))['State']


def admit(manifest, expected):
    require(manifest['sourceFence']['canLogin'] is False and manifest['sourceFence']['sessions']==0,'P07.FencedSource')
    require(manifest['archive']==expected['archive'] and manifest['sourceStore']==expected['sourceStore'] and
            manifest['targetStore']==expected['targetStore'] and manifest['sourceStore']['system']!=manifest['targetStore']['system'],'P07.ExactIndependentArchive')
    require(manifest['restoredFrameSha256']==expected['restoredFrameSha256']==expected['sourceCutSha256'],'P07.PreProviderExactRestore')
    require(manifest['lostAdmissions']==expected['lostAdmissions'] and manifest['externalEffects']==expected['externalEffects'] and
            manifest['decision']==dict(replay='A-only',externalEffect='retain-C-dedup') and not manifest.get('unknownInputs') and
            not manifest.get('unknownEffects'),'P07.KnownLostInterval')
    require(manifest==expected,'P07.ExactReconciliation')


def rejection(name, candidate, expected, property_name):
    try: admit(candidate,expected)
    except AssertionError as error:
        require(str(error)==property_name,'exact interlock failure '+name)
        admit(copy.deepcopy(expected),expected)
        return dict(name=name,decision='ExpectedRed',property=property_name,scope='controller admission interlock')
    raise AssertionError('survived interlock '+name)


def checkpoint(frame,instance):
    row=only([r for r in frame['orcacore_checkpoints'] if r['instance_id']==instance],'exact instance checkpoint')
    return row,json.loads(binary(row['payload']))


def prefix(before,after,table,key,name):
    actual={key(r):r for r in after[table]}
    require(all(actual.get(key(row))==row for row in before[table]),name)


def deadline(frame,instance):
    row,envelope=checkpoint(frame,instance)
    require(envelope['envelopeVersion']==2 and envelope['instanceId']==instance,'P07.OriginalDeadlineInstance')
    return envelope['workflowDeadline'],envelope['workflowDeadlineTimerId']


def physical_proof(entry):
    frame=entry['frame'];obs=entry['observation'];inv=obs['Invocation'];diag=obs['Diagnostic'];instance=inv['InstanceId']
    row,envelope=checkpoint(frame,instance);g=governance(frame)
    obligation=only([v for v in envelope['ownedObligations'] if v['kind']==3 and v['protectionToken']==inv['Token']],'P07.PhysicalHeldObligation')
    require(obligation['leasePhase']=='Held' and obligation['registrationSequence']>0 and inv['AttemptNumber']==1,'P07.PhysicalHeldRegistration')
    fiber=only([f for f in envelope['fibers'] if f['fiberId']==obligation['fiberId']],'P07.PhysicalFiber')
    require(fiber['attemptInFlight'] and fiber['logicalOperationKey']==inv['OperationId'] and fiber['retryAttempt']==inv['AttemptNumber'],'P07.PhysicalOperation')
    active=only(row['runtime_state']['activeResourceTickets'],'P07.PhysicalActiveTicket')
    ticket=only([t for t in g['Tickets'] if t['ProtectionToken']==inv['Token']],'P07.PhysicalNativeTicket')
    saved=only(obligation['leaseTickets'],'P07.PhysicalSavedTicket')
    require(ticket['TicketId']==active['ticketId'].replace('-','')==saved['ticketId'] and ticket['InstanceId']==instance==active['holderInstanceId'] and
            ticket['HolderKey']==obligation['holderKey']==active['holderKey'] and ticket['FiberOccurrence']==obligation['fiberId']==active['fiberId']['value'] and
            (ticket['ScopeOccurrence'] or 'root')==(obligation['scopeId'] or 'root') and ticket['Units']==active['count']==saved['units']==1 and
            ticket['PoolName']==active['poolName']==saved['poolName']=='p07-capacity-one' and ticket['ProviderGeneration']==active['providerGeneration']==saved['providerGeneration'], 'P07.PhysicalTicketOwner')
    require(obligation['leaseRequirements']==[dict(poolName=ticket['PoolName'],count=1)] and ticket['ExpiresAt'] is None and active['expiresAt'] is None and
            ticket['AcquiredAt']==active['acquiredAt'] and ticket['ReviewDeadline']==active['reviewDeadline']==saved['reviewDeadline'] and
            not ticket['ReviewMarked'] and not active['reviewMarked'] and instant(ticket['ReviewDeadline'])==instant(ticket['AcquiredAt'])+dt.timedelta(hours=1),'P07.PhysicalTicketTimes')
    owner=dict(InstanceId=instance,Generation=envelope['continueAsNewGeneration'],ObligationId=obligation['obligationId'],
        FiberOccurrence=obligation['fiberId'],ScopeOccurrence=obligation['scopeId'] or 'root',HolderKey=obligation['holderKey'],ProtectionToken=inv['Token'])
    confirmation=only([v for v in g['OwnershipConfirmations'] if v['ObligationId']==owner['ObligationId']],'P07.PhysicalOwnershipConfirmation')
    reservation=only([v for v in g['ReservationProvenance'] if v['ObligationId']==owner['ObligationId']],'P07.PhysicalReservation')
    for record in [confirmation,reservation]:
        require(all(record[k]==v for k,v in owner.items()) and record['Requirements']==[dict(PoolName=ticket['PoolName'],Units=1)] and
                record['Tickets']==[ticket] and record['WorkflowVersion']<=row['stream_version'] and
                record['GovernanceVersion']<=only(frame['orcacore_resource_governance_streams'],'G head')['version'],'P07.PhysicalNativeAuthority')
    require(diag['InstanceId']==instance and diag['ObligationId']==owner['ObligationId'] and diag['ProtectionToken']==inv['Token'] and
            diag['DefinitionId']==row['definition_id'] and diag['DefinitionVersion']==row['definition_version'] and
            diag['Generation']==owner['Generation'] and diag['FiberOccurrence']==owner['FiberOccurrence'] and diag['ScopeOccurrence']==owner['ScopeOccurrence'] and
            diag['Status']==2 and diag['Tickets']==[dict(TicketId=ticket['TicketId'],Pool=ticket['PoolName'],Units=1,ProviderGeneration=ticket['ProviderGeneration'],
                ReviewDeadline=ticket['ReviewDeadline'],ReviewMarked=False)],'P07.PublicDiagnosticNativeBinding')
    return ticket


def verify_suffix(proof):
    before=proof['sourceCut'];after=proof['sourceSuffix'];a=proof['identities']['A'];event=proof['envelopes'][0]
    version=only([r for r in before['orcacore_stream_heads'] if r['instance_id']==a],'source A head')['stream_version']+1
    match=shared.event_after(before,after,'WorkflowWaitMatchedEvent',a,version);mp=match['payload']
    wait=only([r for r in before['orcacore_active_wait_projections'] if r['instance_id']==a],'source A business wait')
    inbox=only(after['orcacore_inbox'],'source suffix inbox')
    route='direct|'+a+'|1|'+base64.b64encode(b'p07.release').decode()+'|'+base64.b64encode(b'p07-41').decode()
    require(mp['waitId']==wait['wait_id'] and mp['matchedEventId']==event['EventId'] and mp['eventName']=='p07.release' and
            mp['eventContractVersion']==1 and mp['correlationId']=='p07-41' and json.loads(base64.b64decode(mp['payload']))==41 and
            instant(mp['originalOccurredAt'])==instant(event['OccurredAt']) and mp['originalCausationEventId'] is None,'P07.SourceExactMatchedInput')
    require(inbox['event_id']==event['EventId'] and inbox['state']=='Applied' and inbox['instance_id']==a and inbox['route_instance_id']==a and
            inbox['route_kind']=='direct' and inbox['route_key']==route and inbox['event_name']=='p07.release' and inbox['event_contract_version']==1 and
            inbox['correlation_id']=='p07-41' and json.loads(binary(inbox['payload']))==41 and inbox['poison_code'] is None and inbox['poison_detail'] is None and
            instant(inbox['occurred_at'])==instant(event['OccurredAt']),'P07.SourceAppliedWithoutDriving')
    expected=copy.deepcopy(before);expected['orcacore_events'].append(match)
    expected['orcacore_active_wait_projections']=[r for r in expected['orcacore_active_wait_projections'] if r['instance_id']!=a]
    only([r for r in expected['orcacore_stream_heads'] if r['instance_id']==a],'source A expected head')['stream_version']=version
    projection=only([r for r in expected['orcacore_instance_projections'] if r['instance_id']==a],'source A projection')
    projection.update(status='Running',stream_version=version,updated_at=match['occurred_at'],last_active_at=match['occurred_at'])
    expected['orcacore_inbox']=[inbox]
    for row in expected['orcacore_inbox_routes']:
        if row['route_key']==route:row['revision']+=2
        elif row['route_key'].startswith('correlation|') and row['route_key'].endswith('|'+base64.b64encode(b'p07-41').decode()):row['revision']+=1
        elif row['route_key'].startswith('definition-fanout-target|'+a+'|'):row['revision']+=1
    if not any(r['route_key']=='direct-target|'+a for r in expected['orcacore_inbox_routes']):expected['orcacore_inbox_routes'].append(dict(route_key='direct-target|'+a,revision=0))
    expected['sequence:orcacore_inbox_delivery_sequence']=[dict(is_called=True,last_value=1)]
    prior={r['outbox_record_id'] for r in before['orcacore_outbox']}
    added=[r for r in after['orcacore_outbox'] if r['outbox_record_id'] not in prior]
    require(len(added)==2,'P07.SourceSoleContinueAndLifecycle')
    continuation=only([r for r in added if r['kind']=='continue'],'source suffix continue')
    require(continuation['state']=='Pending' and continuation['dispatch_attempt']==0 and continuation['claimed_until'] is None and
            json.loads(binary(continuation['payload']))==dict(instanceId=a,occurredAt=mp['occurredAt'],notBefore=None),'P07.SourcePendingContinue')
    resumed=only([r for r in added if r['kind']=='workflow-lifecycle-v1'],'source suffix lifecycle')
    shared.lifecycle(resumed,'InstanceResumed',match,projection)
    shared.match_metadata(expected,after,a,continuation,resumed)
    expected['orcacore_outbox'].extend(added)
    shared.rows_equal(after,expected,'P07.SourceSuffixExactFrame')


def verify_source_cut(cut,ids,source_physical,sink):
    a,b,c=[ids[k] for k in ['A','B','C']];g=governance(cut)
    descriptors = {name:dict(definition_id=ids[name+'Definition'], definition_version=ids[name+'Version'],
                             fingerprint=ids[name+'Fingerprint']['Value']) for name in ['Resource','Publication']}
    shared.verify_catalog(cut,[(descriptors['Resource'],'p07.release',False),
                               (descriptors['Publication'],'p07.effect',True)],'P07.OriginalCatalogBindings')
    for instance, name in [(a,'Resource'), (b,'Resource'), (c,'Publication')]:
        row,envelope=checkpoint(cut,instance)
        plan=envelope['planBinding']
        start=only([r['payload'] for r in cut['orcacore_events'] if r['stream_id']==instance and r['event_type']=='WorkflowStartedEvent'],'source definition start')
        descriptor=descriptors[name]
        require(row['definition_id']==plan['definitionId']==start['definitionId']==descriptor['definition_id'] and
                row['definition_version']==plan['definitionVersion']==start['definitionVersion']==descriptor['definition_version'] and
                plan['planFingerprint']==start['definitionFingerprint']==descriptor['fingerprint'],'P07.AdmittedDefinitionBinding')
    ticket=only(g['Tickets'],'source held ticket');waiter=only(g['Waiters'],'source queued waiter')
    require(ticket==physical_proof(source_physical) and ticket['InstanceId']==a and waiter['InstanceId']==b and
            only(g['Pools'],'source pool')['CurrentCapacity']==1,'P07.SourceHeldQueuedCut')
    for instance in [a,b]:
        row,envelope=checkpoint(cut,instance)
        start=only([r['payload'] for r in cut['orcacore_events'] if r['stream_id']==instance and r['event_type']=='WorkflowStartedEvent'],'source original start')
        require(envelope['planBinding']['planFingerprint']==ids['ResourceFingerprint']['Value'] and row['definition_id']==ids['ResourceDefinition'] and
                instant(envelope['workflowDeadline'])==instant(start['occurredAt'])+dt.timedelta(minutes=30),'P07.SourceOriginalDefinitionDeadline')
        timer=only([r for r in cut['orcacore_timers'] if r['instance_id']==instance],'source original deadline timer')
        scheduled=only([r['payload'] for r in cut['orcacore_events'] if r['stream_id']==instance and r['event_type']=='WorkflowTimerScheduledEvent'],'source scheduled deadline fact')
        require(timer['timer_id']==envelope['workflowDeadlineTimerId']==scheduled['timerId'] and scheduled['fireAt']==envelope['workflowDeadline'] and
                instant(timer['fire_at'])==instant(envelope['workflowDeadline']) and timer['wakeup_name']==scheduled['wakeupName']=='workflow-deadline' and
                not timer['claimed'] and timer['claimed_until'] is None,'P07.SourceOriginalTimerIdentity')
    b_row,b_envelope=checkpoint(cut,b);lease=only([v for v in b_envelope['ownedObligations'] if v['kind']==3],'source B lease')
    queued=only([r['payload'] for r in cut['orcacore_events'] if r['stream_id']==b and r['event_type']=='WorkflowResourcePoolQueuedEvent'],'source B queued fact')
    wait=only([r for r in cut['orcacore_active_wait_projections'] if r['instance_id']==b],'source B resource wait')
    require(lease['leasePhase']=='Queued' and lease['obligationId']==queued['waitId']==wait['wait_id'] and lease['registrationSequence']==queued['waitSequence'] and
            queued['holderKey']==lease['holderKey']==waiter['HolderKey'] and lease['protectionToken']==waiter['ProtectionToken'] and
            lease['fiberId']==queued['fiberId']['value']==waiter['FiberOccurrence'] and lease['leaseRequirements']==queued['requirements']==[dict(poolName='p07-capacity-one',count=1)] and
            wait['event_name']=='ResourcePoolGranted' and wait['status']=='Active' and not lease['leaseTickets'] and not b_row['runtime_state']['activeResourceTickets'],'P07.SourceQueuedWRegistration')
    a_wait=only([r for r in cut['orcacore_active_wait_projections'] if r['instance_id']==a],'source A business wait')
    require(a_wait['event_name']=='p07.release' and a_wait['event_contract_version']==1 and a_wait['correlation_id']=='p07-41','P07.SourceBusinessWait')
    effect=only(sink['effects'],'source logical effect')
    outgoing=only([r for r in cut['orcacore_outbox'] if r['kind']=='workflow-event'],'source retryable publication')
    decoded=json.loads(binary(outgoing['payload']))
    require(outgoing['instance_id']==c and outgoing['state']=='Retryable' and decoded['EventId']==effect['event_id'] and decoded['OriginInstanceId']==effect['origin']==c and
            decoded['OriginDefinitionId']==ids['PublicationDefinition'] and decoded['EventName']=='p07.effect' and decoded['EventContractVersion']==1 and
            decoded['CorrelationId']==effect['correlation']=='p07-43' and json.loads(base64.b64decode(decoded['Payload']))==effect['value']==43,'P07.SourceOriginalExternalEffect')


def verify_ready(cut,ready):
    expected=copy.deepcopy(cut)
    original=only([r for r in expected['orcacore_outbox'] if r['kind']=='workflow-event'],'C original outbound')
    observed=only([r for r in ready['orcacore_outbox'] if r['outbox_record_id']==original['outbox_record_id']],'C acknowledged original outbound')
    attempt=original['dispatch_attempt']+1
    require(original['state']=='Retryable' and observed['state']=='Dispatched' and observed['dispatch_attempt']==attempt and observed['claimed_until'] is None,'P07.CActualRedeliveryAcknowledgement')
    metadata=json.loads(original['external_metadata'])
    require(metadata['MayHaveSent'] and metadata['EnteredAttempt']==metadata['DispatchAttempt']==attempt-1 and
            metadata['ContentDigest']==sha(binary(original['payload'])) and metadata['EventIdentity']==json.loads(binary(original['payload']))['EventId'],
            'P07.COriginalSendEvidence')
    metadata.update(EnteredAttempt=attempt,DispatchAttempt=attempt)
    require(json.loads(observed['external_metadata'])==metadata,'P07.CExactResendEvidence')
    sequence=only(expected[shared.TURN],'target redelivery sequence')
    sequence['last_value']+=1
    original.update(state='Dispatched',dispatch_attempt=attempt,claimed_until=None,
                    worker_turn=sequence['last_value'],external_metadata=observed['external_metadata'])
    shared.rows_equal(ready,expected,'P07.WorkersBeforeIngressExactFrame')


def b_authority(frame, instance, checkpoint_row):
    failure = 'P07.HandoverExactEntryAuthority'
    store = only(frame['orcacore_execution_store'], failure)
    authority = json.loads(only([r for r in frame['orcacore_instance_authority']
                                 if r['instance_id'] == instance], failure)['payload'])
    require(store['singleton'] is True and store['protocol'] == 2 and store['incarnation'] == authority['Store']
            and authority['Instance'] == instance and authority['ProtectedHead'] == dict(
                Version=checkpoint_row['stream_version'], Digest=sha(binary(checkpoint_row['payload']))), failure)
    return authority


def expected_b_completion(authority, waiting, instance, envelope, lease):
    """Reconstruct the sole allowed change to B's held lease from the physical entry."""
    failure = 'P07.HandoverExactEntryAuthority'

    fiber = only([f for f in envelope['fibers'] if f['attemptInFlight']], failure)
    operation = fiber['logicalOperationKey']
    attempt = authority['Attempts'][operation]
    dispatch = attempt['LastProtectedDispatch']
    grant = dispatch['Grant']
    active = authority['Activity'].get(dispatch['Id'])
    returned = waiting['Activity'].get(dispatch['Id'])
    require(waiting['Store'] == authority['Store'] and active and returned and
            active['Dispatch'] == returned['Dispatch'] == dispatch and
            active['Returned'] is None and returned['Returned'] is not None, failure)
    path = 'root/1/lease/0'
    require('protectedEffects' not in lease and fiber['fiberId'] == lease['fiberId'] and
            fiber['instructionId'] == f'instruction:{path}:Step' and authority['Partition'] == 'p07-recovery' and
            grant['Instance'] == instance and grant['Store'] == authority['Store'] and
            attempt['DispatchAdmitted'] and dispatch['Protected'] and dispatch['Operation'] == operation and
            dispatch['Attempt'] == fiber['retryAttempt'] == 1 and dispatch['EvidenceCorrelation'] and
            dispatch['Deadline'] is None and fiber['timeoutDeadline'] is None, failure)
    # P07 has one pool and one ticket. The admission coordinate uses .NET round-trip UTC time.
    pool = only(lease['leaseRequirements'], failure)
    ticket = only(lease['leaseTickets'], failure)
    review = ticket['reviewDeadline']
    if review is not None:
        stamp, offset = review.split('+')
        require(offset == '00:00', failure)
        whole, _, fraction = stamp.partition('.')
        review = whole + '.' + fraction.ljust(7, '0') + 'Z'
    parts = [envelope['continueAsNewGeneration'], fiber['fiberId'], fiber['owningScopeId'],
             fiber['instructionId'], path, fiber['loopIteration'], operation, fiber['retryAttempt'],
             fiber['attemptInFlight'], fiber['timeoutDeadline'], lease['obligationId'], lease['fiberId'],
             lease['scopeId'], lease['instructionId'], lease['authoredPath'], lease['holderKey'],
             lease['protectionToken'], lease['registrationSequence'], lease['acceptedConfirmationId'],
             1, pool['poolName'], pool['count'], 1, ticket['ticketId'], ticket['poolName'],
             ticket['units'], ticket['providerGeneration'], review]
    identity = ''.join('0:' if field is None else f'{len(str(field))}:{field}' for field in parts)
    digest = sha(f'{uuid.UUID(instance).hex}/p07-recovery/{identity}'.encode())
    observed = dict(store=grant['Store'], boot=grant['Boot'], epoch=grant['Epoch'], revision=grant['Revision'],
                    controlRevision=grant['ControlRevision'], dispatchId=dispatch['Id'],
                    correlation=dispatch['EvidenceCorrelation'], operation=operation, ordinal=dispatch['Attempt'],
                    deadline=dispatch['Deadline'], occurrenceDigest=digest)
    return dict(pendingExternalWork=[], observations=[dict(dispatch=observed, issuer='engine', version=1,
                policyDigest=envelope['planBinding']['contractDigest'], verdict='Completed', evidenceId=None,
                reference=None, externalIncarnation=None, submissionCorrelation=None, validationPath=None)])


def b_quiescent(frame,ids,entry_frame):
    a,b,c=[ids[k] for k in ['A','B','C']]
    projections={r['instance_id']:r for r in frame['orcacore_instance_projections']}
    require(not any(r['status'] in {'Failed','TimedOut','Cancelled','Terminated'} for r in projections.values()),'P07.UnexpectedTerminalBeforeBWait')
    require(projections[b]['status']!='Completed','P07.PrematureBCompletionBeforeIngress')
    if not (projections[a]['status']==projections[c]['status']=='Completed' and projections[b]['status']=='Waiting'):return False
    waits=[r for r in frame['orcacore_active_wait_projections'] if r['instance_id']==b]
    if len(waits)!=1 or waits[0]['event_name']!='p07.release' or waits[0]['event_contract_version']!=1 or waits[0]['correlation_id']!='p07-42':return False
    row,envelope=checkpoint(frame,b)
    if row['runtime_state']['pendingResumes'] or any(f['attemptInFlight'] for f in envelope['fibers']):return False
    wait_obligations=[v for v in envelope['ownedObligations'] if v['kind']==0 and v['obligationId']==waits[0]['wait_id']]
    require(len(wait_obligations)==1 and any(f['blocked'] and f['blocked']['obligationId']==waits[0]['wait_id'] for f in envelope['fibers']),'P07.HandoverOriginalBusinessWait')
    lease=only([v for v in envelope['ownedObligations'] if v['kind']==3],'handover resource lease')
    require(lease['leasePhase']=='Held' and lease['obligationId']!=waits[0]['wait_id'],'P07.HandoverHeldLease')
    g=governance(frame)
    require(len(g['Tickets'])==1 and g['Tickets'][0]['InstanceId']==b and not g['Waiters'] and
            len(g['ReleaseEvidence'])==1 and g['ReleaseEvidence'][0]['InstanceId']==a,'P07.HandoverCapacityAuthority')
    entry_row,entry_envelope=checkpoint(entry_frame,b);entry_g=governance(entry_frame)
    entry_lease=only([v for v in entry_envelope['ownedObligations'] if v['kind']==3],'B physical-entry resource lease')
    completed = expected_b_completion(b_authority(entry_frame, b, entry_row), b_authority(frame, b, row),
                                      b, entry_envelope, entry_lease)
    require(lease==dict(entry_lease, protectedEffects=completed) and row['runtime_state']['activeResourceTickets']==entry_row['runtime_state']['activeResourceTickets'] and
            g['Tickets']==entry_g['Tickets'] and g['OwnershipConfirmations']==entry_g['OwnershipConfirmations'] and
            g['ReleaseEvidence']==entry_g['ReleaseEvidence'],'P07.HandoverExactEntryAuthority')
    return all(r['state']=='Dispatched' and r['claimed_until'] is None for r in frame['orcacore_outbox'])


def verify_handover(proof):
    h=proof['handover'];w1,w2=h['worker1'],h['worker2']
    require(w1['pid']!=w2['pid'] and w1['pid']==proof['physical'][1]['pid']==proof['physical'][2]['pid'] and
            w2['pid']==proof['physical'][3]['pid'],'P07.HandoverActors')
    require(h['fence']['canLogin'] is False and h['fence']['sessions']==0 and h['fence']['deniedExit']!=0 and
            'not permitted to log in' in h['fence']['deniedDiagnostic'],'P07.HandoverNativeFence')
    require(b_quiescent(h['beforeStop'],proof['identities'],proof['physical'][2]['frame']),'P07.HandoverQuiescent')
    for frame in ['afterStop','afterFence','worker2Ready']:
        shared.rows_equal(h[frame],h['beforeStop'],'P07.HandoverFrameEquality '+frame)
    require(h['sinkBefore']==h['sinkAfter'],'P07.HandoverSinkUnchanged')
    events=h['events'];expected=['worker1-ready','quiescent-before-stop','worker1-joined','role-fenced','fenced-frame-equal',
        'credential-rotated','worker2-launched','worker2-ready','b-ingress-accepted']
    require([e['phase'] for e in events]==expected and [e['sequence'] for e in events]==list(range(len(expected))) and
            all(left['monotonicNs']<right['monotonicNs'] for left,right in zip(events,events[1:])),'P07.HandoverControllerOrder')
    require(events[2]['pid']==w1['pid'] and events[2]['nativeExit']==0 and events[6]['pid']==events[7]['pid']==w2['pid'] and
            events[5]['rotated'] is True,'P07.HandoverObservedProcessBoundaries')
    roles={r['receipt']['Pid']:r for r in proof['roles']}
    require(all(roles[w['pid']]['receipt']['Nonce']==w['nonce'] and roles[w['pid']]['launch']['joined'] and
            roles[w['pid']]['launch']['nativeExit']==0 and not roles[w['pid']]['launch']['killedOnFailure'] for w in [w1,w2]),'P07.HandoverJoinedRoles')
    for instance in [proof['identities']['A'],proof['identities']['B']]:
        require(deadline(h['beforeStop'],instance)==deadline(proof['sourceCut'],instance),'P07.HandoverPreservedDeadline')
    prefix(proof['sourceCut'],h['beforeStop'],'orcacore_resource_governance_records',lambda r:(r['partition_id'],r['sequence']),'P07.HandoverImmutableGPrefix')


def verify(proof):
    cut=proof['sourceCut'];restored=proof['restored'];ready=proof['beforeIngress'];final=proof['final'];ids=proof['identities'];a,b,c=[ids[k] for k in ['A','B','C']]
    require(all(set(frame)==shared.RELATIONS for frame in [cut,restored,ready,final]),'P07.AllNativeRelations')
    shared.rows_equal(restored,cut,'P07.PreProviderRestoreEquality')
    verify_source_cut(cut,ids,proof['physical'][0],proof['sinkCut'])
    verify_suffix(proof)
    verify_ready(cut,ready)
    g=governance(cut);ticket_a=only(g['Tickets'],'source held A ticket');waiter_b=only(g['Waiters'],'source queued B')
    require(ticket_a['InstanceId']==a and waiter_b['InstanceId']==b and waiter_b['ExpiresAt'] is None and
            waiter_b['Requirements']==[dict(PoolName='p07-capacity-one',Units=1)] and only(g['Pools'],'source pool')['CurrentCapacity']==1,'P07.OriginalHeldQueuedCapacityOne')
    b_row,b_envelope=checkpoint(cut,b)
    queued=only([v for v in b_envelope['ownedObligations'] if v['kind']==3],'source B original queued registration')
    require(queued['leasePhase']=='Queued' and queued['registrationSequence']>0 and not queued['leaseTickets'] and
            queued['protectionToken']==waiter_b['ProtectionToken'] and queued['holderKey']==waiter_b['HolderKey'] and
            queued['fiberId']==waiter_b['FiberOccurrence'] and (queued['scopeId'] or 'root')==(waiter_b['ScopeOccurrence'] or 'root') and
            queued['leaseRequirements']==[dict(poolName='p07-capacity-one',count=1)] and not b_row['runtime_state']['activeResourceTickets'],'P07.OriginalQueuedRegistration')
    physical=proof['physical'];require([p['phase'] for p in physical]==['source-A-enter','target-A-resume','target-B-enter','target-B-resume'],'P07.FourPhysicalEntries')
    verify_handover(proof)
    tickets=[physical_proof(entry) for entry in physical]
    require(tickets[0]==tickets[1]==ticket_a and tickets[2]==tickets[3] and tickets[2]['TicketId']!=ticket_a['TicketId'] and
            tickets[2]['InstanceId']==b and tickets[2]['ProtectionToken']==waiter_b['ProtectionToken'] and tickets[2]['ProviderGeneration']==ticket_a['ProviderGeneration']+1,'P07.OriginalTicketAndNewBGrant')
    original_a_lease=only([v for v in checkpoint(cut,a)[1]['ownedObligations'] if v['kind']==3],'original A held registration')
    for entry in physical[:2]:
        current=only([v for v in checkpoint(entry['frame'],a)[1]['ownedObligations'] if v['kind']==3],'current A held registration')
        require(current['obligationId']==original_a_lease['obligationId'] and current['registrationSequence']==original_a_lease['registrationSequence'],'P07.PreservedOriginalARegistration')
    for entry in physical[2:]:
        acquired=only([v for v in checkpoint(entry['frame'],b)[1]['ownedObligations'] if v['kind']==3],'promoted B registration')
        require(acquired['obligationId']==queued['obligationId'] and acquired['registrationSequence']==queued['registrationSequence'],'P07.PromotedOriginalBRegistration')
    for instance,number in [(a,41),(b,42)]:
        original_deadline=deadline(cut,instance)
        require(original_deadline[0] is not None and original_deadline[1] is not None and
                deadline(restored,instance)==original_deadline==deadline(ready,instance),'P07.PreserveOriginalAbsoluteDeadline')
        start=only([r for r in cut['orcacore_events'] if r['stream_id']==instance and r['event_type']=='WorkflowStartedEvent'],'original workflow start')
        require(instant(original_deadline[0])==instant(start['payload']['occurredAt'])+dt.timedelta(minutes=30),'P07.DeadlineFromActualStart')
        for entry in physical:
            if entry['observation']['Invocation']['InstanceId']==instance:require(deadline(entry['frame'],instance)==original_deadline,'P07.PhysicalOriginalDeadline')
        matches=[r for r in final['orcacore_events'] if r['stream_id']==instance and r['event_type']=='WorkflowWaitMatchedEvent']
        match=only(matches,'one recovered business match');event=proof['envelopes'][0 if number==41 else 1]
        require(match['payload']['matchedEventId']==event['EventId'] and json.loads(base64.b64decode(match['payload']['payload']))==number,'P07.ExactRecoveredInput')
        consumed=only([r for r in final['orcacore_events'] if r['stream_id']==instance and r['event_type']=='WorkflowResumeConsumedEvent'],'one recovered consumption')
        require(consumed['payload']['waitId']==match['payload']['waitId'],'P07.OriginalRecoveredWaitConsumption')
        wait=only([r for r in final['orcacore_events'] if r['stream_id']==instance and r['event_type']=='WorkflowWaitRegisteredEvent' and r['payload']['eventName']=='p07.release'],'original registered business wait')
        require(wait['payload']['waitId']==match['payload']['waitId'],'P07.MatchedOriginalRegisteredWait')
        inbox=only([r for r in final['orcacore_inbox'] if r['event_id']==event['EventId']],'exact target accepted input')
        route='direct|'+instance+'|1|'+base64.b64encode(b'p07.release').decode()+'|'+base64.b64encode(('p07-'+str(number)).encode()).decode()
        require(inbox['state']=='Applied' and inbox['instance_id']==instance and inbox['route_instance_id']==instance and inbox['route_kind']=='direct' and
                inbox['route_key']==route and inbox['event_name']=='p07.release' and inbox['event_contract_version']==1 and inbox['correlation_id']=='p07-'+str(number) and
                json.loads(binary(inbox['payload']))==number and instant(inbox['occurred_at'])==instant(event['OccurredAt']) and
                inbox['causation_event_id'] is None and inbox['poison_code'] is None and inbox['poison_detail'] is None and
                instant(match['payload']['originalOccurredAt'])==instant(event['OccurredAt']),'P07.ExactTargetAppliedEnvelope')
        row,envelope=checkpoint(final,instance)
        require(row['status']=='Completed' and not row['runtime_state']['activeWaits'] and not row['runtime_state']['activeTimers'] and
                not row['runtime_state']['activeResourceTickets'] and not row['runtime_state']['pendingResumes'],'P07.NoActiveObligationsAtTerminal')
        require(envelope['planBinding']==checkpoint(cut,instance)[1]['planBinding'],'P07.OriginalDefinitionBinding')
        require(only([r for r in final['orcacore_instance_projections'] if r['instance_id']==instance],'terminal projection')['status']=='Completed','P07.TerminalProjection')
    for table,key in [('orcacore_events',lambda r:r['event_id']),('orcacore_resource_governance_records',lambda r:(r['partition_id'],r['sequence']))]:
        prefix(cut,final,table,key,'P07.ImmutableOriginalHistory '+table)
    for table in ['orcacore_start_idempotency','orcacore_contract_bindings','orcacore_schema_migrations','orcacore_history_projections',
                  'orcacore_execution_store','orcacore_subscription_members','orcacore_failure_episodes','orcacore_recovery_receipts',
                  'orcacore_recovery_audit','sequence:orcacore_recovery_audit_position_seq']:
        require(final[table]==cut[table],'P07.OriginalIdentityAndSchema '+table)
    # verify_ready has already proved the single authorized retransmission.
    for row in ready['orcacore_outbox']:
        observed=only([r for r in final['orcacore_outbox'] if r['outbox_record_id']==row['outbox_record_id']],'original outbox retained')
        require(observed==row,'P07.OriginalOutboxRetained')
    shared.verify_turns(ready,final)
    shared.verify_terminal_owners(ready,final)
    require(all(r['state']=='Dispatched' and r['claimed_until'] is None for r in final['orcacore_outbox']) and
            not final['orcacore_active_wait_projections'],'P07.DrainedFinalOutboxAndWaits')
    require(final['orcacore_timers']==cut['orcacore_timers'] and len(final['orcacore_timers'])==2 and
            all(not r['claimed'] and r['claimed_until'] is None and instant(r['fire_at'])>instant(proof['finalObservedAt']) for r in final['orcacore_timers']) and
            not any(r['event_type'] in {'WorkflowTimerFiredEvent','WorkflowTimedOutEvent'} for r in final['orcacore_events']), 'P07.UnchangedFutureSchedulerHandoffs')
    require(len(final['orcacore_inbox'])==2 and all(r['state']=='Applied' for r in final['orcacore_inbox']),'P07.TwoAppliedInputs')
    require({r['instance_id'] for r in final['orcacore_instance_projections']}=={a,b,c} and
            not any(r['event_type'] in {'WorkflowFailedEvent','WorkflowTimedOutEvent','WorkflowTerminatedEvent'} for r in final['orcacore_events']),'P07.NoForeignOrFailedWorkflow')
    for instance in [a,b,c]:
        head=only([r for r in final['orcacore_stream_heads'] if r['instance_id']==instance],'terminal head')['stream_version']
        projection=only([r for r in final['orcacore_instance_projections'] if r['instance_id']==instance],'terminal original projection')
        require(projection['stream_version']==checkpoint(final,instance)[0]['stream_version']==head and projection['status']=='Completed' and
                sorted(r['version'] for r in final['orcacore_events'] if r['stream_id']==instance)==list(range(1,head+1)),'P07.CompleteOriginalTerminalStream')
    final_g=governance(final)
    require(not final_g['Tickets'] and not final_g['Waiters'] and not final_g['ConfirmationBindings'] and
            only(final_g['Pools'],'final pool')['CurrentCapacity']==1,'P07.NoCapacityOrQueueLeak')
    releases=final_g['ReleaseEvidence'];require(len(releases)==2,'P07.TwoNormalReleases')
    release_a=only([r for r in releases if r['InstanceId']==a],'A lexical release');release_b=only([r for r in releases if r['InstanceId']==b],'B lexical release')
    require(release_a['ConfirmationId'] is None and release_b['ConfirmationId'] is None and release_a['ReleasedTickets']==[ticket_a] and
            release_b['ReleasedTickets']==[tickets[2]] and tickets[2]['AcquiredAt']==release_a['ReleasedAt'],'P07.LexicalReleasePromotesB')
    g_records=[json.loads(binary(r['payload'])) for r in sorted(final['orcacore_resource_governance_records'],key=lambda r:r['sequence'])]
    promoting=only([r for r in g_records if r['Operation']=='holder-released' and any(v['InstanceId']==a for v in r['State']['ReleaseEvidence']) and
            any(t['InstanceId']==b for t in r['State']['Tickets'])],'A release promotes B transition')
    require(not promoting['State']['Waiters'],'P07.BPromotionConsumesOriginalQueue')
    ledgers=[entry for rows in proof['ledgers'].values() for entry in rows]
    physical_ledger=[entry for entry in ledgers if entry['Phase'] in {'enter','resume'}]
    require(len(physical_ledger)==4,'P07.NoDuplicatePhysicalInvocation')
    for entry in physical:
        inv=entry['observation']['Invocation'];number=entry['observation']['Number'];phase='enter' if '-enter' in entry['phase'] else 'resume'
        require(len([r for r in physical_ledger if r['Pid']==entry['pid'] and r['Nonce']==entry['nonce'] and r['Number']==number and r['Phase']==phase and r['Details']==inv])==1,'P07.PhysicalLedgerIdentity')
    source_pid=proof['sourceSeed']['Pid'];workers=[r['receipt']['Pid'] for r in proof['roles'] if r['receipt']['Role']=='compatible']
    require(len(workers)==2 and len(set(workers))==2 and source_pid not in workers,'P07.TwoFreshTargetWorkerProcesses')
    require(all(r['Pid']==source_pid for r in ledgers if r['Phase'] in {'init','publication-init','publication-output'}),'P07.NoColdReinitializedAuthor')
    for number,index in [(41,0),(42,2)]:
        output=proof['outputs'][str(number)]
        require(output==dict(Number=number,EnteredPid=physical[index]['pid'],ResumedPid=physical[index+1]['pid'],Token=tickets[index]['ProtectionToken']) and
                (output['EnteredPid']==source_pid if number==41 else output['EnteredPid'] in workers) and output['ResumedPid'] in workers,'P07.OriginalTypedOutputProvenance')
        require(len([r for r in ledgers if r['Phase']=='output' and r['Number']==number])==1,'P07.SingleOutputAuthor')
    require(proof['outputs']['43']==43,'P07.OriginalPublicationOutput')
    require(proof['sinkCut']['effects']==proof['sinkProbe']['effects']==proof['sinkReady']['effects']==proof['sinkFinal']['effects'] and len(proof['sinkFinal']['effects'])==1,'P07.SingleRetainedLogicalEffect')
    attempts=proof['sinkFinal']['attempts'];initial=proof['sinkCut']['attempts']
    require(attempts[:len(initial)]==initial and len(attempts)>len(initial)+1 and len([r for r in attempts if not r['accepted']])==1,'P07.AppendOnlyDeliveryAttempts')
    effect=proof['sinkCut']['effects'][0];actor_nonces={r['receipt']['Pid']:r['receipt']['Nonce'] for r in proof['roles']}
    outbound=json.loads(binary(only([r for r in cut['orcacore_outbox'] if r['kind']=='workflow-event'],'original published outbox')['payload']))
    require(outbound['EventId']==effect['event_id'] and outbound['OriginInstanceId']==effect['origin']==c and outbound['EventName']=='p07.effect' and
            outbound['CorrelationId']==effect['correlation']=='p07-43' and json.loads(base64.b64decode(outbound['Payload']))==effect['value']==43,'P07.OriginalPublishedEffectBinding')
    require(all(r['event_id']==effect['event_id'] and r['origin']==c and r['correlation']=='p07-43' and
            r['value']==(43 if r['accepted'] else -999) and actor_nonces.get(r['pid'])==r['nonce'] for r in attempts),'P07.OriginalEffectContentAndActors')
    require(any(r['pid'] in workers and r['accepted'] for r in attempts),'P07.GenuineTargetRedelivery')
    require(len(proof['roles'])==11 and all(r['launch']['joined'] and r['launch']['nativeExit']==0 and not r['launch']['killedOnFailure'] for r in proof['roles']),'P07.ElevenJoinedRoles')


def evidence_controls(proof):
    controls=[]
    def rejected(name,mutate,property_name):
        candidate=copy.deepcopy(proof);mutate(candidate)
        try:verify(candidate)
        except AssertionError as error:
            require(str(error).startswith(property_name),'intended P07 evidence assertion '+name+': '+str(error))
            controls.append(dict(name=name,decision='ExpectedRed',property=str(error),scope='captured-evidence sensitivity'))
        else:raise AssertionError('survived P07 evidence control '+name)
        verify(proof)
    rejected('changed-pre-provider-checkpoint',lambda p:p['restored']['orcacore_checkpoints'][0].update(stream_version=-1),'P07.PreProviderRestoreEquality')
    rejected('changed-resource-descriptor',lambda p:p['identities']['ResourceFingerprint'].update(Value='foreign'),'P07.OriginalCatalogBindings')
    rejected('missing-restored-binding',lambda p:p['restored']['orcacore_contract_bindings'].pop(),'P07.PreProviderRestoreEquality orcacore_contract_bindings')
    rejected('changed-final-binding',lambda p:p['final']['orcacore_contract_bindings'][0].update(canonical='foreign'),'P07.OriginalIdentityAndSchema orcacore_contract_bindings')
    rejected('missing-terminal-owner',lambda p:p['final']['orcacore_instance_authority'].pop(),'original owners preserved')
    rejected('invalid-fresh-turn',shared.invalidate_fresh_turn,'worker turn in original or fresh range')
    rejected('leaked-terminal-reservation',shared.leak_reservation,'terminal owner retains activation')
    rejected('lost-send-evidence',lambda p:next(r for r in p['beforeIngress']['orcacore_outbox'] if r['kind']=='workflow-event').update(external_metadata='{}'),'P07.CExactResendEvidence')
    def reset_deadline(candidate):
        row,envelope=checkpoint(candidate['physical'][1]['frame'],candidate['identities']['A'])
        envelope['workflowDeadline']='2000-01-01T00:00:00Z';row['payload']='\\x'+canonical(envelope).encode().hex()
    rejected('reset-absolute-deadline',reset_deadline,'P07.PhysicalOriginalDeadline')
    rejected('wrong-held-ticket',lambda p:p['physical'][1]['observation']['Diagnostic']['Tickets'][0].update(TicketId='0'*32),'P07.PublicDiagnosticNativeBinding')
    rejected('duplicate-physical-entry',lambda p:next(iter(p['ledgers'].values())).append(dict(Phase='enter',Number=42,Pid=0,Nonce='foreign',Details={})),'P07.NoDuplicatePhysicalInvocation')
    rejected('duplicate-logical-effect',lambda p:p['sinkFinal']['effects'].append(dict(p['sinkFinal']['effects'][0],event_id='foreign')),'P07.SingleRetainedLogicalEffect')
    rejected('lost-original-history',lambda p:p['final'].update(orcacore_events=[r for r in p['final']['orcacore_events'] if not (r['stream_id']==p['identities']['C'] and r['event_type']=='WorkflowStartedEvent')]),'P07.ImmutableOriginalHistory')
    rejected('handover-wrong-actor',lambda p:p['handover']['worker2'].update(pid=p['handover']['worker1']['pid']),'P07.HandoverActors')
    rejected('handover-missing-fence',lambda p:p['handover']['fence'].update(canLogin=True),'P07.HandoverNativeFence')
    def substitute_dispatch(candidate):
        b = candidate['identities']['B']
        frame = candidate['handover']['beforeStop']
        row, envelope = checkpoint(frame, b)
        lease = only([v for v in envelope['ownedObligations'] if v['kind'] == 3], 'B held lease')
        lease['protectedEffects']['observations'][0]['dispatch']['dispatchId'] = str(uuid.UUID(int=0))
        row['payload'] = '\\x' + json.dumps(envelope).encode().hex()
        # Rebind the head too, so the check must detect the substituted dispatch itself.
        owner = only([r for r in frame['orcacore_instance_authority'] if r['instance_id'] == b], 'B owner')
        payload = json.loads(owner['payload'])
        payload['ProtectedHead']['Digest'] = sha(binary(row['payload']))
        owner['payload'] = json.dumps(payload)
    def substitute_both(candidate):
        substitute_dispatch(candidate)
        frame = candidate['physical'][2]['frame']
        b = candidate['identities']['B']
        owner = only([r for r in frame['orcacore_instance_authority'] if r['instance_id'] == b], 'B entry owner')
        payload = json.loads(owner['payload'])
        only(list(payload['Attempts'].values()), 'B entry attempt')['LastProtectedDispatch']['Id'] = str(uuid.UUID(int=0))
        owner['payload'] = json.dumps(payload)
    rejected('handover-substituted-dispatch', substitute_dispatch, 'P07.HandoverExactEntryAuthority')
    rejected('handover-substituted-pair', substitute_both, 'P07.HandoverExactEntryAuthority')
    rejected('handover-pending-work',lambda p:p['handover']['beforeStop']['orcacore_outbox'][0].update(state='Pending'),'P07.HandoverQuiescent')
    rejected('handover-changed-fenced-frame',lambda p:p['handover']['afterFence']['orcacore_checkpoints'][0].update(stream_version=-1),'P07.HandoverFrameEquality afterFence')
    return controls


def execute(dll,packages,consumer,out,image):
    source=Database(out/'source','p07-source',image); target=Database(out/'target','p07-target',image)
    roles=[]; gate_folders=[]; physical=[]; controls=[]; receipts=[]
    def role(name,database,kind='compatible',**extra):
        folder=out/name; folder.mkdir()
        ledger=folder/'author.jsonl'; ledger.write_bytes(b'')
        settings=dict(Role=kind,Nonce=uuid.uuid4().hex,Schema=SCHEMA,Ledger=str(ledger),Input=extra.pop('Input',41))
        settings.update(extra)
        conn=database.connection()+';Application Name=p07:'+settings['Nonce']
        child=shared.Role(dll,folder/'process',settings,conn,packages,consumer,extra_env={'ORCA_RECOVERY_SINK':source.sink_connection()})
        roles.append(child); return child
    def join(child,stop=False):
        value=child.join(stop=stop);receipts.append(dict(folder=child.folder.relative_to(out).as_posix(),receipt=value,launch=copy.deepcopy(child.launch)));return value
    def gates(name):
        folder=out/name;folder.mkdir();gate_folders.append(folder);return folder
    def capture(worker,value,phase,database):
        frame=database.frame(SCHEMA,out/(phase+'-frame.json'))
        entry=dict(phase=phase,pid=worker.child.pid,nonce=worker.settings['Nonce'],observation=value,frame=frame)
        physical.append(entry);write(out/(phase+'-proof.json'),entry)
        return entry
    try:
        source.start();source.restrict();source.create_sink()
        source.sql('create schema '+SCHEMA+' authorization binding_app;')
        preflight=role('source-preflight',source,'preflight');join(preflight)
        source_gates=gates('source-gates')
        seed=role('source-seed',source,'seed',GateFolder=str(source_gates))
        entered=seed.until('enter-41');capture(seed,entered,'source-A-enter',source)
        (source_gates/'enter-41.release').write_text('release',encoding='ascii')
        identities=seed.until('seed');seed.until('ready')
        a,b,c=[identities[k] for k in ['A','B','C']]
        def at_cut(frame):
            g=governance(frame)
            return len(g['Tickets'])==1 and len(g['Waiters'])==1 and any(r['kind']=='workflow-event' and r['state']=='Retryable' for r in frame['orcacore_outbox']) and all(r['state']=='Dispatched' for r in frame['orcacore_outbox'] if r['kind']!='workflow-event')
        shared.wait_frame(source,SCHEMA,out/'source-drain.json',at_cut,timeout=60)
        seed_receipt=join(seed,stop=True)
        fence=source.fence(out/'source-fence.json')
        cut=source.frame(SCHEMA,out/'source-cut.json');source_owner=source.ownership(out/'source-ownership.json')
        sink_cut=source.sink_frame(out/'sink-cut.json')
        verify_source_cut(cut,identities,physical[0],sink_cut)
        effect=only(sink_cut['effects'],'one source committed logical effect')
        require(effect['origin']==c and effect['value']==43,'published C logical effect identity')
        require(any(r['event_id']==effect['event_id'] and r['accepted'] and r['pid']==seed.child.pid for r in sink_cut['attempts']),'source actual committed effect delivery')
        archive_native='/codex_scratch/Workflow-orca/p07/admitted.dump'
        source.command(['docker','exec',source.container,'mkdir','-p','/codex_scratch/Workflow-orca/p07'])
        dump_args=['docker','exec',source.container,'pg_dump','-U','postgres','-d','postgres','--schema',SCHEMA,'--format=custom','--no-owner','--no-privileges','-f',archive_native]
        source.command(dump_args)
        archive=out/'admitted.dump';source.command(['docker','cp',source.container+':'+archive_native,str(archive)])
        native_hash=source.command(['docker','exec',source.container,'sha256sum',archive_native]).split()[0]
        archive_receipt=dict(sha256=sha(archive.read_bytes()),bytes=archive.stat().st_size,command=dump_args,nativeSha256=native_hash,nativeExit=0)
        require(archive_receipt['sha256']==native_hash and archive_receipt['bytes']>0,'retained actual custom archive')
        write(out/'archive.json',archive_receipt)
        shared.rows_equal(source.frame(SCHEMA,out/'source-after-dump.json'),cut,'fenced backup equality')
        envelope=dict(Input=41,InstanceId=a,EventId='p07-a-'+uuid.uuid4().hex,OccurredAt=dt.datetime.now(dt.timezone.utc).isoformat())
        write(out/'original-a-event.json',envelope)
        source.unfence(rotate=True)
        suffix_role=role('source-suffix-ingress',source,'ingress',**envelope)
        require(suffix_role.until('accepted')==['Accepted'],'source suffix actual acceptance');join(suffix_role)
        fence=source.fence(out/'source-refence.json')
        suffix=source.frame(SCHEMA,out/'source-suffix.json')
        verify_suffix(dict(sourceCut=cut,sourceSuffix=suffix,identities=identities,envelopes=[envelope]))
        require(source.sink_frame(out/'sink-after-suffix.json')==sink_cut,'source ingress suffix causes no external dispatch')
        probe=role('sink-conflict-probe',source,'probe',Input=43,InstanceId=c,EventId=effect['event_id'])
        require(probe.until('probe')=='Mismatch','actual conflicting sink payload rejection');join(probe)
        sink_probe=source.sink_frame(out/'sink-after-probe.json')
        require(sink_probe['effects']==sink_cut['effects'] and len(sink_probe['attempts'])==len(sink_cut['attempts'])+1 and
                sink_probe['attempts'][-1]['accepted'] is False,'sink mismatch retains logical effect and records rejected attempt')
        controls.append(dict(name='conflicting-effect-content',decision='ExpectedRed',property='P07_EFFECT_MISMATCH',scope='actual SQL sink method used by the public dispatcher'))
        target.start();target.restrict();target.fence(out/'target-fence.json')
        source_id=json.loads((source.out/'database-identity.json').read_bytes());target_id=json.loads((target.out/'database-identity.json').read_bytes())
        require(source_id['system']!=target_id['system'],'different independent PostgreSQL system identity')
        require(source.store['image']==target.store['image'] and source.store['serverVersionNum']==target.store['serverVersionNum'] and
                source.store['dataMounts'][0]['Name']!=target.store['dataMounts'][0]['Name'] and source.store['dataMounts'][0]['Source']!=target.store['dataMounts'][0]['Source'],'same version/image and independent data backing')
        require(target.sql("select to_regnamespace('"+SCHEMA+"') is null;")=='t','empty target before restore')
        target.command(['docker','cp',str(archive),target.container+':/admitted.dump'])
        target_hash=target.command(['docker','exec',target.container,'sha256sum','/admitted.dump']).split()[0]
        require(target_hash==native_hash,'target archive bytes before restore')
        restore_args=['docker','exec',target.container,'pg_restore','-U','postgres','-d','postgres','--role=binding_app',
            '--no-owner','--no-privileges','--single-transaction','--exit-on-error','/admitted.dump']
        target.command(restore_args);write(out/'restore.json',dict(command=restore_args,nativeExit=0,archiveSha256=target_hash,providerInitialized=False))
        restored=target.frame(SCHEMA,out/'target-before-provider.json')
        shared.rows_equal(restored,cut,'pre-provider complete native restore')
        require(target.ownership(out/'target-ownership.json')==source_owner,'matching restored ownership')
        expected_manifest=dict(sourceFence=fence,archive=dict(sha256=native_hash,bytes=archive.stat().st_size),sourceStore=source.store,targetStore=target.store,
            sinkStore=dict(system=source_id['system'],database='p07_effects',databaseOid=int(source.sql("select oid from pg_database where datname='p07_effects';")),role='p07_sink'),
            sourceCutSha256=sha(canonical(cut).encode()),restoredFrameSha256=sha(canonical(restored).encode()),sourceSuffixSha256=sha(canonical(suffix).encode()),
            packagesSha256=sha(canonical(packages).encode()),definitions=identities,lostAdmissions=[envelope],externalEffects=sink_probe,
            decision=dict(replay='A-only',externalEffect='retain-C-dedup'),unknownInputs=[],unknownEffects=[])
        write(out/'reconciliation-decision.json',copy.deepcopy(expected_manifest))
        manifest=json.loads((out/'reconciliation-decision.json').read_bytes())
        for name,key,value,property_name in [('missing-fence','sourceFence',dict(fence,canLogin=True),'P07.FencedSource'),
                ('foreign-store','targetStore',source.store,'P07.ExactIndependentArchive'),
                ('foreign-archive','archive',dict(sha256='0'*64,bytes=archive.stat().st_size),'P07.ExactIndependentArchive'),
                ('altered-restore-frame','restoredFrameSha256','0'*64,'P07.PreProviderExactRestore'),
                ('unknown-admission','unknownInputs',[dict(EventId='unreconciled')],'P07.KnownLostInterval'),
                ('unknown-external-effect','unknownEffects',[dict(EventId='unreconciled')],'P07.KnownLostInterval'),
                ('omitted-actual-A-loss','lostAdmissions',[],'P07.KnownLostInterval'),
                ('omitted-actual-C-effect','externalEffects',dict(sink_probe,effects=[]),'P07.KnownLostInterval'),
                ('changed-A-route-payload','lostAdmissions',[dict(envelope,InstanceId=b,Input=999)],'P07.KnownLostInterval')]:
            candidate=copy.deepcopy(manifest);candidate[key]=value;controls.append(rejection(name,candidate,expected_manifest,property_name))
        require(not any(r.settings['Role']=='compatible' for r in roles),'no target worker launched during rejected reconciliation')
        shared.rows_equal(target.frame(SCHEMA,out/'target-after-interlock-controls.json'),restored,'rejected admission unchanged target')
        require(source.sink_frame(out/'sink-after-interlock-controls.json')==sink_probe,'rejected admission unchanged sink')
        admit(manifest,expected_manifest);write(out/'target-admission.json',manifest)
        source.sink_sql('update ack_gate set allow_ack=true;')
        target.unfence()
        handover_events=[]
        def handover_event(phase,**details):
            handover_events.append(dict(sequence=len(handover_events),phase=phase,monotonicNs=time.monotonic_ns(),
                utc=dt.datetime.now(dt.timezone.utc).isoformat(),**details))
        worker1_gates=gates('target-worker1-gates')
        worker1=role('target-worker-1',target,'compatible',GateFolder=str(worker1_gates));worker1.until('ready')
        workers=[worker1];handover_event('worker1-ready',pid=worker1.child.pid)
        shared.wait_frame(target,SCHEMA,out/'target-before-ingress.json',lambda f:all(r['state']=='Dispatched' for r in f['orcacore_outbox']),timeout=60)
        before_ingress=target.frame(SCHEMA,out/'target-ready-held-queued.json')
        verify_ready(cut,before_ingress)
        sink_ready=source.sink_frame(out/'sink-redelivery.json')
        require(sink_ready['effects']==sink_cut['effects'] and len(sink_ready['attempts'])>len(sink_probe['attempts']) and
                any(r['pid'] in [w.child.pid for w in workers] and r['accepted'] for r in sink_ready['attempts']), 'actual target redelivery with logical dedup')
        replay=role('target-a-ingress',target,'ingress',Sends=2,**envelope)
        require(replay.until('accepted')==['Accepted','Duplicate'],'target exact A accepted and duplicate');join(replay)
        a_worker,a_resume=wait_any(workers,'resume-41');capture(a_worker,a_resume,'target-A-resume',target)
        (worker1_gates/'resume-41.release').write_text('release',encoding='ascii')
        b_worker,b_enter=wait_any(workers,'enter-42');capture(b_worker,b_enter,'target-B-enter',target)
        (worker1_gates/'enter-42.release').write_text('release',encoding='ascii')
        def drained_business_wait(frame):
            require(worker1.child.poll() is None,'P07.WorkerExitedBeforeHandover')
            calls=[]
            for actor in roles:
                raw=Path(actor.settings['Ledger']).read_bytes()
                for line in raw.splitlines(keepends=True):
                    if line.endswith(b'\n'):
                        value=json.loads(line)
                        if value['Phase'] in {'enter','resume'}:calls.append((value['Phase'],value['Number']))
            require(sorted(calls)==[('enter',41),('enter',42),('resume',41)],'P07.DuplicateOrUnexpectedPhysicalEntryBeforeHandover')
            return b_quiescent(frame,identities,physical[2]['frame'])
        before_stop=shared.wait_frame(target,SCHEMA,out/'target-b-wait.json',drained_business_wait,timeout=60)
        time.sleep(.1)
        stable=target.frame(SCHEMA,out/'target-before-worker1-stop.json')
        require(drained_business_wait(stable),'P07.HandoverQuiescent');shared.rows_equal(stable,before_stop,'P07.StableHandoverCut')
        before_stop=stable;sink_handover_before=source.sink_frame(out/'sink-before-worker1-stop.json')
        handover_event('quiescent-before-stop')
        join(worker1,stop=True);handover_event('worker1-joined',pid=worker1.child.pid,nativeExit=worker1.child.returncode)
        after_stop=target.frame(SCHEMA,out/'target-after-worker1-stop.json');shared.rows_equal(after_stop,before_stop,'P07.DrainedStopUnchanged')
        target_fence=target.fence(out/'target-handover-fence.json');handover_event('role-fenced')
        after_fence=target.frame(SCHEMA,out/'target-after-handover-fence.json');shared.rows_equal(after_fence,before_stop,'P07.FencedHandoverUnchanged')
        handover_event('fenced-frame-equal')
        target.unfence(rotate=True);handover_event('credential-rotated',rotated=True)
        worker2_gates=gates('target-worker2-gates')
        worker2=role('target-worker-2',target,'compatible',GateFolder=str(worker2_gates));handover_event('worker2-launched',pid=worker2.child.pid)
        worker2.until('ready');handover_event('worker2-ready',pid=worker2.child.pid);workers.append(worker2)
        worker2_ready=target.frame(SCHEMA,out/'target-worker2-before-b-ingress.json');shared.rows_equal(worker2_ready,before_stop,'P07.Worker2ReadyUnchanged')
        sink_handover_after=source.sink_frame(out/'sink-after-worker2-ready.json');require(sink_handover_after==sink_handover_before,'P07.HandoverSinkUnchanged')
        b_envelope=dict(Input=42,InstanceId=b,EventId='p07-b-'+uuid.uuid4().hex,OccurredAt=dt.datetime.now(dt.timezone.utc).isoformat())
        write(out/'original-b-event.json',b_envelope)
        b_ingress=role('target-b-ingress',target,'ingress',Sends=2,**b_envelope)
        require(b_ingress.until('accepted')==['Accepted','Duplicate'],'target exact B accepted and duplicate');join(b_ingress)
        handover_event('b-ingress-accepted')
        b_resume_worker,b_resume=wait_any([worker2],'resume-42');capture(b_resume_worker,b_resume,'target-B-resume',target)
        (worker2_gates/'resume-42.release').write_text('release',encoding='ascii')
        outputs={}
        for number,instance in [(41,a),(42,b),(43,c)]:
            worker2.send('output '+str(number)+':'+instance);outputs[str(number)]=worker2.until('output-'+str(number))
        shared.wait_frame(target,SCHEMA,out/'target-settling.json',lambda f:all(r['state']=='Dispatched' for r in f['orcacore_outbox']) and all(r['status']=='Completed' for r in f['orcacore_instance_projections']))
        join(worker2,stop=True)
        final=target.frame(SCHEMA,out/'target-final.json')
        final_observed_at=dt.datetime.now(dt.timezone.utc).isoformat()
        for number,instance in [(41,a),(42,b),(43,c)]:
            cold=role('cold-'+str(number),target,'cold',Input=number,InstanceId=instance)
            require(cold.until('output')==outputs[str(number)],'cold original typed output '+str(number));join(cold)
        shared.rows_equal(target.frame(SCHEMA,out/'target-after-cold.json'),final,'cold output unchanged frame')
        shared.rows_equal(source.frame(SCHEMA,out/'source-final.json'),suffix,'fenced source unchanged through target recovery')
        source.fence(out/'source-final-fence.json')
        sink_final=source.sink_frame(out/'sink-final.json')
        ledgers={r.settings['Nonce']:[json.loads(v) for v in Path(r.settings['Ledger']).read_text(encoding='utf-8').splitlines()] for r in roles}
        handover=dict(worker1=dict(pid=worker1.child.pid,nonce=worker1.settings['Nonce']),worker2=dict(pid=worker2.child.pid,nonce=worker2.settings['Nonce']),
            events=handover_events,beforeStop=before_stop,afterStop=after_stop,afterFence=after_fence,worker2Ready=worker2_ready,
            fence=target_fence,sinkBefore=sink_handover_before,sinkAfter=sink_handover_after)
        proof=dict(identities=identities,sourceCut=cut,sourceSuffix=suffix,restored=restored,beforeIngress=before_ingress,final=final,handover=handover,
            sourceFence=fence,manifest=manifest,physical=physical,sourceSeed=seed_receipt,outputs=outputs,envelopes=[envelope,b_envelope],
            sinkCut=sink_cut,sinkProbe=sink_probe,sinkReady=sink_ready,sinkFinal=sink_final,roles=receipts,ledgers=ledgers,finalObservedAt=final_observed_at)
        write(out/'proof.json',proof)
        verify(proof)
        controls.extend(evidence_controls(proof))
        require(all(r.launch['joined'] and r.launch['nativeExit']==0 and not r.launch['killedOnFailure'] for r in roles),'all recovery roles gracefully joined')
    finally:
        failures=[];primary=sys.exc_info()[1]
        for folder in gate_folders:
            for phase in PHASES:
                try:(folder/(phase+'.release')).write_text('release',encoding='ascii')
                except BaseException as error:failures.append(error)
        for child in reversed(roles):
            try:child.close()
            except BaseException as error:failures.append(error)
        for database in [target,source]:
            try:database.close()
            except BaseException as error:failures.append(error)
        if failures:raise BaseExceptionGroup('P07 cleanup failures',([primary] if primary else [])+failures)
    write(out/'qualification.json',dict(decision='passed',controls=controls,roles=len(roles),physicalEntries=len(physical),scope='Installed current-package ordinary A/B plus C publication; independent same-version cold restore and fenced sequential target-worker handover'))


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    for name in ['repo','feed','output','external']:parser.add_argument('--'+name,type=Path,required=True)
    parser.add_argument('--producer',required=True);parser.add_argument('--image',default='postgres:17.10')
    args=parser.parse_args();out=args.output.resolve();require(not out.exists(),'fresh P07 output');out.mkdir(parents=True)
    dll,packages,consumer=shared.prepare(args.repo.resolve(),args.feed.resolve(),out,args.external.resolve(),args.producer,
        fixture='PostgreSqlRecovery',project_name='Recovery')
    execute(dll,packages,consumer,out,args.image)


if __name__=='__main__':main()
