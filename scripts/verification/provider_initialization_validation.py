"""Independent artifact checks for the five P03 native initialization schedules."""
import base64
import hashlib
import json
import re
import uuid

DIGESTS = {'PostgreSql': '1c23040bc7a6c8d6f891fb723990f958e66c4710f822745f63ebd7a5724aaf1a',
           'SqlServer': 'fe11115a35ad36bc8f9062765ef550f3ec5568e5f9bd90419ce75850ae7a3dff'}
DIAGNOSTICS = {'PostgreSql': "Applied migration '001_initial' content has changed; reset the unreleased provider database or add a new migration id.",
               'SqlServer': "Applied SQL Server migration '001_initial' has a different content digest."}
# Independently reviewed native catalog semantics for the separately pinned 001 sources.
# Generated SQL constraint names, namespace and unstable OIDs were normalized by the native
# fixture; columns, constraints, ordered index membership and sequence ownership remain.
CATALOGS = {'PostgreSql': 'dcdd36650a71c82a84636bd79563e52cbff0d01bd0f3a08d198e2aed7028528e',
            'SqlServer': '22871d0d3c54b300e57de26a8fa7774910490fbb375012f8a50c56a261df6299'}


def validate_workflow_catalog(catalog, binding, require, case):
    require(len(catalog) == 1, f'{case} workflow contract binding missing')
    key = f"definition/{uuid.UUID(binding['definitionId']).hex}/{binding['definitionVersion']}".encode('utf-16-le')
    record = json.loads(catalog[0]['canonical'])
    require(base64.b64decode(catalog[0]['key_bytes']) == key and
            base64.b64decode(catalog[0]['key_digest']) == hashlib.sha256(key).digest() and
            record['plan'] == binding['definitionFingerprint'] and record['digest'] == binding['contractDigest'] ==
            hashlib.sha256(json.dumps(record['manifest'], separators=(',', ':')).encode()).hexdigest(),
            f'{case} workflow catalog identity mismatch')
    inputs = [v['schema'] for v in record['manifest']['values'] if v['path'] == 'root/input']
    require(len(inputs) == 1 and hashlib.sha256(json.dumps(inputs[0], separators=(',', ':')).encode()).hexdigest() ==
            binding['inputSchemaDigest'], f'{case} catalog input schema mismatch')


def utf16_digest(value):
    return hashlib.sha256(value.encode('utf-16-le')).digest()


def validate_sql_activation(markers, store, require, case):
    require(len(markers) == 1, f'{case} activation missing')
    marker = markers[0]
    journal = bytes.fromhex(DIGESTS['SqlServer'])
    shape = bytes.fromhex('66eabd544f937b698592069d1e6a080f234a97f81cc5c2c4c34b9cc4dc70fefb')
    seal = hashlib.sha256(uuid.UUID(store['incarnation']).bytes_le + marker['target_object'].to_bytes(4, 'big', signed=True)
                          + utf16_digest(marker['target_schema']) + utf16_digest(marker['target_database'])
                          + journal + shape + bytes(1)).digest()
    require(marker['singleton'] is True and marker['incarnation'] == store['incarnation'] and
            marker['source_incarnation'] is marker['source_digest'] is marker['reconciliation_digest'] is None and
            base64.b64decode(marker['journal_digest']) == journal and base64.b64decode(marker['shape_digest']) == shape and
            base64.b64decode(marker['seal']) == seal, f'{case} activation seal mismatch')


def validate_work_frame(frame, sql, origin, binding, completed, require):
    instance = origin['instanceId']
    def rows(key): return [json.loads(r) for r in frame[key]]
    stores = rows('orcacore_execution_store')
    authorities = rows('orcacore_instance_authority')
    require(len(stores) == 1 and stores[0]['singleton'] is True and stores[0]['protocol'] == 2 and
            uuid.UUID(stores[0]['incarnation']).int != 0, 'P03 execution store protocol mismatch')
    require(len(authorities) == 1 and authorities[0]['instance_id'] == instance, 'P03 execution authority missing')
    authority = json.loads(authorities[0]['payload'])
    require(authority['Store'] == stores[0]['incarnation'] and authority['Instance'] == instance,
            'P03 execution authority binding mismatch')
    if sql:
        validate_sql_activation(rows('orcacore_activation'), stores[0], require, 'P03')
        require(all(r['state_key'] in ('resource-governance', 'resource-pools') for r in rows('orcacore_provider_state')),
                'P03 unexpected workflow document')
        facts = sorted(rows('orcacore_stream_events'), key=lambda r: r['stream_version'])
        require(len(facts) == (3 if completed else 1) and all(r['instance_id'] == instance for r in facts) and
                [r['stream_version'] for r in facts] == list(range(1, len(facts) + 1)) and
                rows('orcacore_stream_heads') == [{'instance_id': instance, 'stream_version': len(facts)}],
                'P03 native START stream missing')
        types = [r['event_type'] for r in facts]
        starts = [json.loads(r['payload']) for r in facts if r['event_type'] == 'WorkflowStartedEvent']
        records = rows('orcacore_workflow_records')
        require(all(utf16_digest(r['key_text']) == base64.b64decode(r['key_digest']) for r in records),
                'P03 native key digest mismatch')
        bindings = [r for r in records if r['family'] == 'start']
        require(len(bindings) == 1 and bindings[0]['key_text'] == binding['idempotencyKey'] and
                bindings[0]['instance_id'] == instance and json.loads(bindings[0]['payload_json']) == binding,
                'P03 native start binding mismatch')
        checkpoints = [json.loads(r['payload_json']) for r in records if r['family'] == 'checkpoint']
        require(all(r['key_text'] == r['instance_id'] == instance for r in records if r['family'] == 'checkpoint'),
                'P03 native checkpoint key mismatch')
    else:
        facts = sorted(rows('orcacore_events'), key=lambda r: r['version'])
        types = [r['event_type'] for r in facts]
        require(all(r['stream_id'] == instance for r in facts) and [r['version'] for r in facts] == list(range(1, len(facts) + 1)), 'P03 native START stream missing')
        starts = [json.loads(r['payload']) for r in facts if r['event_type'] == 'WorkflowStartedEvent']
        require(rows('orcacore_stream_heads') == [{'instance_id': instance, 'stream_version': 3 if completed else 1}], 'P03 native W mismatch')
        fields = {'idempotencyKey': 'idempotency_key', 'instanceId': 'instance_id', 'definitionId': 'definition_id',
                  'definitionVersion': 'definition_version', 'definitionFingerprint': 'definition_fingerprint', 'inputFingerprint': 'input_fingerprint',
                  'inputSchemaDigest': 'input_schema_digest', 'contractDigest': 'contract_digest'}
        require(rows('orcacore_start_idempotency') == [{native: binding[field] for field, native in fields.items()}], 'P03 native start binding mismatch')
        key = f"{uuid.UUID(binding['definitionId']).hex}/{binding['definitionVersion']}"
        require(len(authorities) == 1 and authorities[0]['instance_id'] == instance and
                authorities[0]['worker_definition'] == key and
                authorities[0]['worker_execution'] == f"{key}/{binding['definitionFingerprint']}/{binding['contractDigest']}" and
                json.loads(authorities[0]['worker_readers']) == [], 'P03 native worker activation mismatch')
        checkpoints = rows('orcacore_checkpoints')
    validate_workflow_catalog(rows('orcacore_contract_bindings'), binding, require, 'P03')
    expected_types = ['WorkflowStartedEvent', 'WorkflowCompletedEvent', 'WorkflowTerminalEvent'] if completed else ['WorkflowStartedEvent']
    require(types == expected_types and len(starts) == 1 and all(starts[0][key] == origin[key] for key in
        ['instanceId', 'eventId', 'commandId', 'causationId', 'definitionId', 'definitionVersion', 'definitionFingerprint',
         'idempotencyKey', 'inputPayload', 'inputContentType', 'inputFingerprint', 'inputSchemaDigest', 'contractDigest']), 'P03 native origin/facts mismatch')
    if completed:
        require(len(checkpoints) == 1 and checkpoints[0]['instanceId' if sql else 'instance_id'] == instance and
                checkpoints[0]['streamVersion' if sql else 'stream_version'] == 3 and checkpoints[0]['status'] == (4 if sql else 'Completed'), 'P03 native terminal checkpoint mismatch')
        envelope = json.loads(base64.b64decode(checkpoints[0]['payload']))
        require(envelope['instanceId'] == instance and envelope['planBinding']['definitionId'] == binding['definitionId'] and
                envelope['planBinding']['planFingerprint'] == binding['definitionFingerprint'] and
                base64.b64decode(envelope['output']['payload']) == b'42', 'P03 native terminal output mismatch')
    else: require(not checkpoints, 'P03 unexpected seed checkpoint')


def validate_initialization_output(text, provider, name, require):
    lines = [l.split('=', 1)[1] for l in text.splitlines() if l.startswith('P03_RESULT=')]
    require(len(lines) == 1, 'P03 missing/duplicate result')
    data = json.loads(lines[0]); sql = provider == 'SqlServer'
    schedule = ('AlteredDigest' if '.AlteredMigrationDigest_' in name else 'MigrationLock' if sql else
                'JournalCreation' if 'JournalCreation' in name else 'UnappliedMigration')
    require(data['provider'] == provider and data['schedule'] == schedule, 'P03 schedule identity mismatch')
    if schedule == 'AlteredDigest':
        require(data['expectedDigest'] == DIGESTS[provider] and re.fullmatch('[0-9a-f]{64}', data['badDigest']) and
                data['badDigest'] != data['expectedDigest'], 'P03 digest identity mismatch')
        require(data['diagnostic'] == DIAGNOSTICS[provider] and data['rejectedReady'] is False and
                data['effectsBeforeHealthy'] == 0 and data['recoveredReady'] is True and data['effects'] == 1,
                'P03 fail-closed readiness/recovery mismatch')
        seed, rejected, recovered = data['seed'], data['rejected'], data['recovered']
        require(len(seed) >= 8 and set(seed) == set(rejected) == set(recovered), 'P03 incomplete work frame')
        journal = 'orcacore_migrations' if sql else 'orcacore_schema_migrations'
        digest_field = 'content_digest' if sql else 'content_hash'
        before_j = [json.loads(r) for r in seed[journal]]
        bad_j = [json.loads(r) for r in rejected[journal]]
        after_j = [json.loads(r) for r in recovered[journal]]
        require(len(before_j) == 1 and before_j[0]['migration_id'] == '001_initial' and before_j[0][digest_field] == DIGESTS[provider], 'P03 original journal mismatch')
        expected_bad = dict(before_j[0], **{digest_field: data['badDigest']})
        require(bad_j == [expected_bad] and after_j == before_j and all(seed[k] == rejected[k] for k in seed if k != journal),
                'P03 failed initializer changed admitted work')
        origin, binding, seed_binding = data['seedOrigin'], data['binding'], data['seedBinding']
        instance = str(uuid.UUID(data['instance'])); start = str(uuid.UUID(data['startEvent']))
        require(origin['instanceId'] == binding['instanceId'] == seed_binding['instanceId'] == instance and origin['eventId'] == start and
                origin['idempotencyKey'] == binding['idempotencyKey'] == seed_binding['idempotencyKey'] == data['key'], 'P03 original start owner mismatch')
        for field in ['definitionId', 'definitionVersion', 'definitionFingerprint', 'inputFingerprint', 'inputSchemaDigest', 'contractDigest']:
            require(origin[field] == binding[field] == seed_binding[field], 'P03 original start binding mismatch')
        require(origin['inputPayload'] == base64.b64encode(b'41').decode() and origin['inputFingerprint'] == hashlib.sha256(b'41').hexdigest().upper(), 'P03 original input mismatch')
        require(seed['orcacore_execution_store'] == recovered['orcacore_execution_store'],
                'P03 execution store changed during recovery')
        validate_work_frame(seed, sql, origin, seed_binding, False, require)
        validate_work_frame(recovered, sql, origin, binding, True, require)
        write, final = data['outbox'], data['finalContinuation']
        payload = base64.b64decode(write['payload']); signal = json.loads(payload)
        require(write['kind'] == 'continue' and write['dispatchAttempt'] == 0 and signal['instanceId'] == instance and signal.get('notBefore') is None,
                'P03 eligible continuation mismatch')
        if sql:
            require(seed['orcacore_activation'] == recovered['orcacore_activation'], 'P03 activation changed during recovery')
        def selected(frame):
            if sql:
                found = [r for r in map(json.loads, frame['orcacore_workflow_records'])
                         if r['family'] == 'outbox' and r['record_id'] == write['outboxRecordId']]
                require(len(found) == 1, 'P03 original continuation missing/duplicate')
                row = found[0]
                item = json.loads(row['payload_json'])
                native = item['write']
                require(native['outboxRecordId'] == row['key_text'] == write['outboxRecordId'] and
                        row['state'] == item['state'] and row['attempt'] == native['dispatchAttempt'] and
                        row['worker_turn'] == item['workerTurn'] and row['worker_instance'] == native['workerInstanceId'] == instance and
                        row['instance_id'] == item['instanceId'] == instance and row['lane'] == native['kind'] == 'continue' and
                        base64.b64decode(row['lane_digest']) == utf16_digest(row['lane']) and row['claimed_until'] is item['claimedUntil'] is None,
                        'P03 native continuation metadata mismatch')
                return item
            found = [r for r in map(json.loads, frame['orcacore_outbox']) if r['outbox_record_id'] == write['outboxRecordId']]
            require(len(found) == 1, 'P03 original continuation missing/duplicate')
            return found[0]
        pending = selected(seed)
        if not sql:
            require(write['workerInstanceId'] == pending['worker_instance_id'] == final['worker_instance_id'] == instance and
                    pending['worker_writer_key'] is None and final['worker_writer_key'] is None and
                    pending['enqueued_at'] == final['enqueued_at'] and pending['enqueued_at'] is not None,
                    'P03 native continuation worker binding mismatch')
        require(pending['state'] == (0 if sql else 'Pending') and pending['claimedUntil' if sql else 'claimed_until'] is None and
                (pending['write']['dispatchAttempt'] if sql else pending['dispatch_attempt']) == 0 and
                (pending['write']['payload'] if sql else pending['payload']) == write['payload'], 'P03 native pending work mismatch')
        require(final == selected(recovered) and final['state'] == (1 if sql else 'Dispatched') and
                (final['write']['dispatchAttempt'] if sql else final['dispatch_attempt']) == 1 and
                (final['write']['payload'] if sql else final['payload']) == write['payload'] and
                (final['instanceId'] if sql else final['instance_id']) == instance, 'P03 original continuation recovery mismatch')
        require(data['finalFacts'].count('WorkflowStartedEvent') == data['finalFacts'].count('WorkflowCompletedEvent') == 1 and
                data['finalFacts'].count('WorkflowTerminalEvent') == 1 and
                data['seedControl'] == 'native eligible continuation absent rejected, exact rollback restored', 'P03 completion/seed control mismatch')
    else:
        schema, reference = data['schema'], data['reference']
        require(schema == reference and all(isinstance(v, list) for v in schema.values()), 'P03 native schema/reference mismatch')
        required = {'tables', 'columns', 'indexes', 'index_columns', 'identity', 'checks', 'functions', 'foreign_keys', 'sequences'} if sql else {'tables', 'columns', 'constraints', 'indexes', 'sequences'}
        require(set(schema) == required and len(schema['tables']) == (17 if sql else 34) and len(schema['columns']) > 40 and
                len(schema['indexes']) >= (7 if sql else 28), 'P03 incomplete native schema')
        require(hashlib.sha256(json.dumps(schema, sort_keys=True, separators=(',', ':')).encode()).hexdigest() == CATALOGS[provider],
                'P03 reviewed native catalog differs')
        journal = [json.loads(r) for r in data['journal']]
        require(journal == [{'migration_id': '001_initial', 'content_digest' if sql else 'content_hash': DIGESTS[provider]}], 'P03 migration journal mismatch')
        require(data['startsJoined'] is True and data['schemaControl'] == 'required index absent rejected, restored accepted', 'P03 cleanup/schema control mismatch')
        samples = [json.loads(r) for r in data['samples']]
        id_key, tag_key = ('session_id', 'program_name') if sql else ('pid', 'application_name')
        require(data['holder'] > 0 and len(samples) == 2 and len({s[id_key] for s in samples}) == 2 and all(s[id_key] > 0 and s[id_key] != data['holder'] for s in samples) and
                len({s[tag_key] for s in samples}) == 2 and sorted(s[tag_key][:6] for s in samples) == ['p03-a-', 'p03-b-'], 'P03 native waiter identity mismatch')
        if sql:
            require(data['firstReady'] is True and data['secondReady'] is True and len({s['transaction_id'] for s in samples}) == 2 and
                    all(s['transaction_id'] > 0 and s['request_owner_type'] == 'TRANSACTION' and s['request_mode'] == 'X' and
                        s['request_status'] == 'WAIT' and s['resource_type'] == 'APPLICATION' and s['statement'] == 'xp_userlock' and
                        'sys.sp_getapplock' in s['caller_statement'] and '[orcacore:migrations:bootstrap]' in s['resource_description'] for s in samples), 'P03 native SQL migration barrier mismatch')
            require(len({s['resource_database_id'] for s in samples}) == 1 and samples[0]['resource_database_id'] > 0 and
                    len({s['resource_description'] for s in samples}) == 1, 'P03 native SQL resource mismatch')
            blockers = {s['session_id']: s['blocking_session_id'] for s in samples}
            require(all(b == data['holder'] or blockers.get(b) == data['holder'] for b in blockers.values()), 'P03 native SQL blocker chain mismatch')
        else:
            target = 'orcacore_schema_migrations' if schedule == 'JournalCreation' else 'orcacore_events'
            leader, follower = sorted(samples, key=lambda row: row[tag_key])
            require(len({s['virtualtransaction'] for s in samples}) == 2 and
                    all(s['virtualtransaction'] and s['xact_start'] and s['wait_event'] == 'advisory' for s in samples) and
                    'create table if not exists ' + target in leader['query'].lower() and
                    "pg_advisory_xact_lock(hashtext('OrcaCore:bootstrap'), hashtext(current_schema()))" in follower['query'] and
                    leader['blockers'] == '{' + str(data['holder']) + '}' and
                    follower['blockers'] == '{' + str(leader['pid']) + '}', 'P03 native PG barrier mismatch')
            outcomes = data['nativeErrors']
            require(len(outcomes) == 2 and {e['tag'] for e in outcomes} == {s[tag_key] for s in samples} and
                    all(e['outcome'] == 'Ready' and e['ready'] is True for e in outcomes), 'P03 first-start outcomes mismatch')
        cold = data['cold']
        require(all(type(cold[key]) is int for key in ['effects', 'evaluationsAfterTerminalRetry', 'version']) and
                cold['ready'] is True and cold['coldReaderReady'] is True and cold['input'] == 41 and cold['output'] == 42 and
                cold['effects'] == cold['evaluationsAfterTerminalRetry'] == 1 and cold['retryWasExisting'] is True and
                cold['status'] == 'Completed' and cold['version'] == len(cold['finalFacts']) and
                cold['finalFacts'].count('WorkflowStartedEvent') == cold['finalFacts'].count('WorkflowCompletedEvent') == 1 and
                cold['finalFacts'].count('WorkflowTerminalEvent') == 1 and
                cold['origin']['instanceId'] == cold['instance'] and cold['origin']['idempotencyKey'] == cold['key'] and
                cold['origin']['inputPayload'] == base64.b64encode(b'41').decode() and
                cold['origin']['inputFingerprint'] == hashlib.sha256(b'41').hexdigest().upper(), 'P03 cold usable persistence mismatch')
        speculative = cold['initSpeculation']
        require(type(speculative['evaluationsBeforeCommit']) is int and type(speculative['preCommitW']) is int and
                speculative['secondHostReplayed'] is True and speculative['evaluationsBeforeCommit'] == 1 and
                speculative['actors'] in (['Hosted'], ['Public']) and speculative['preCommitW'] == 1 and
                speculative['checkpointAbsent'] is True and speculative['originBefore'] == cold['origin'] and
                speculative['binding']['instanceId'] == cold['instance'] and speculative['binding']['idempotencyKey'] == cold['key'] and
                all(speculative['binding'][key] == cold['origin'][key] for key in ['definitionId', 'definitionVersion', 'definitionFingerprint', 'inputFingerprint']),
                'P03 speculative Init boundary mismatch')
    return data
