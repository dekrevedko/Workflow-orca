"""Execute the native provider-fault matrix; discovery alone never earns credit."""
from __future__ import annotations

import argparse
import base64
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import time
import uuid
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
if not __debug__:
    raise RuntimeError("Optimized Python is forbidden for qualification")

ROOT = Path(__file__).resolve().parents[2]
NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
DOMAINS = ("workflow", "dag", "governance")
COUNTERS = {"total", "executed", "passed", "failed", "error", "timeout", "aborted", "inconclusive",
            "passedButRunAborted", "notRunnable", "notExecuted", "disconnected", "warning", "completed", "inProgress", "pending"}


def profile(case, provider):
    project = f'OrcaCore.Providers.{provider}.Tests'
    if case == 'P01':
        owner = provider + 'NativeFaultTests'
        method = 'NativeAbortAfterStaging_PreservesFullFrame_ThenRetries'
        arguments = [f'(domain: "{d}")' for d in DOMAINS]
        helpers = ['DagRunCertification.ProviderFault.cs', 'ProviderNativeFaultCertification.cs', 'ProviderNativeFaultCertification.Frames.cs']
    elif case == 'P02':
        owner = provider + 'ProviderResponseFaultTests'
        method = 'LostProviderReply_ColdOwnerReconcilesExactIntent'
        arguments = [f'(protocol: {p}, schedule: {s})' for p in ['Start', 'Inbox'] for s in ['NoCommit', 'Committed', 'Competitor']]
        helpers = ['ProviderResponseFaultCertification.cs', 'DurableHandoffPortProbe.cs']
    elif case == 'P04':
        owner = provider + 'DatabaseRestartTests'
        method = 'DatabaseCrash_RetainsStoreAndFencesLiveOldClaimant'
        arguments = ['']
        helpers = ['ProviderDatabaseRestartCertification.cs', 'ProviderResponseFaultCertification.cs',
                   'ProviderNativeFaultCertification.cs', 'DurableHandoffPortProbe.cs']
    else:
        require(case == 'P03', 'Unknown case')
        owner = provider + 'InitializationFaultTests'
        prefix = project + '.' + owner
        expected = {prefix + '.AlteredMigrationDigest_PreventsReadinessAndPreservesAdmittedWork'}
        if provider == 'PostgreSql':
            expected |= {prefix + '.CompetingFreshHosts_LeaveCompleteSchemaAndSupportColdRetry(schedule: "' + s + '")'
                         for s in ['JournalCreation', 'UnappliedMigration']}
        else: expected.add(prefix + '.CompetingFreshHosts_WaitForNativeMigrationLock_ThenSupportColdRetry')
        return project, f'tests/{project}/{owner}.cs', prefix, expected, ['ProviderInitializationFaultCertification.cs',
            'ProviderResponseFaultCertification.cs', 'ProviderNativeFaultCertification.cs', 'DurableHandoffPortProbe.cs']
    prefix = project + '.' + owner + '.' + method
    return project, f'tests/{project}/{owner}.cs', prefix, {prefix + a for a in arguments}, helpers


def validate_response_output(text, protocol, schedule, provider):
    lines = [l[len('P02_RESULT='):] for l in text.splitlines() if l.startswith('P02_RESULT=')]
    require(len(lines) == 1, 'P02 missing/duplicate result')
    data = json.loads(lines[0])
    require(isinstance(data, dict) and data['protocol'] == protocol and data['schedule'] == schedule, 'P02 wrong schedule identity')
    require(data['visibleException'] == 'System.IO.IOException' and data['visibleMessage'] == 'P02 selected provider response unavailable', 'P02 wrong visible outcome')
    require(data['publicIngress'] == 'OrcaCore.Durable.Hosting.DurableWorkflowEventIngress' and
            data['publicRegistry'] == 'OrcaCore.Engine.Durable.DurableWorkflowDefinitionRegistry', 'P02 public DI boundary mismatch')
    native_types = {'PostgreSql': 'OrcaCore.Providers.PostgreSql.PostgreSqlWorkflowStore',
                    'SqlServer': 'OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStore'}
    require(data['nativeProvider'] == native_types[provider], 'P02 wrong native provider')
    require(data['originalNativeCommitted'] is (schedule == 'Committed'), 'P02 wrong original native cut')
    require(data['completed'] == 1 and data['finalFacts'].count('WorkflowStartedEvent') == 1 and
            data['finalFacts'].count('WorkflowCompletedEvent') == 1 and data['finalFacts'].count('WorkflowTerminalEvent') == 1,
            'P02 terminal facts mismatch')
    if protocol == 'Start':
        original, winner = str(uuid.UUID(data['originalCandidate'])), str(uuid.UUID(data['winner']))
        expected_input = 9 if schedule == 'Competitor' else 7
        expected_hash = hashlib.sha256(str(expected_input).encode()).hexdigest().upper()
        require(data['observedVersion'] == (0 if schedule == 'NoCommit' else 1), 'P02 cold start W mismatch')
        require(data['originalFaultHits'] == 1 and data['expectedInput'] == expected_input and data['expectedFingerprint'] == expected_hash, 'P02 start intent evidence mismatch')
        require(data['originalStart']['instanceId'] == original and data['originalStart']['inputPayload'] == base64.b64encode(b'7').decode(), 'P02 refused candidate mismatch')
        require(data['initialized'] == 1 and data['finalFacts'].count('WorkflowWaitMatchedEvent') == 1, 'P02 duplicate start progression')
        binding = data['postRetryBinding']; origin = data['finalOrigin']
        require(binding['instanceId'] == winner and binding['inputFingerprint'] == expected_hash and
                origin['instanceId'] == winner and origin['inputFingerprint'] == expected_hash and
                origin['inputPayload'] == base64.b64encode(str(expected_input).encode()).decode(), 'P02 durable winning input mismatch')
        for key in ['definitionId', 'definitionVersion', 'definitionFingerprint']:
            require(binding[key] == origin[key] == data['originalStart'][key], 'P02 durable definition mismatch')
        require(data['originalStartEvent'] == origin['eventId'], 'P02 recorded origin identity mismatch')
        require(binding['idempotencyKey'] == origin['idempotencyKey'] == data['originalStart']['idempotencyKey'], 'P02 ordinal start key mismatch')
        if schedule == 'NoCommit':
            require(data['binding'] is None and data['stagedStart'] is None and original != winner and
                    data['retryOutcome'] == 'Accepted' and data['retryWasExisting'] is False, 'P02 no-commit reconciliation mismatch')
        else:
            require(data['binding'] == binding and data['stagedStart'] == origin, 'P02 staged native winner changed')
            if schedule == 'Committed':
                require(original == winner and data['competitorCandidate'] is None and data['retryOutcome'] == 'Accepted' and data['retryWasExisting'] is True, 'P02 committed reconciliation mismatch')
                require(origin['eventId'] == data['originalStart']['eventId'], 'P02 submitted origin identity mismatch')
            else:
                require(data['competitorCandidate'] == winner and original != winner and data['competitorNativeCommitted'] is True and
                        data['competitorFaultHits'] == 1 and data['retryOutcome'] == 'Conflict' and data['retryWasExisting'] is None, 'P02 competing intent adopted')
    else:
        require(protocol == 'Inbox', 'P02 unknown protocol')
        event_id, instance = str(uuid.UUID(data['eventId'])), str(uuid.UUID(data['instance']))
        original_cause, changed_cause = str(uuid.UUID(data['originalCause'])), str(uuid.UUID(data['changedCause']))
        require(len({event_id, original_cause, changed_cause}) == 3 and data['originalFingerprint'] != data['changedFingerprint'], 'P02 causal intent collapsed')
        expected_fingerprint = data['changedFingerprint'] if schedule == 'Competitor' else data['originalFingerprint']
        require(data['winningFingerprint'] == expected_fingerprint and re.fullmatch('[0-9A-F]{64}', expected_fingerprint), 'P02 inbox fingerprint mismatch')
        require(data['parkedVersion'] > 0 and data['secondVersion'] > data['parkedVersion'] and data['firstWait'] != data['secondWait'], 'P02 wait occurrence evidence mismatch')
        require(len(data['matchEvents']) == 2 and data['matchEvents'][0] == event_id and len(set(data['matchEvents'])) == 2 and
                len(data['matchWaits']) == 2 and data['matchWaits'] == [data['firstWait'], data['secondWait']], 'P02 matched identity mismatch')
        require(data['terminalStatus'] == 'Completed' and data['finalFacts'].count('WorkflowWaitMatchedEvent') == 2 and
                data['finalFacts'].count('WorkflowWaitRegisteredEvent') == 2, 'P02 wait or terminal progression mismatch')
        applied = data['appliedRecord']
        def same_record(left, right):
            # JSON booleans and floating-point values must not alias integer record fields.
            return json.dumps(left, sort_keys=True) == json.dumps(right, sort_keys=True)
        require(applied['state'] == 1 and same_record(data['afterTerminalRecord'], applied) and applied['envelopeFingerprint'] == expected_fingerprint,
                'P02 immutable inbox record changed')
        require(applied['eventId'] == event_id and applied['instanceId'] == instance and
                type(applied['acceptanceSequence']) is int and applied['acceptanceSequence'] > 0,
                'P02 native inbox ownership mismatch')
        envelope = applied['envelope']; route = envelope['route']
        require(envelope['eventId'] == event_id and envelope['causationEventId'] == (changed_cause if schedule == 'Competitor' else original_cause) and
                envelope['eventName'] == 'p02-two-waits' and envelope['eventContractVersion'] == 1 and
                route['kind'] == 'direct' and route['instanceId'] == instance and envelope['payload'] is None and envelope['payloadContentType'] is None,
                'P02 submitted inbox envelope mismatch')
        require(all(type(applied[key]) is int for key in ('state', 'generation', 'revision', 'matchedWaitSequence')) and
                applied['generation'] == 0 and applied['revision'] == 2 and
                applied['matchedWaitId'] == data['firstWait'] and applied['matchedWaitSequence'] == 1,
                'P02 applied delivery revision or wait binding mismatch')
        expected_outcome = {'NoCommit': 'Accepted', 'Committed': 'Duplicate', 'Competitor': 'Rejected'}[schedule]
        require(data['retryOutcome'] == expected_outcome, 'P02 public ingress classification mismatch')
        if schedule == 'NoCommit': require(data['beforeRecord'] is None and data['receivedBeforeRetry'] == 'Absent', 'P02 refused inbox already owned')
        else:
            expected_received = dict(applied, state=0, revision=1, matchedWaitId=None, matchedWaitSequence=None)
            require(data['receivedBeforeRetry'] == 'Received' and same_record(data['beforeRecord'], expected_received),
                    'P02 Received-to-Applied identity changed')
    return data


def validate_sql_native_frames(before, after, domain, stage, sessions):
    from provider_initialization_validation import DIGESTS, validate_sql_activation, utf16_digest
    def rows(frame, component): return [json.loads(row) for row in frame[component]]
    def single(frame, component):
        values = rows(frame, component)
        require(len(values) == 1, 'Positive missing/duplicate SQL singleton: ' + component)
        return values[0]
    def added(component):
        require(set(before[component]) <= set(after[component]), 'Positive SQL canary modified: ' + component)
        return [json.loads(row) for row in after[component] if row not in before[component]]
    families = {'workflow': ['checkpoint', 'inbox', 'outbox', 'projection', 'route', 'start', 'summary', 'timer'],
                'dag': ['outbox', 'outbox'], 'governance': []}[domain]
    allowed = {'workflow': {'orcacore_stream_heads', 'orcacore_stream_events', 'orcacore_instance_authority',
                            'orcacore_acceptance', 'orcacore_worker_turn', 'orcacore_workflow_records'},
               'dag': {'dag_runs', 'dag_run_operations', 'dag_run_events', 'dag_run_nodes', 'dag_run_lease_requests',
                       'orcacore_worker_turn', 'orcacore_workflow_records'},
               'governance': {'orcacore_instance_authority', 'orcacore_provider_state', 'doc:resource-governance:streams'}}[domain]
    require(all(before[k] == after[k] for k in before.keys() - allowed), 'Positive unrelated SQL component changed')
    store = single(after, 'orcacore_execution_store')
    journal = single(after, 'orcacore_migrations')
    require(store['singleton'] is True and store['protocol'] == 2 and uuid.UUID(store['incarnation']).int and
            journal['migration_id'] == '001_initial' and journal['content_digest'] == DIGESTS['SqlServer'],
            'Positive SQL execution store or journal mismatch')
    validate_sql_activation(rows(after, 'orcacore_activation'), store, require, 'P01')
    schema = single(after, 'orcacore_activation')['target_schema']
    records = added('orcacore_workflow_records')
    require(sorted(r['family'] for r in records) == families, 'Positive SQL native family delta')
    require(all(base64.b64decode(r['key_digest']) == utf16_digest(r['key_text']) for r in records),
            'Positive SQL key digest mismatch')
    outbox = [r for r in records if r['family'] == 'outbox']
    previous_turn = single(before, 'orcacore_worker_turn')['high_water']
    turn = single(after, 'orcacore_worker_turn')['high_water']
    require(type(turn) is type(previous_turn) is int and turn == previous_turn + len(outbox) and
            sorted(r['worker_turn'] for r in outbox) == list(range(previous_turn + 1, turn + 1)),
            'Positive SQL worker turn mismatch')
    for row in outbox:
        payload = json.loads(row['payload_json'])
        write = payload['write']
        require(row['record_id'] == row['key_text'] == write['outboxRecordId'] and row['lane'] == write['kind'] and
                base64.b64decode(row['lane_digest']) == utf16_digest(row['lane']) and
                row['recipient_id'] == write['recipientHostId'] and row['subscription_id'] == write['dagRunSubscriptionId'] and
                row['state'] == payload['state'] == 0 and row['claimed_until'] is payload['claimedUntil'] is None and
                row['attempt'] == write['dispatchAttempt'] == 0 and row['worker_turn'] == payload['workerTurn'],
                'Positive SQL typed outbox mismatch')
    if domain == 'workflow':
        table, previous = 'orcacore_stream_events', 0
        facts = sorted(added(table), key=lambda r: r['stream_version'])
        require([r['stream_version'] for r in facts] == [1, 2, 3] and [r['event_type'] for r in facts] ==
                ['WorkflowStartedEvent', 'WorkflowWaitRegisteredEvent', 'WorkflowTimerScheduledEvent'], 'Positive SQL workflow facts')
        identity = facts[0]['instance_id']
        require(added('orcacore_stream_heads') == [{'instance_id': identity, 'stream_version': 3}] and
                all(r['instance_id'] == json.loads(r['payload'])['instanceId'] == identity for r in facts) and
                len({json.loads(r['payload'])['eventId'] for r in facts}) == 3 and
                all(r['instance_id'] == identity for r in records), 'Positive SQL workflow W/identity mismatch')
        authorities = added('orcacore_instance_authority')
        require(len(authorities) == 1 and authorities[0]['instance_id'] == identity and
                json.loads(authorities[0]['payload'])['Store'] == store['incarnation'] and
                json.loads(authorities[0]['payload'])['Instance'] == identity, 'Positive SQL authority mismatch')
        values = {r['family']: json.loads(r['payload_json']) for r in records}
        require(values['checkpoint']['streamVersion'] == values['summary']['streamVersion'] == 3 and
                values['timer']['request']['timerId'] == json.loads(facts[-1]['payload'])['timerId'] and
                values['route']['route']['instanceId'] == identity and
                all(values[k]['instanceId'] == identity for k in values.keys() - {'route', 'timer'}),
                'Positive SQL workflow payload mismatch')
        delivery = next(r for r in records if r['family'] == 'inbox')
        old, new = (single(frame, 'orcacore_acceptance') for frame in (before, after))
        require(old['singleton'] is new['singleton'] is True and
                type(old['high_water']) is type(new['high_water']) is type(delivery['acceptance']) is int and
                old['high_water'] + 1 == new['high_water'] == delivery['acceptance'],
                'Positive workflow inbox acceptance sequence mismatch')
        require(type(values['inbox']['acceptanceSequence']) is int and
                values['inbox']['acceptanceSequence'] == delivery['acceptance'] and
                values['inbox']['eventId'] == delivery['key_text'], 'Positive workflow native inbox differs from payload')
    elif domain == 'dag':
        table, previous = 'dag_run_operations', 1
        operations = added(table)
        require(len(operations) == 1 and operations[0]['result_version'] == 2, 'Positive SQL DAG receipt missing')
        identity = operations[0]['operation_id']
        receipt = json.loads(base64.b64decode(operations[0]['receipt_payload']))
        require(receipt['operationId'] == identity and receipt['resultVersion'] == 2 and receipt['outcome'] == 'Committed' and
                receipt['operationFingerprint'] == operations[0]['operation_fingerprint'] and
                all(r['instance_id'] == operations[0]['run_id'] for r in records), 'Positive SQL DAG receipt mismatch')
    else:
        table, identity = 'orcacore_provider_state', 'resource-governance'
        previous = single(before, table)['state_revision']
        for frame, revision in [(before, previous), (after, previous + 1)]:
            row = single(frame, table)
            by_partition = lambda r: r['partitionId']
            require(row['state_key'] == identity and row['state_revision'] == revision and
                    sorted(json.loads(row['payload_json'])['streams'], key=by_partition) ==
                    sorted(rows(frame, 'doc:resource-governance:streams'), key=by_partition),
                    'Positive SQL governance native document mismatch')
        old, new = (json.loads(single(frame, 'orcacore_instance_authority')['payload']) for frame in (before, after))
        require(old['Floor'] <= new['Floor'] and dict(old, Floor=new['Floor']) == new, 'Positive SQL canary authority changed')
    require((stage['spid'], stage['transaction'], stage['controller']) == sessions and
            (stage['table'], stage['identity'], stage['previous']) == (table, identity, previous) and
            all(re.fullmatch('p01-[a-f0-9]{32}', stage[k]) for k in ['tag', 'key']) and
            '[' + stage['key'][:32] + ']' in stage['resource'], 'P01 staged lock or identity mismatch')
    statement = ' '.join(stage['statement'].replace('[', '').replace(']', '').lower().split())
    write = {'workflow': 'insert', 'dag': 'insert into', 'governance': 'update'}[domain]
    require(f'{write} {schema}.{table}' in statement, 'P01 staged native write mismatch')
    return [json.loads(r['payload_json']) for r in outbox]


def validate_positive_frames(before, after, domain, provider, stage, sessions):
    def rows(frame, key): return [json.loads(r) for r in frame[key]]
    def selected(frame, key, field, value):
        found = [r for r in rows(frame, key) if r[field] == value]
        require(len(found) == 1, 'Positive selected identity missing/duplicate: ' + key)
        return found[0]
    sql = provider == 'SqlServer'
    if sql:
        added_outbox = validate_sql_native_frames(before, after, domain, stage, sessions)
        if domain == 'workflow': return
    if domain == 'workflow':
        key, id_field = 'orcacore_stream_heads', 'instance_id'
        old_ids = {r[id_field] for r in rows(before, key)}
        new = [r for r in rows(after, key) if r[id_field] not in old_ids]
        require(len(new) == 1, 'Positive workflow creation missing')
        instance = new[0][id_field]
        require(new[0]['stream_version'] == 3, 'Positive workflow W/facts mismatch')
        checkpoint = selected(after, 'orcacore_checkpoints', id_field, instance)
        require(checkpoint['stream_version'] == 3, 'Positive checkpoint W mismatch')
        expected_deltas = {'orcacore_stream_heads': 1, 'orcacore_events': 3, 'orcacore_checkpoints': 1, 'orcacore_inbox': 1,
                           'orcacore_inbox_routes': 1, 'orcacore_start_idempotency': 1, 'orcacore_outbox': 1,
                           'orcacore_instance_projections': 1, 'orcacore_active_wait_projections': 1, 'orcacore_timers': 1}
        for component, delta in expected_deltas.items():
            require(len(after[component]) == len(before[component]) + delta, 'Positive workflow component delta: ' + component)
            require(set(before[component]) <= set(after[component]), 'Workflow canary modified: ' + component)
        for component in ['orcacore_inbox', 'orcacore_start_idempotency', 'orcacore_outbox', 'orcacore_instance_projections', 'orcacore_timers']:
            selected(after, component, id_field, instance)
    elif domain == 'dag':
        head = rows(after, 'dag_runs')
        require(len(head) == 1 and head[0]['version'] == 2, 'Positive DAG head mismatch')
        run = head[0]['run_id']
        old_head = selected(before, 'dag_runs', 'run_id', run)
        require(old_head['version'] == 1 and old_head['owner_fence'] == head[0]['owner_fence'] and
                old_head['lease_request_id'] == head[0]['lease_request_id'], 'Positive DAG original fence mismatch')
        for component in ['dag_run_events', 'dag_run_operations']:
            require(len(after[component]) == len(before[component]) + 1, 'Positive DAG component delta: ' + component)
            require(set(before[component]) <= set(after[component]), 'Prior DAG fact/receipt changed')
        operations = [r for r in rows(after, 'dag_run_operations') if r['result_version'] == 2 and r['run_id'] == run]
        require(len(operations) == 1, 'Positive DAG receipt missing')
        outbox = added_outbox if sql else rows(after, 'orcacore_outbox')
        notices = [r for r in outbox if (r['write']['dagRunOwner'] if sql else r['dag_run_owner']) == run and
                   (r['write']['dagRunSubscriptionId'] if sql else r['dag_run_subscription_id']) is not None]
        require(len(notices) == 1 and notices[0]['observerVersion' if sql else 'observer_version'] == 2, 'Positive addressed DAG notice missing')
        if not sql: require(len(outbox) == len(before['orcacore_outbox']) + 2, 'Positive DAG outbox delta')
    else:
        key = 'doc:resource-governance:streams' if sql else 'orcacore_resource_governance_streams'
        field = 'partitionId' if sql else 'partition_id'
        old = selected(before, key, field, 'native-target')
        new = selected(after, key, field, 'native-target')
        require(old['version'] == 1 and new['version'] == 3, 'Positive governance G delta')
        if sql: old_records, new_records = old['records'], new['records']
        else:
            old_records = [r for r in rows(before, 'orcacore_resource_governance_records') if r['partition_id'] == 'native-target']
            new_records = [r for r in rows(after, 'orcacore_resource_governance_records') if r['partition_id'] == 'native-target']
        require(len(old_records) == 1 and len(new_records) == 3 and sorted(r['sequence'] for r in new_records) == [1, 2, 3], 'Positive governance history delta')


def validate_output(text, domain, provider):
    cuts = re.findall(rf"^domain={domain}; writer=([0-9]+); transaction=([0-9]+); controller=([0-9]+); before=([a-f0-9]{{64}})$", text, re.M)
    require(len(cuts) == 1, "Missing/duplicate native cut")
    writer, transaction, controller = (int(x) for x in cuts[0][:3])
    require(min(writer, transaction, controller) > 0 and writer != controller, "Invalid native session/transaction identity")
    frames, frame_hashes = {}, {}
    for label in ("FRAME_BEFORE", "FRAME_ABORT", "FRAME_RETRY") + (("FRAME_REPLAY",) if domain == "dag" else ()):
        found = [line[len(label) + 1:] for line in text.splitlines() if line.startswith(label + "=")]
        require(len(found) == 1, "Missing/duplicate cold frame: " + label)
        frame = json.loads(found[0])
        require(isinstance(frame, dict) and len(frame) >= 8, "Malformed/truncated cold frame")
        for key, rows in frame.items():
            require(isinstance(key, str) and isinstance(rows, list) and
                    all(isinstance(r, str) and isinstance(json.loads(r), dict) for r in rows),
                    "Malformed component rows: " + str(key))
        frames[label], frame_hashes[label] = frame, hashlib.sha256(found[0].encode()).hexdigest()
    require(frames['FRAME_BEFORE'] == frames['FRAME_ABORT'], "Independent sampled abort frame differs")
    require(frame_hashes['FRAME_BEFORE'] == cuts[0][3], "Cut hash does not bind the before frame")
    require(frames['FRAME_RETRY'] != frames['FRAME_BEFORE'], "Vacuous retry frame")
    if domain == 'dag':
        require(frames['FRAME_RETRY'] == frames['FRAME_REPLAY'], "DAG replay changed committed frame")
    require(set(frames['FRAME_BEFORE']) == set(frames['FRAME_RETRY']), "Component set drift")
    mandatory = ({'orcacore_events', 'orcacore_checkpoints', 'orcacore_instance_projections', 'orcacore_inbox', 'orcacore_outbox',
                  'orcacore_start_idempotency', 'orcacore_timers', 'orcacore_inbox_routes', 'orcacore_resource_governance_records'}
                 if provider == 'PostgreSql' else
                 {'orcacore_provider_state', 'orcacore_workflow_records', 'orcacore_subscription_members', 'orcacore_activation',
                  'orcacore_execution_store', 'orcacore_instance_authority', 'orcacore_contract_bindings', 'orcacore_migrations',
                  'orcacore_stream_heads', 'orcacore_stream_events', 'orcacore_acceptance', 'orcacore_worker_turn'})
    mandatory |= {'orcacore_ordinary_budgets', 'orcacore_ordinary_waits'}
    mandatory |= {'dag_runs', 'dag_run_events', 'dag_run_operations', 'dag_run_nodes', 'dag_run_lease_requests', 'dag_run_subscriptions'}
    stage = None
    if provider == 'SqlServer':
        if domain == 'governance': mandatory.add('doc:resource-governance:streams')
        require(mandatory == set(frames['FRAME_RETRY']), 'Unexpected SQL component set')
        stages = [json.loads(line.split('=', 1)[1]) for line in text.splitlines() if line.startswith('P01_STAGE=')]
        require(len(stages) == 1, 'Missing/duplicate P01 staged lock')
        stage = stages[0]
    else:
        require(mandatory <= set(frames['FRAME_RETRY']), "Required provider components omitted")
    try: validate_positive_frames(frames['FRAME_BEFORE'], frames['FRAME_RETRY'], domain, provider, stage, (writer, transaction, controller))
    except (KeyError, TypeError, ValueError, AttributeError) as error: raise RuntimeError('Malformed positive frame') from error
    native = re.findall(rf'^NATIVE_ABORT={provider}; exception=([^;]+); state=([^;]+); cause=([^;]+); rollbackComplete=true; sampledAbort=([a-f0-9]{{64}})$', text, re.M)
    require(len(native) == 1, 'Missing/duplicate native failure')
    exception, state, cause, sampled = native[0]
    allowed = {('Microsoft.Data.SqlClient.SqlException', '596/21', 'server-kill')} if provider == 'SqlServer' else {('Npgsql.PostgresException', '57P01', 'server-administrative-shutdown')}
    if provider == 'PostgreSql' and domain == 'workflow':
        allowed |= {('Npgsql.NpgsqlException', 'connection-loss', c) for c in ['System.IO.IOException', 'System.IO.EndOfStreamException', 'System.Net.Sockets.SocketException']}
    require((exception, state, cause) in allowed, "Wrong native failure discriminator")
    require(sampled == frame_hashes['FRAME_ABORT'], "Native failure does not bind sampled abort")
    components = ({'workflow': {('orcacore_instance_projections', 'ErrorSummary'), ('orcacore_outbox', 'Payload')},
                   'dag': {('dag_run_operations', 'resultVersion')}, 'governance': {('orcacore_resource_governance_records', 'checksum')}}
                  if provider == 'PostgreSql' else
                  {'workflow': {('orcacore_workflow_records', 'ErrorSummary'), ('orcacore_workflow_records', 'Payload')},
                   'dag': {('dag_run_operations', 'resultVersion')}, 'governance': {('doc:resource-governance:streams', 'checksum')}})[domain]
    controls = [line for line in text.splitlines() if line.startswith('COMMITTED_CONTROL=')]
    require(len(controls) == len(components), "Missing/duplicate committed controls")
    seen = set()
    for line in controls:
        match = re.fullmatch(r'COMMITTED_CONTROL=([^;]+); original=([a-f0-9]{64}); altered=([a-f0-9]{64}); named=Committed component changed: ([^;]+); positive=([^;]+); positiveMember=([^;]+)', line)
        require(match is not None, 'Malformed committed control')
        component, original, altered, named, failure, member = match.groups()
        require((component, member) in components - seen and named == component, 'Wrong/duplicate control identity')
        require(original == frame_hashes['FRAME_RETRY'] and altered != original and failure in {'TrueException', 'EqualException', 'XunitException'}, 'Wrong control assertion or frame binding')
        seen.add((component, member))
    retries = re.findall(r'^retry=([a-f0-9]{64}); tables=(.+)$', text, re.M)
    require(len(retries) == 1 and retries[0][0] == frame_hashes['FRAME_RETRY'], 'Missing/wrong retry observation')
    table_rows = [entry.rsplit(':', 1) for entry in retries[0][1].split(',')]
    require(len(table_rows) == len(frames['FRAME_RETRY']) and len({r[0] for r in table_rows}) == len(table_rows), 'Duplicate/missing table count')
    require({k: int(v) for k, v in table_rows} == {k: len(v) for k, v in frames['FRAME_RETRY'].items()}, 'Wrong component cardinalities')
    return controls


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def source_index():
    paths = subprocess.check_output(["git", "ls-files", "-co", "--exclude-standard", "-z"], cwd=ROOT).decode().split("\0")
    selected = []
    for name in sorted(set(paths) - {""}):
        path = ROOT / name
        require(path.is_file(), 'Deleted or inaccessible input in Git/working inventory: ' + name)
        selected.append({"path": name, "sha256": sha(path), "bytes": path.stat().st_size})
    require(len(selected) > 100, "Empty source inventory")
    return selected


def launch(argv, stem, output, commands, timeout=600, expected_exit=0):
    command = [str(x) for x in argv]
    started = datetime.datetime.now(datetime.timezone.utc).isoformat()
    with (output / (stem + ".stdout")).open("xb") as stdout, (output / (stem + ".stderr")).open("xb") as stderr:
        options = dict(cwd=ROOT, stdout=stdout, stderr=stderr)
        if os.name == 'nt': options['creationflags'] = subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP
        else: options['start_new_session'] = True
        child = subprocess.Popen(command, **options)
        tick = time.monotonic()
        timed_out = False
        primary, errors, code = None, [], None
        try:
            try: code = child.wait(timeout=timeout)
            except subprocess.TimeoutExpired: timed_out = True; raise
        except BaseException as error:
            primary = error
            raise
        finally:
            try:
                if child.poll() is None:
                    try:
                        if os.name == "nt":
                            killed = subprocess.run(["taskkill", "/PID", str(child.pid), "/T", "/F"], check=False,
                                                    stdout=stderr, stderr=stderr, timeout=30)
                            require(killed.returncode == 0, 'Process-tree termination failed')
                        else: os.killpg(child.pid, signal.SIGKILL)
                    except ProcessLookupError: pass
                    except Exception as error: errors.append(type(error).__name__ + ': ' + str(error))
            finally:
                if child.poll() is None:
                    try: child.kill()
                    except Exception as error: errors.append(type(error).__name__ + ': ' + str(error))
                try: code = child.wait(timeout=30)
                except Exception as error: errors.append(type(error).__name__ + ': ' + str(error))
                record = {"command": command, "pid": child.pid, "joined": child.poll() is not None,
                          "exit": code, "timedOut": timed_out, "startedAtUtc": started,
                          "elapsedSeconds": time.monotonic() - tick,
                          "stdoutSha256": sha(output / (stem + ".stdout")),
                          "stderrSha256": sha(output / (stem + ".stderr")), 'cleanupErrors': errors}
                commands.append(record)
                (output / "commands.json").write_bytes((json.dumps(commands, indent=2) + "\n").encode())
            if errors and primary is None: raise RuntimeError('Native cleanup failed: ' + str(errors))
    require(not timed_out and code == expected_exit, "Native command failed: " + stem)
    return (output / (stem + ".stdout")).read_text(encoding="utf-8-sig")


def fixture_lifetime_profile():
    prefix = 'OrcaCore.Providers.SqlServer.Tests.SqlServerDatabaseRestartTests.FixtureLifetime_PreservesFailureAndAttemptsEveryDisposal'
    return prefix, {prefix + '(mode: "' + mode + '")' for mode in ['Success', 'Primary', 'Cleanup', 'Dual', 'Cancellation']}


def write_lifetime_profile():
    owner = 'OrcaCore.Providers.SqlServer.Tests.SqlServerWriteLifetimeTests.'
    prefix = owner + 'WriteLifetime_PreservesBodySqlAndExistingFallback'
    expected = {prefix + f'(body: "{body}", cleanup: {cleanup}, asynchronous: {asynchronous})'
                for body in ['Success', 'Sql', 'Domain', 'Cancellation', 'AcquireSql', 'AcquireDomain']
                for cleanup in range(4) for asynchronous in ['False', 'True']}
    expected.add(owner + 'ExistingDiagnosticSlot_IsRetainedWithoutMaskingPrimaryOrSkippingDisposal')
    return owner, expected


def validate_results(trx_path, provider, prefix, expected, binary_dir, project_name, case='P01'):
    tree = ET.parse(trx_path)
    counters = tree.find(".//t:Counters", NS).attrib
    require(set(counters) == COUNTERS, "TRX counter schema differs")
    count = len(expected)
    require(all(int(counters[key]) == (count if key in {"total", "executed", "passed"} else 0) for key in COUNTERS),
            "Empty/skipped/failed/non-completed native selection")
    results = tree.findall(".//t:UnitTestResult", NS)
    require(len(results) == count and {r.attrib["testName"] for r in results} == expected, "TRX exact result set mismatch")
    rows = []
    definitions = {d.attrib['id']: d for d in tree.findall('.//t:UnitTest', NS)}
    require(len(definitions) == count, 'TRX definitions mismatch')
    for result in results:
        require(result.attrib["outcome"] == "Passed", "Nonpassing row")
        definition = definitions[result.attrib['testId']]
        method = definition.find('t:TestMethod', NS)
        dll = (binary_dir / (project_name + '.dll')).as_posix().lower()
        require(definition.attrib['name'] == result.attrib['testName'] and
                definition.attrib['storage'].replace('\\', '/').lower() == dll and
                method.attrib['codeBase'].replace('\\', '/').lower() == dll and
                method.attrib['className'] == result.attrib['testName'].split('(')[0].rsplit('.', 1)[0] and
                method.attrib['name'] == result.attrib['testName'].split('(')[0].rsplit('.', 1)[1], 'TRX compiled owner binding mismatch')
        text = result.findtext("t:Output/t:StdOut", default="", namespaces=NS)
        if case in {'P04FixtureLifetime', 'P04WriteLifetime'}:
            profile = fixture_lifetime_profile if case == 'P04FixtureLifetime' else write_lifetime_profile
            require(provider == 'SqlServer' and (prefix, expected) == profile(), 'Wrong lifetime selection')
            if case == 'P04WriteLifetime': require('WRITE_LIFETIME' in text, 'Missing write-lifetime observation')
            rows.append({'name': result.attrib['testName'], 'outcome': 'Passed',
                         'outputSha256': hashlib.sha256(text.encode()).hexdigest(), 'controls': []})
        elif case == 'P01':
            domain = next(d for d in DOMAINS if f'domain: "{d}"' in result.attrib["testName"])
            controls = validate_output(text.replace('\r\n', '\n'), domain, provider)
            rows.append({"name": result.attrib["testName"], "outcome": "Passed", "domain": domain,
                         "outputSha256": hashlib.sha256(text.encode()).hexdigest(), "controls": controls})
        elif case == 'P02':
            match = re.search(r'\(protocol: (Start|Inbox), schedule: (NoCommit|Committed|Competitor)\)$', result.attrib['testName'])
            require(match is not None, 'P02 wrong display identity')
            try: data = validate_response_output(text, *match.groups(), provider)
            except (KeyError, TypeError, ValueError, IndexError) as error: raise RuntimeError('P02 malformed result') from error
            rows.append({'name': result.attrib['testName'], 'outcome': 'Passed', 'protocol': data['protocol'], 'schedule': data['schedule'],
                         'outputSha256': hashlib.sha256(text.encode()).hexdigest(), 'controls': [], 'evidence': data})
        elif case == 'P03':
            from provider_initialization_validation import validate_initialization_output
            try: data = validate_initialization_output(text, provider, result.attrib['testName'], require)
            except (KeyError, TypeError, ValueError, IndexError) as error: raise RuntimeError('P03 malformed result') from error
            rows.append({'name': result.attrib['testName'], 'outcome': 'Passed', 'schedule': data['schedule'],
                         'outputSha256': hashlib.sha256(text.encode()).hexdigest(), 'controls': [], 'evidence': data})
        else:
            from provider_restart_validation import validate_restart_output
            try: data = validate_restart_output(text, provider, require)
            except (KeyError, TypeError, ValueError, IndexError) as error: raise RuntimeError('P04 malformed result') from error
            rows.append({'name': result.attrib['testName'], 'outcome': 'Passed', 'schedule': data['schedule'],
                         'outputSha256': hashlib.sha256(text.encode()).hexdigest(), 'controls': [], 'evidence': data})
    if case == 'P02':
        inbox = {r['schedule']: r['evidence'] for r in rows if r['protocol'] == 'Inbox'}
        require(inbox['Committed']['parkedVersion'] == inbox['Competitor']['parkedVersion'], 'P02 indistinguishable inbox W differs')
    return counters, rows


def qualify(args):
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    before = source_index()
    (output / "source-inputs.json").write_bytes((json.dumps(before, indent=2) + "\n").encode())
    head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT).decode().strip()
    status = subprocess.check_output(['git', 'status', '--porcelain=v1', '-z', '--untracked-files=all'], cwd=ROOT)
    require(args.prepared or not status, 'Committed qualification requires a clean working tree; use --prepared for development evidence')
    require(not args.expected_head or args.expected_head == head, 'Expected source HEAD mismatch')
    project_name, owner, prefix, expected, helpers = profile(args.case, args.provider)
    project = f"tests/{project_name}/{project_name}.csproj"
    commands = []
    launch([args.dotnet, "build", project, "-c", "Release", "-warnaserror"], "build", output, commands)
    compile_text = launch([args.dotnet, "msbuild", project, "-getItem:Compile", "-p:Configuration=Release"], "compile", output, commands)
    compile_items = json.loads(compile_text)["Items"]["Compile"]
    require(sum(Path(item["FullPath"]).resolve() == (ROOT / owner).resolve() for item in compile_items) == 1,
            "Selected owner is not compiled exactly once")
    shared_project = 'tests/OrcaCore.ProviderCertification/OrcaCore.ProviderCertification.csproj'
    shared_text = launch([args.dotnet, 'msbuild', shared_project, '-getItem:Compile', '-p:Configuration=Release'], 'shared-compile', output, commands)
    shared_items = json.loads(shared_text)['Items']['Compile']
    for helper in helpers:
        require(sum(Path(item['FullPath']).resolve() == (ROOT / 'tests/OrcaCore.ProviderCertification' / helper).resolve() for item in shared_items) == 1,
                'Shared helper is not compiled exactly once: ' + helper)
    binary_dir = ROOT / f'tests/{project_name}/bin/Release/net10.0'
    binaries = [{'path': p.relative_to(ROOT).as_posix(), 'sha256': sha(p)} for p in sorted(binary_dir.glob('*.dll'))]
    require(any(p['path'].endswith('/OrcaCore.ProviderCertification.dll') for p in binaries), 'Compiled shared helper DLL missing')
    listing = launch([args.dotnet, "test", project, "-c", "Release", "--no-build", "--list-tests"], "discovery", output, commands)
    discovered = [line.strip() for line in listing.splitlines() if line.strip().startswith(prefix)]
    require(len(discovered) == len(expected) and set(discovered) == expected, args.case + " exact discovery set mismatch")
    fixture_lifetime = None
    write_lifetime = None
    if args.case == 'P04' and args.provider == 'SqlServer':
        fixture_prefix, fixture_expected = fixture_lifetime_profile()
        fixture_discovered = [line.strip() for line in listing.splitlines() if line.strip().startswith(fixture_prefix)]
        require(len(fixture_discovered) == len(fixture_expected) and set(fixture_discovered) == fixture_expected, 'Fixture-lifetime discovery mismatch')
        fixture_output = output / 'fixture-lifetime'; fixture_output.mkdir()
        launch([args.dotnet, 'test', project, '-c', 'Release', '--no-build', '--filter', 'FullyQualifiedName=' + fixture_prefix,
                '--logger', 'trx;LogFileName=results.trx', '--results-directory', fixture_output], 'fixture-lifetime', output, commands)
        fixture_counts, fixture_rows = validate_results(fixture_output / 'results.trx', args.provider, fixture_prefix,
                                                       fixture_expected, binary_dir, project_name, 'P04FixtureLifetime')
        fixture_lifetime = {'counters': fixture_counts, 'rows': fixture_rows, 'trxSha256': sha(fixture_output / 'results.trx')}
        write_prefix, write_expected = write_lifetime_profile()
        write_discovered = [line.strip() for line in listing.splitlines() if line.strip().startswith(write_prefix)]
        require(len(write_discovered) == len(write_expected) and set(write_discovered) == write_expected, 'Write-lifetime discovery mismatch')
        write_output = output / 'write-lifetime'; write_output.mkdir()
        launch([args.dotnet, 'test', project, '-c', 'Release', '--no-build', '--filter', 'FullyQualifiedName~' + write_prefix,
                '--logger', 'trx;LogFileName=results.trx', '--results-directory', write_output], 'write-lifetime', output, commands)
        write_counts, write_rows = validate_results(write_output / 'results.trx', args.provider, write_prefix,
                                                   write_expected, binary_dir, project_name, 'P04WriteLifetime')
        write_lifetime = {'counters': write_counts, 'rows': write_rows, 'trxSha256': sha(write_output / 'results.trx')}
    launch([args.dotnet, "test", project, "-c", "Release", "--no-build", "--filter", "FullyQualifiedName~" + prefix,
            "--logger", "trx;LogFileName=results.trx", "--results-directory", output], "native", output, commands)
    counters, rows = validate_results(output / "results.trx", args.provider, prefix, expected, binary_dir, project_name, args.case)
    require(before == source_index(), "Source drift during qualification")
    require(status == subprocess.check_output(['git', 'status', '--porcelain=v1', '-z', '--untracked-files=all'], cwd=ROOT), 'Working-state drift')
    require(binaries == [{'path': p.relative_to(ROOT).as_posix(), 'sha256': sha(p)} for p in sorted(binary_dir.glob('*.dll'))], 'Compiled binary drift')
    require(head == subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT).decode().strip(), "HEAD drift")
    receipt = {"case": args.case, "provider": args.provider, "baseRevision": head,
               "sourceKind": 'prepared_working_tree' if args.prepared else 'clean_commit',
               "sourceClean": not bool(status), "sourceRevision": None if args.prepared else head,
               "gitStateSha256": hashlib.sha256(status).hexdigest(), "sourceScope": 'Full tracked and unignored working file bytes, stable before/after',
               "sourceInputsSha256": sha(output / "source-inputs.json"), "owner": owner,
               "sharedCompileOwners": helpers, "binaries": binaries,
               "compiledExactlyOnce": True, "counters": counters, "rows": rows,
               "commands": commands, "trxSha256": sha(output / "results.trx"),
               "claims": "Native definite abort and exact retry in three independent commit domains." if args.case == 'P01' else
                         ("Native commit plus injected response loss at the actual start/inbox API boundary, cold persisted intent reconciliation; no wire COMMIT-ack or generic exactly-once claim." if args.case == 'P02' else
                          ("Native initialization barriers, complete schema conformance and fail-closed real-host readiness with original admitted-work recovery; no concurrent-first-start success guarantee." if args.case == 'P03' else
                           "Actual owned database-process crash on retained volume, native pre-initialization frame equality, live-client attempt fencing and same-key cold public recovery; explicit request-time lease boundaries, not wall-clock expiry or installed hosted failover."))}
    if fixture_lifetime is not None: receipt['fixtureLifetime'] = fixture_lifetime
    if write_lifetime is not None: receipt['writeLifetime'] = write_lifetime
    (output / "qualification.json").write_bytes((json.dumps(receipt, indent=2) + "\n").encode())
    print(json.dumps({"case": args.case, "provider": args.provider, "rows": len(rows), "controls": sum(len(r['controls']) for r in rows), "status": "Passed"}))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--case", choices=["P01", "P02", "P03", "P04"], required=True)
    parser.add_argument("--provider", choices=["PostgreSql", "SqlServer"], required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument('--prepared', action='store_true', help='Attribute uncommitted development evidence to full prepared bytes, never base commit')
    parser.add_argument('--expected-head', help='Require the exact committed source revision')
    qualify(parser.parse_args())
