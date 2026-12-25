"""Validate P04 native crash identity, complete authority and live attempt fencing."""
import base64
import copy
import datetime as dt
import hashlib
import json
import re
import uuid

INSPECT_FORMAT = '{"id":{{json .Id}},"image":{{json .Image}},"state":{{json .State}},"restartCount":{{json .RestartCount}},"mounts":{{json .Mounts}},"ports":{{json .NetworkSettings.Ports}},"bindings":{{json .HostConfig.PortBindings}},"networks":{{json .NetworkSettings.Networks}},"entrypoint":{{json (index .Config "Entrypoint")}},"command":{{json (index .Config "Cmd")}}}'

PG_COMPONENTS = set('''dag_run_events dag_run_lease_requests dag_run_nodes dag_run_operations dag_run_subscriptions dag_runs
orcacore_active_wait_projections orcacore_checkpoints orcacore_contract_bindings orcacore_events orcacore_history_projections orcacore_inbox
orcacore_inbox_fanout_targets orcacore_inbox_routes orcacore_instance_projections orcacore_outbox orcacore_pending_start_intents
orcacore_resource_audit orcacore_resource_expired_tickets orcacore_resource_governance_records orcacore_resource_governance_streams
orcacore_resource_pools orcacore_resource_tickets orcacore_resource_waiters orcacore_schema_migrations orcacore_start_idempotency
orcacore_subscription_members orcacore_failure_episodes orcacore_recovery_receipts orcacore_recovery_audit
orcacore_stream_heads orcacore_timers orcacore_execution_store orcacore_instance_authority
orcacore_ordinary_budgets orcacore_ordinary_waits p04_store_identity'''.split())
SQL_COMPONENTS = set('''dag_run_events dag_run_lease_requests dag_run_nodes dag_run_operations dag_run_subscriptions dag_runs
doc:resource-governance:streams orcacore_activation orcacore_workflow_records orcacore_subscription_members
orcacore_stream_heads orcacore_stream_events orcacore_acceptance orcacore_worker_turn
orcacore_contract_bindings orcacore_migrations orcacore_provider_state orcacore_execution_store orcacore_instance_authority
orcacore_ordinary_budgets orcacore_ordinary_waits p04_store_identity'''.split())

SQL_ZERO_MESSAGES = {
    'outageErrors': 'A connection was successfully established with the server, but then an error occurred during the pre-login handshake. (provider: TCP Provider, error: 0 - Success)',
    'writerErrors': 'A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 2 - Connection was terminated)',
}
PG_DURABLE_COMMAND = ['-c', 'fsync=on', '-c', 'full_page_writes=on', '-c', 'synchronous_commit=on']


def validate_sql_write_cleanup(value, require):
    require(isinstance(value, dict), 'P04 SQL write cleanup output mismatch')
    require(set(value) == {'tag', 'clientConnectionId', 'primary', 'schemaVersion', 'transactionAttempted', 'connectionAttempted', 'reportingFailure', 'failures'} and
            type(value['schemaVersion']) is int and value['schemaVersion'] == 1 and
            value['transactionAttempted'] is True and value['connectionAttempted'] is True and
            value['reportingFailure'] is None and isinstance(value['failures'], list) and len(value['failures']) <= 1,
            'P04 SQL write cleanup incomplete')
    require(isinstance(value['tag'], str) and re.fullmatch(r'p04-writer-[a-f0-9]{32}', value['tag']) is not None and
            isinstance(value['clientConnectionId'], str) and
            re.fullmatch(r'[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}', value['clientConnectionId']) is not None and
            uuid.UUID(value['clientConnectionId']).int != 0, 'P04 SQL write cleanup writer mismatch')
    primary = value['primary']
    require(isinstance(primary, dict) and set(primary) == {'innerType', 'errors'} and
            (primary['innerType'] is None or isinstance(primary['innerType'], str)) and
            isinstance(primary['errors'], list) and len(primary['errors']) > 0 and
            all(isinstance(e, dict) and set(e) == {'number', 'class', 'state', 'message'} and
                all(type(e[k]) is int for k in ['number', 'class', 'state']) and
                isinstance(e['message'], str) and e['message'] for e in primary['errors']),
            'P04 SQL write cleanup primary malformed')
    for failure in value['failures']:
        require(isinstance(failure, dict) and set(failure) == {'phase', 'type', 'message', 'innerType', 'stack'} and
                failure['phase'] == 'transaction' and failure['innerType'] is None and isinstance(failure['stack'], str),
                'P04 SQL unexpected write cleanup error')
        nre = failure['type'] == 'System.NullReferenceException'
        if nre:
            require(failure['message'] == 'Object reference not set to an instance of an object.' and
                    primary == {'innerType': None, 'errors': [{'number': 0, 'class': 20, 'state': 0,
                        'message': SQL_ZERO_MESSAGES['writerErrors']}]}, 'P04 SQL unexpected write cleanup error')
        else:
            require(failure['type'] == 'System.InvalidOperationException' and
                    failure['message'] == 'Invalid operation. The connection is closed.', 'P04 SQL unexpected write cleanup error')
        expected = [] if nre else ['Microsoft.Data.SqlClient.SqlInternalConnectionTds.ValidateConnectionForExecute(SqlCommand command)']
        expected += ['Microsoft.Data.SqlClient.SqlInternalTransaction.Rollback()',
                     'Microsoft.Data.SqlClient.SqlInternalTransaction.Dispose(Boolean disposing)',
                     'Microsoft.Data.SqlClient.SqlInternalTransaction.Dispose()',
                     'Microsoft.Data.SqlClient.SqlTransaction.Dispose(Boolean disposing)', 'System.Data.Common.DbTransaction.DisposeAsync()']
        frames = re.findall(r'^\s+at ([^\r\n]+)', failure['stack'], re.M)
        require(frames[:len(expected)] == expected and len(frames) > len(expected) and
                frames[len(expected)].startswith('OrcaCore.Providers.SqlServer.Internal.SqlServerWriteLifetime.') and
                '(' in frames[len(expected)], 'P04 SQL unexpected write cleanup stack')
    return value


def validate_sql_write_cleanup_output(text, require):
    lines = [line.split('=', 1)[1] for line in text.splitlines() if line.startswith('P04_SQL_WRITE_CLEANUP=')]
    require(len(lines) == 1, 'P04 SQL write cleanup missing/duplicate receipt')
    return validate_sql_write_cleanup(json.loads(lines[0]), require)


def validate_sql_cleanup_output(text, require, expected_tag=None, expected_stage=None, expected_primary_type=None):
    write = validate_sql_write_cleanup_output(text, require)
    lines = [line.split('=', 1)[1] for line in text.splitlines() if line.startswith('P04_SQL_FINAL_CLEANUP=')]
    require(len(lines) == 1, 'P04 SQL cleanup missing/duplicate receipt')
    value = json.loads(lines[0])
    require(type(value.get('schemaVersion')) is int and value['schemaVersion'] == 1 and
            isinstance(value.get('tag'), str) and value['tag'].startswith('p04-writer-') and
            (expected_tag is None or value['tag'] == expected_tag) and
            (expected_stage is None or value.get('stage') == expected_stage), 'P04 SQL cleanup identity mismatch')
    require(value.get('writerStarted') is True and value.get('writerJoined') is True and
            value.get('writerOutcome') == 'Failed' and value.get('writerErrorType') == 'Microsoft.Data.SqlClient.SqlException' and
            value.get('diagnosticsThroughJoin') is True and value.get('writerCancellationRequested') is False and
            value.get('failures') == [], 'P04 SQL cleanup not complete')
    require('primaryErrorType' in value and value['primaryErrorType'] == expected_primary_type, 'P04 SQL cleanup primary mismatch')
    phases = ['cancel-unproved-writer', 'join-original-writer', 'release-live-controller-lock', 'drop-cut-trigger',
              'native-controller-cleanup'] + ['dispose:' + name for name in ['controller', 'scenario', 'route', 'database', 'network', 'volume']] + [
              'writer-final-observation', 'dispose:writer-diagnostics', 'dispose:writer-cancellation']
    actions = value.get('actions')
    require(isinstance(actions, list) and len(actions) == len(phases) and
            all(set(action) == {'phase', 'succeeded'} and action['phase'] == phase and action['succeeded'] is True
                for action, phase in zip(actions, phases)) and
            not any(line.startswith(('P04_CLEANUP_FAILURE=', 'P04_WRITER_FALLBACK_OBSERVATION=')) for line in text.splitlines()),
            'P04 SQL cleanup not complete')
    resources = value.get('resources')
    names = {'volume', 'network', 'database', 'route', 'scenario', 'controller', 'writer-cancellation', 'writer-diagnostics'}
    require(isinstance(resources, list) and len(resources) == len(names) and
            {r.get('name') for r in resources} == names and
            all(set(r) == {'name', 'attempted', 'succeeded'} and r.get('attempted') is True and r.get('succeeded') is True for r in resources), 'P04 SQL cleanup not complete')
    diagnostics = [line.split('=', 1)[1] for line in text.splitlines() if line.startswith('P04_WRITER_COMMAND_DIAGNOSTICS=')]
    require(len(diagnostics) == 1 and json.loads(diagnostics[0]).get('tag') == value['tag'] and
            json.loads(diagnostics[0]).get('diagnosticOnly') is True, 'P04 SQL cleanup identity mismatch')
    command = json.loads(diagnostics[0])
    errors = [row for row in command.get('observations', []) if row.get('Stage') == 'Error' and
              row.get('sameWriterError') is True and row.get('SameCommand') is True and
              row.get('correlated') is True and isinstance(row.get('native'), dict) and
              row['native'].get('ClientConnectionId') == write['clientConnectionId']]
    require(write['tag'] == value['tag'] and len(errors) == 1, 'P04 SQL write cleanup writer mismatch')
    observed = errors[0]['native'].get('errors')
    require(isinstance(observed, list) and all(isinstance(e, dict) for e in observed) and [dict(number=e.get('Number'), **{'class': e.get('Class')},
                state=e.get('State'), message=e.get('Message')) for e in observed] == write['primary']['errors'],
            'P04 SQL write cleanup primary differs')
    printed = [line.split('=', 1)[1] for line in text.splitlines() if line.startswith('P04_WRITER_ERRORS=')]
    require(printed == [';'.join(f"{e['number']}/{e['class']}/{e['state']}/{e['message']}" for e in write['primary']['errors'])],
            'P04 SQL write cleanup primary differs')
    return value


def validate_restart_output(text, provider, require):
    lines = [l.split('=', 1)[1] for l in text.splitlines() if l.startswith('P04_RESULT=')]
    require(len(lines) == 1, 'P04 missing/duplicate result')
    d = json.loads(lines[0]); sql = provider == 'SqlServer'
    if sql:
        require(validate_sql_write_cleanup(d.get('writeCleanup'), require) == validate_sql_write_cleanup_output(text, require),
                'P04 SQL write cleanup output mismatch')
    require(d['provider'] == provider and d['schedule'] == 'DatabaseCrash' and d['clientMode'] == 'InProcessProviderObject', 'P04 schedule/client mode mismatch')
    before_id, repeat, wrong, after_id = (d[k] for k in ['originalIdentity', 'reconnected', 'wrong', 'afterIdentity'])
    for identity in [before_id, repeat, wrong, after_id]:
        require(identity['provider'] == provider and all(isinstance(identity[k], str) and identity[k] for k in
                ['boot', 'server', 'database', 'databaseId', 'marker', 'version']) and type(identity['session']) is int and identity['session'] > 0, 'P04 incomplete native identity')
        uuid.UUID(identity['marker'])
    stable_fields = ['provider', 'server', 'database', 'databaseId', 'marker', 'version']
    parse_time = lambda value: dt.datetime.fromisoformat(value.replace(' ', 'T', 1).replace('Z', '+00:00'))
    require(all(before_id[k] == repeat[k] == after_id[k] for k in stable_fields) and before_id['boot'] == repeat['boot'] and
            parse_time(after_id['boot']) > parse_time(before_id['boot']), 'P04 boot/same-store identity mismatch')
    require(wrong['database'] != before_id['database'] and wrong['databaseId'] != before_id['databaseId'] and wrong['marker'] != before_id['marker'] and
            wrong['boot'] == before_id['boot'] and wrong['server'] == before_id['server'], 'P04 wrong-database control mismatch')
    inspected = [d[k] for k in ['inspectedBefore', 'stopped', 'inspectedAfter']]
    require(re.fullmatch('[a-f0-9]{64}', inspected[0]['id']) is not None and re.fullmatch('sha256:[a-f0-9]{64}', inspected[0]['image']) is not None and
            all(x['id'] == inspected[0]['id'] and x['image'] == inspected[0]['image'] for x in inspected), 'P04 container/image identity mismatch')
    require(inspected[0]['state']['Running'] is True and inspected[1]['state']['Running'] is False and
            inspected[1]['state']['ExitCode'] == 137 and inspected[2]['state']['Running'] is True, 'P04 engine crash not observed')
    destination, port_key = ('/var/opt/mssql', '1433/tcp') if sql else ('/var/lib/postgresql/data', '5432/tcp')
    mounts = [[m for m in x['mounts'] if m['Destination'] == destination] for x in inspected]
    require(all(len(m) == 1 for m in mounts) and mounts[0] == mounts[1] == mounts[2] and
            mounts[0][0]['Type'] == 'volume' and mounts[0][0]['Name'].startswith('p04-') and mounts[0][0]['Source'], 'P04 retained named mount mismatch')
    route = [d[k] for k in ['routeBefore', 'routeDuring', 'routeAfter']]; endpoint = d['routeEndpoint']
    require(re.fullmatch('[a-f0-9]{64}', route[0]['id']) is not None and route[0]['id'] != inspected[0]['id'] and
            re.fullmatch('sha256:[a-f0-9]{64}', route[0]['image']) is not None and
            all(x['state']['Running'] is True and all(x[k] == route[0][k] for k in ['id', 'image', 'bindings', 'ports', 'restartCount', 'entrypoint', 'command']) and
                x['state']['StartedAt'] == route[0]['state']['StartedAt'] for x in route) and
            type(route[0]['restartCount']) is int and route[0]['restartCount'] == 0 and
            parse_time(route[0]['state']['StartedAt']).year > 1970, 'P04 forwarding route lifetime mismatch')
    require(type(d['port']) is int and 0 < d['port'] < 65536 and endpoint['port'] == d['port'] and endpoint['host'] and
            endpoint['internalPort'] == (1433 if sql else 5432) and
            all(x['ports'][port_key] and all(int(p['HostPort']) == d['port'] for p in x['ports'][port_key]) for x in route), 'P04 original endpoint changed')
    network_name, network_id, alias = endpoint['networkName'], endpoint['networkId'], endpoint['targetAlias']
    require(all(len(x['bindings'][port_key]) == 1 and x['bindings'][port_key][0]['HostPort'] == '' for x in route), 'P04 route did not request dynamic host allocation')
    require(re.fullmatch('[a-f0-9]{64}', network_id) is not None and network_name.startswith('p04-') and alias == 'p04-db' and
            route[0]['entrypoint'] == ['socat'] and route[0]['command'] == ['-d', '-d', f"tcp-listen:{endpoint['internalPort']},fork,reuseaddr", f"tcp-connect:{alias}:{endpoint['internalPort']},connect-timeout=1"] and
            all(x['networks'][network_name]['NetworkID'] == network_id for x in route) and
            all(x['networks'][network_name]['NetworkID'] == network_id and alias in x['networks'][network_name]['Aliases'] for x in [inspected[0], inspected[2]]), 'P04 native route target/network mismatch')
    commands = d['commands']; require(len(commands) == 7 and all(type(c['pid']) is int and c['pid'] > 0 and type(c['exit']) is int and c['exit'] == 0 and c['joined'] is True for c in commands), 'P04 native Docker commands incomplete')
    require(commands[2]['arguments'] == ['kill', '--signal=KILL', inspected[0]['id']] and commands[2]['stdout'].strip() == inspected[0]['id'], 'P04 wrong engine kill command')
    for index, observed in [(0, inspected[0]), (1, route[0]), (3, inspected[1]), (4, route[1]), (5, inspected[2]), (6, route[2])]:
        c = commands[index]
        require(c['arguments'] == ['inspect', '--format', INSPECT_FORMAT, observed['id']] and json.loads(c['stdout']) == observed, 'P04 native inspect attribution mismatch')
    require(d['before'] == d['after'] and len(d['before']) >= 8, 'P04 crash-only committed frame changed')
    stage = d['stage']; require(stage['tag'].startswith('p04-writer-') and type(stage['spid'] if sql else stage['pid']) is int and (stage['spid'] if sql else stage['pid']) > 0 and
            int(stage['transaction'] if sql else stage['xid']) > 0, 'P04 native staged writer missing')
    if sql:
        cleanup = validate_sql_cleanup_output(text, require, stage['tag'], 'complete')
        require(cleanup.get('primaryErrorType') is None, 'P04 SQL cleanup not complete')
        require(d['diagnosticMode'] == {'connectTimeout': 30, 'connectRetryCount': 0, 'pooling': False}, 'P04 diagnostic login mode mismatch')
        intent = stage['intended']
        stage_sql = 'insert [p04].orcacore_stream_events'
        require(stage['holder'] > 0 and stage['holder'] != stage['spid'] and
                stage['expectedVersion'] == intent['expectedVersion'] == 0 and stage['stagedVersion'] == 1 and
                stage['firstEvent'] == intent['events'][0]['eventId'] and 'p04-cut-' in stage['resource'] and
                stage_sql in stage['statement'], 'P04 SQL staging cut mismatch')
        command = d['writerCommandDiagnostics']
        events = json.loads(command['submittedEvents'])
        require(command['tag'] == stage['tag'] and command['instance'] == intent['streamId']['instanceId'] and
                [e['eventType'] for e in events] == ['WorkflowStartedEvent', 'WorkflowWaitRegisteredEvent', 'WorkflowTimerScheduledEvent'] and
                [json.loads(e['payload'])['eventId'] for e in events] == [e['eventId'] for e in intent['events']] and
                all(json.loads(e['payload'])['instanceId'] == command['instance'] for e in events),
                'P04 SQL staged event identity mismatch')
        observations = command['observations']
        require(not command['observerErrors'] and [x['stage'] for x in observations] == ['Before', 'Error'] and
                observations[0]['operationId'] == observations[1]['operationId'] and
                observations[0]['commandIdentity'] == observations[1]['commandIdentity'] and
                all(x['sameCommand'] is True and x['correlated'] is True for x in observations) and
                observations[1]['sameWriterError'] is True and stage_sql in observations[0]['statement'] and
                observations[0]['payloadSha256'] == hashlib.sha256(command['submittedEvents'].encode()).hexdigest(),
                'P04 SQL observed command mismatch')
        require(d['outageType'] == 'Microsoft.Data.SqlClient.SqlException' and d['nativeFailure'].startswith('Microsoft.Data.SqlClient.SqlException') and
                not any(term in d['nativeFailure'] + d['outageDiagnostic'] for term in ['TimeoutException', 'OperationCanceledException', 'TaskCanceledException', 'Timeout Expired']) and d['recoverySamples'][-1] == 'ONLINE', 'P04 SQL transport/recovery evidence mismatch')
        for field, diagnostic, allowed in [('outageErrors', 'outageDiagnostic', {53, 233, 10054, 10061}),
                                            ('writerErrors', 'nativeFailure', {53, 233, 10054, 10061, 596})]:
            errors = d[field]
            require(isinstance(errors, list) and errors and all(type(e['number']) is int and type(e['class']) is int and type(e['state']) is int and
                    e['number'] not in {-2, 51004} and isinstance(e['message'], str) and e['message'] for e in errors), 'P04 SQL native error attribution mismatch')
            raw = d[diagnostic]
            if errors[0]['number'] == 0:
                inner = 'outageInnerExceptionType' if field == 'outageErrors' else 'writerInnerExceptionType'
                require(len(errors) == 1 and (errors[0]['class'], errors[0]['state']) == (20, 0) and errors[0]['message'] == SQL_ZERO_MESSAGES[field] and
                        inner in d and d[inner] is None and raw.splitlines()[0] == 'Microsoft.Data.SqlClient.SqlException (0x80131904): ' + SQL_ZERO_MESSAGES[field] and
                        '--->' not in raw and 'Error Number:' not in raw, 'P04 SQL native error attribution mismatch')
            else:
                require(errors[0]['number'] in allowed and raw.startswith('Microsoft.Data.SqlClient.SqlException') and
                        f"Error Number:{errors[0]['number']},State:{errors[0]['state']},Class:{errors[0]['class']}" in raw and
                        errors[0]['message'] in raw, 'P04 SQL native error attribution mismatch')
    else:
        require(d['diagnosticMode'] == {'ssl': 'Disable', 'gss': 'Disable', 'pooling': False, 'timeout': 30, 'commandTimeout': 30}, 'P04 diagnostic login mode mismatch')
        require(all(x['command'] == PG_DURABLE_COMMAND for x in inspected), 'P04 PG durable configuration not observed')
        for key, identity in [('durabilityBefore', before_id), ('durabilityAfter', after_id)]:
            sample = d.get(key)
            require(isinstance(sample, dict) and type(sample.get('session')) is int and sample['session'] > 0 and
                    sample.get('boot') == identity['boot'] and sample.get('database') == identity['database'] and
                    all(sample.get(setting) == 'on' for setting in ['fsync', 'fullPageWrites', 'synchronousCommit']), 'P04 PG durable configuration not observed')
        proof = stage.get('writerDurability')
        require(isinstance(proof, dict) and proof.get('containerId') == inspected[0]['id'] and isinstance(proof.get('values'), dict) and
                isinstance(proof.get('rawLine'), str), 'P04 PG writer durability attribution mismatch')
        observed = proof['values']
        raw = re.search(r'\[(\d+)\]\s+LOG:\s+P04_WRITER_DURABILITY=(\{.*\})$', proof['rawLine'])
        timers = stage['intended']['timerSchedules']
        require(raw is not None and json.loads(raw[2]) == observed and len(timers) == 1 and
                type(observed.get('pid')) is int and observed['pid'] == stage['pid'] == int(raw[1]) and
                observed.get('tag') == stage['tag'] and observed.get('xid') == stage['xid'] and
                observed.get('instance') == stage['intended']['streamId']['instanceId'] and observed.get('timer') == timers[0]['timerId'],
                'P04 PG writer durability attribution mismatch')
        require(all(observed.get(setting) == 'on' for setting in ['fsync', 'fullPageWrites', 'synchronousCommit']), 'P04 PG durable configuration not observed')
        before_lines = [line.removeprefix('P04_DURABILITY_BEFORE=') for line in text.splitlines() if line.startswith('P04_DURABILITY_BEFORE=')]
        writer_lines = [line.removeprefix('P04_WRITER_DURABILITY_OBSERVED=') for line in text.splitlines() if line.startswith('P04_WRITER_DURABILITY_OBSERVED=')]
        require(len(before_lines) == len(writer_lines) == 1 and json.loads(before_lines[0]) == d['durabilityBefore'] and
                writer_lines[0] == proof['rawLine'], 'P04 PG durability raw observation mismatch')
        require(stage['state'] == 'idle in transaction' and 'update orcacore_instance_authority set payload=' in stage['statement'] and
                d['outageType'] == 'Npgsql.NpgsqlException' and d['outageCause'] in ['System.IO.EndOfStreamException', 'System.IO.IOException', 'System.Net.Sockets.SocketException'] and
                d['outageCause'] in d['outageDiagnostic'] and not any(term in d['nativeFailure'] + d['outageDiagnostic'] for term in
                ['TimeoutException', 'OperationCanceledException', 'TaskCanceledException']), 'P04 PG native transport evidence mismatch')
        server = d['writerServerDiagnostic']; raw = d['nativeFailure']
        if d['writerType'] == 'Npgsql.PostgresException':
            message = 'terminating connection due to unexpected postmaster exit'
            require('--->' not in raw and d['writerCause'] == 'Npgsql.PostgresException' and server == {'sqlState': '57P01', 'severity': 'FATAL', 'invariantSeverity': 'FATAL', 'messageText': message, 'innerExceptionType': None} and
                    re.match(r'^Npgsql\.PostgresException \(0x[0-9a-fA-F]+\): 57P01: ' + message + r'(?:\r?\n|$)', raw) is not None and
                    all(re.findall(r'(?m)^[ \t]*' + re.escape(key) + r': ([^\r\n]*)\r?$', raw) == [value] for key, value in
                        [('Severity', 'FATAL'), ('SqlState', '57P01'), ('MessageText', message)]), 'P04 PG staged writer diagnostic mismatch')
        else:
            require(d['writerType'] == 'Npgsql.NpgsqlException' and server is None and
                    d['writerCause'] in ['System.IO.EndOfStreamException', 'System.IO.IOException', 'System.Net.Sockets.SocketException'] and
                    raw.startswith('Npgsql.NpgsqlException') and d['writerCause'] in raw, 'P04 PG staged writer diagnostic mismatch')
    rec = d['recovered']; a, b = rec['claimA'], rec['claimB']
    seed, canary, candidate = rec['seed'], rec['canary'], rec['candidate']
    instance, canary_id, candidate_id = (x['streamId']['instanceId'] for x in [seed, canary, candidate])
    require(len({instance, canary_id, candidate_id}) == 3 and stage['intended'] == candidate, 'P04 intended stream identities mismatch')
    selected = [w for w in seed['outboxRecords'] if w['kind'] == 'continue']
    require(len(selected) == 1 and type(a['dispatchAttempt']) is int and type(b['dispatchAttempt']) is int and
            a['outboxRecordId'] == b['outboxRecordId'] == selected[0]['outboxRecordId'] and
            a['payload'] == b['payload'] == selected[0]['payload'] and a['kind'] == b['kind'] == 'continue' and a['dispatchAttempt'] == 1 and
            b['dispatchAttempt'] == 2 and selected[0]['dispatchAttempt'] == 0 and json.loads(base64.b64decode(a['payload']))['instanceId'] == instance and
            json.loads(base64.b64decode(a['payload']))['notBefore'] is None, 'P04 selected claim identities mismatch')
    require(seed['expectedVersion'] == 0 and seed['checkpoint'] is None and len(seed['events']) == 1 and canary['checkpoint']['streamVersion'] == 3 and
            canary['checkpoint']['payload'] == base64.b64encode(b'{"balance":11}').decode(), 'P04 nonvacuous seed/canary mismatch')
    to_time = lambda text: dt.datetime.fromisoformat(text.replace('Z', '+00:00'))
    t0, expiry = to_time(rec['t0']), to_time(rec['expiryA'])
    require(t0.microsecond == 0 and expiry == t0 + dt.timedelta(minutes=10), 'P04 exact request-time expiry mismatch')
    early_request, reclaim_request = rec['earlyRequest'], rec['reclaimRequest']
    require(all(type(request['maxCount']) is int and request['maxCount'] == 1 and request['leaseDuration'] == '00:10:00' and
                request['recipientHostId'] is None and request['kindSelector'] == {'include': ['continue'], 'exclude': None}
                for request in [early_request, reclaim_request]) and to_time(early_request['claimedAt']) == expiry - dt.timedelta(seconds=1) and
                to_time(reclaim_request['claimedAt']) == expiry and rec['earlyResult'] == [] and rec['reclaimed'] == [b] and
                rec['staleReleaseApplied'] is False and rec['staleMarkApplied'] is False and rec['currentMarkApplied'] is True and
                rec['terminalOldReleaseApplied'] is False, 'P04 actual request/disposition evidence mismatch')
    witnesses = [d['clientBefore'], d['clientDuring'], rec['clientBeforeRecovery'], rec['clientAfterRecovery']]
    require(type(rec['clientPid']) is int and rec['clientPid'] > 0 and all(type(x['pid']) is int and x['pid'] == rec['clientPid'] and x['nonce'] == rec['clientNonce'] and
            x['hasExited'] is False and to_time(x['born']) == to_time(rec['clientBorn']) for x in witnesses) and
            [x['effects'] for x in witnesses] == [0, 0, 0, 1], 'P04 original live client/effect witness mismatch')
    require(rec['publicRecovery']['wasExisting'] is True and rec['publicRecovery']['instance'] == instance and rec['publicRecovery']['output'] == 42 and
            rec['effects'] == 1 and rec['finalFacts'] == rec['publicRecovery']['facts'] == ['WorkflowStartedEvent', 'WorkflowCompletedEvent', 'WorkflowTerminalEvent'], 'P04 public persisted recovery mismatch')
    frames = [d['before'], d['after'], rec['early'], rec['owned'], rec['afterRelease'], rec['afterMark'], rec['terminal']]
    require(all(set(f) == (SQL_COMPONENTS if sql else PG_COMPONENTS) for f in frames), 'P04 component set changed')
    def rows(frame, key): return [json.loads(r) for r in frame[key]]
    canonical = lambda value: json.dumps(value, sort_keys=True, separators=(',', ':'))
    def keyed(frame, family):
        return [json.loads(r['payload_json']) for r in rows(frame, 'orcacore_workflow_records') if r['family'] == family]
    def turn_watermark(frame):
        value = rows(frame, 'orcacore_worker_turn')
        require(len(value) == 1 and type(value[0]['high_water']) is int and value[0]['high_water'] > 0, 'P04 invalid sequence watermark')
        return value[0]['high_water']
    for frame in frames:
        if sql:
            empty = not frame['orcacore_subscription_members'] and not any(
                r['family'] in ('subscription', 'episode', 'receipt', 'audit') for r in rows(frame, 'orcacore_workflow_records'))
        else:
            empty = not any(frame[k] for k in ('orcacore_subscription_members', 'orcacore_failure_episodes',
                                               'orcacore_recovery_receipts', 'orcacore_recovery_audit'))
        require(empty, 'P04 unexpected subscription or recovery record')
        markers = rows(frame, 'p04_store_identity')
        require(len(markers) == 1 and uuid.UUID(markers[0]['marker']) == uuid.UUID(before_id['marker']), 'P04 retained native marker row missing')
        if sql:
            from provider_initialization_validation import validate_sql_activation, utf16_digest, DIGESTS
            stores, journal = rows(frame, 'orcacore_execution_store'), rows(frame, 'orcacore_migrations')
            require(len(stores) == len(journal) == 1 and stores[0]['protocol'] == 2 and stores[0]['singleton'] is True and
                    journal[0]['migration_id'] == '001_initial' and journal[0]['content_digest'] == DIGESTS['SqlServer'],
                    'P04 store or migration journal mismatch')
            validate_sql_activation(rows(frame, 'orcacore_activation'), stores[0], require, 'P04')
            records = rows(frame, 'orcacore_workflow_records')
            require(len({(r['family'], r['key_text']) for r in records}) == len(records) and
                    all(utf16_digest(r['key_text']) == base64.b64decode(r['key_digest']) for r in records),
                    'P04 native record key mismatch')
            docs = rows(frame, 'orcacore_provider_state')
            require(len(docs) == 1 and docs[0]['state_key'] == 'resource-governance' and docs[0]['payload_format'] == 2,
                    'P04 native document ownership/format mismatch')
            for doc in docs:
                payload = json.loads(doc['payload_json']); prefix = 'doc:' + doc['state_key'] + ':'
                require(isinstance(payload, dict) and set(payload) == {k[len(prefix):] for k in frame if k.startswith(prefix)}, 'P04 native document member set mismatch')
                for key, value in payload.items():
                    require(sorted(map(canonical, rows(frame, prefix + key))) == sorted(map(canonical, value if isinstance(value, list) else [value])), 'P04 native document/slice mismatch')
        require(not any(candidate_id.lower() in row.lower() for values in frame.values() for row in values), 'P04 staged candidate committed')
    require(d['before'] == rec['early'], 'P04 early claim changed authority')
    require(rec['owned'] == rec['afterRelease'] == rec['afterMark'], 'P04 stale disposition changed live authority')
    outbox_key = 'orcacore_workflow_records' if sql else 'orcacore_outbox'
    def is_selected(r):
        return (r['family'] == 'outbox' and r['record_id'] == a['outboxRecordId']) if sql else r['outbox_record_id'] == a['outboxRecordId']
    def outbox(frame):
        selected_rows = [r for r in rows(frame, outbox_key) if is_selected(r)]
        require(len(selected_rows) == 1, 'P04 original outbox missing/duplicate')
        return selected_rows[0]
    def claim(frame, attempt, terminal=False):
        native = outbox(frame)
        row = json.loads(native['payload_json']) if sql else native
        write = row['write'] if sql else row
        if sql:
            require(native['record_id'] == native['key_text'] == write['outboxRecordId'] and
                    native['instance_id'] == native['worker_instance'] == write['workerInstanceId'] == instance and
                    native['lane'] == write['kind'] and base64.b64decode(native['lane_digest']) == utf16_digest(native['lane']) and
                    native['generation'] == write['generation'] and native['state'] == row['state'] and
                    native['attempt'] == attempt and native['worker_turn'] == row['workerTurn'] <= turn_watermark(frame) and
                    native['claimed_until'] == row['claimedUntil'], 'P04 typed claim metadata mismatch')
        require(row['state'] == (1 if terminal else 2) if sql else row['state'] == ('Dispatched' if terminal else 'Claimed'), 'P04 claim state mismatch')
        require(write['dispatchAttempt' if sql else 'dispatch_attempt'] == attempt and write['payload'] == a['payload'] and
                write['kind'] == 'continue' and row['instanceId' if sql else 'instance_id'] == instance, 'P04 claim payload/attempt mismatch')
        deadline = row['claimedUntil' if sql else 'claimed_until']
        require(deadline is None if terminal else to_time(deadline) == t0 + dt.timedelta(minutes=10 * attempt), 'P04 persisted claim deadline mismatch')
        return row
    original_row = claim(d['before'], 1); claim(rec['early'], 1)
    b_row = claim(rec['owned'], 2); claim(rec['afterRelease'], 2); claim(rec['afterMark'], 2); claim(rec['terminal'], 2, True)
    def without_selected(frame):
        value = frame.copy()
        value[outbox_key] = [r for r in value[outbox_key] if not is_selected(json.loads(r))]
        if sql: value.pop('orcacore_worker_turn')
        return value
    if sql:
        first, second = d['before'], rec['owned']
        require(turn_watermark(first) + 1 == turn_watermark(second) == b_row['workerTurn'] and
                turn_watermark(rec['terminal']) >= turn_watermark(second), 'P04 reclaim sequence mismatch')
        old, new = outbox(first), outbox(second)
        require(old.pop('revision') + 1 == new.pop('revision'), 'P04 reclaim revision mismatch')
        for native in [old, new]:
            for key in ('attempt', 'claimed_until', 'worker_turn', 'payload_json'): native.pop(key)
        require(old == new, 'P04 reclaim changed selected metadata')
    require(without_selected(d['before']) == without_selected(rec['owned']), 'P04 reclaim changed unrelated authority')
    left, right = copy.deepcopy(original_row), copy.deepcopy(b_row)
    turn = 'workerTurn' if sql else 'worker_turn'
    require(type(left[turn]) is int and type(right[turn]) is int and 0 < left[turn] < right[turn], 'P04 retry turn did not advance')
    for row in [left, right]:
        row.pop(turn)
        row.pop('claimedUntil' if sql else 'claimed_until')
        (row['write'] if sql else row).pop('dispatchAttempt' if sql else 'dispatch_attempt')
    require(left == right, 'P04 reclaim changed selected intent')
    for key in d['before']:
        if 'resource-governance:' in key or 'resource_governance_' in key or key in (
                'p04_store_identity', 'orcacore_activation', 'orcacore_execution_store', 'orcacore_migrations',
                'orcacore_provider_state', 'orcacore_acceptance'):
            require(d['before'][key] == rec['terminal'][key], 'P04 governance/marker changed during recovery')
        else:
            require([r for r in d['before'][key] if canary_id in r] == [r for r in rec['terminal'][key] if canary_id in r], 'P04 canary changed during recovery')
    # Bind actual native START and terminal records to original submitted identity and input.
    binding = seed['startIdempotencyOperations'][0]
    require(binding['instanceId'] == instance and binding['inputFingerprint'] == hashlib.sha256(b'41').hexdigest().upper(), 'P04 original start binding mismatch')
    from provider_initialization_validation import validate_workflow_catalog
    catalog = rows(d['before'], 'orcacore_contract_bindings')
    validate_workflow_catalog(catalog, binding, require, 'P04')
    require(all(rows(frame, 'orcacore_contract_bindings') == catalog for frame in frames),
            'P04 original registered definition changed during restart')
    def selected_work(frame, ident):
        if sql:
            facts = sorted([r for r in rows(frame, 'orcacore_stream_events') if r['instance_id'] == ident], key=lambda r: r['stream_version'])
            heads = [r for r in rows(frame, 'orcacore_stream_heads') if r['instance_id'] == ident]
            require(len(heads) == 1 and heads[0]['stream_version'] == len(facts) and
                    [r['stream_version'] for r in facts] == list(range(1, len(facts) + 1)), 'P04 native workflow W mismatch')
            checkpoints = [r for r in keyed(frame, 'checkpoint') if r['instanceId'] == ident]
            starts = [r for r in keyed(frame, 'start') if r['instanceId'] == ident]
            return [r['event_type'] for r in facts], [json.loads(r['payload']) for r in facts], checkpoints, starts
        facts = sorted([r for r in rows(frame, 'orcacore_events') if r['stream_id'] == ident], key=lambda r: r['version'])
        heads = [r for r in rows(frame, 'orcacore_stream_heads') if r['instance_id'] == ident]
        require(len(heads) == 1 and heads[0]['stream_version'] == len(facts) and [r['version'] for r in facts] == list(range(1, len(facts) + 1)), 'P04 native workflow W mismatch')
        checkpoints = [r for r in rows(frame, 'orcacore_checkpoints') if r['instance_id'] == ident]
        starts = [r for r in rows(frame, 'orcacore_start_idempotency') if r['instance_id'] == ident]
        return [r['event_type'] for r in facts], [json.loads(r['payload']) for r in facts], checkpoints, starts
    for frame, complete in [(d['before'], False), (rec['terminal'], True)]:
        types, facts, checkpoints, starts = selected_work(frame, instance)
        expected_types = ['WorkflowStartedEvent', 'WorkflowCompletedEvent', 'WorkflowTerminalEvent'] if complete else ['WorkflowStartedEvent']
        require(types == expected_types and len(starts) == 1, 'P04 native start/terminal facts missing')
        origin = facts[0]
        require(origin['eventId'] == seed['events'][0]['eventId'] and origin['instanceId'] == instance and origin['inputPayload'] == base64.b64encode(b'41').decode() and
                all(origin[k] == binding[k] for k in ['idempotencyKey', 'definitionId', 'definitionVersion', 'definitionFingerprint',
                                                           'inputFingerprint', 'inputSchemaDigest', 'contractDigest']), 'P04 native original intent mismatch')
        fields = {'idempotencyKey': 'idempotency_key', 'instanceId': 'instance_id', 'definitionId': 'definition_id', 'definitionVersion': 'definition_version',
                  'definitionFingerprint': 'definition_fingerprint', 'inputFingerprint': 'input_fingerprint',
                  'inputSchemaDigest': 'input_schema_digest', 'contractDigest': 'contract_digest'}
        require(starts[0] == (binding if sql else {native: binding[k] for k, native in fields.items()}), 'P04 native key owner mismatch')
        if not complete: require(not checkpoints, 'P04 unexpected START checkpoint')
        else:
            require(len(checkpoints) == 1 and checkpoints[0]['streamVersion' if sql else 'stream_version'] == 3 and checkpoints[0]['status'] == (4 if sql else 'Completed'), 'P04 native terminal checkpoint missing')
            envelope = json.loads(base64.b64decode(checkpoints[0]['payload']))
            plan = envelope['planBinding']
            require(plan['planFingerprint'] == binding['definitionFingerprint'] and
                    all(plan[k] == binding[k] for k in ('definitionId', 'definitionVersion', 'contractDigest')),
                    'P04 native terminal plan mismatch')
            require(envelope['instanceId'] == instance and base64.b64decode(envelope['output']['payload']) == b'42',
                    'P04 native terminal output mismatch')
    types, facts, cp, starts = selected_work(d['before'], canary_id)
    require(types == ['WorkflowStartedEvent', 'WorkflowWaitRegisteredEvent', 'WorkflowTimerScheduledEvent'] and
            [f['eventId'] for f in facts] == [f['eventId'] for f in canary['events']] and len(cp) == len(starts) == 1 and
            cp[0]['streamVersion' if sql else 'stream_version'] == 3 and cp[0]['payload'] == canary['checkpoint']['payload'], 'P04 native canary fixture missing')
    expected_binding = canary['startIdempotencyOperations'][0]
    require(starts == [expected_binding if sql else {native: expected_binding[k] for k, native in fields.items()}], 'P04 native canary key mismatch')
    def exactly(frame, key, field, value):
        found = [r for r in (keyed(frame, key) if sql else rows(frame, key)) if r[field] == value]
        require(len(found) == 1, 'P04 native canary component missing: ' + key); return found[0]
    inbox = canary['inboxOperations'][0]; envelope = inbox['envelope']; timer = canary['timerSchedules'][0]; outbound = canary['outboxRecords'][0]
    for frame in frames:
        actual_inbox = exactly(frame, 'inbox' if sql else 'orcacore_inbox', 'eventId' if sql else 'event_id', inbox['eventId'])
        actual_timer = [r for r in keyed(frame, 'timer') if r['request']['timerId'] == timer['timerId']] if sql else [r for r in rows(frame, 'orcacore_timers') if r['timer_id'] == timer['timerId']]
        require(len(actual_timer) == 1, 'P04 native canary timer missing')
        actual_outbox = [r for r in (keyed(frame, 'outbox') if sql else rows(frame, outbox_key)) if (r['write']['outboxRecordId'] if sql else r['outbox_record_id']) == outbound['outboxRecordId']]
        require(len(actual_outbox) == 1, 'P04 native canary outbox missing')
        if sql:
            require(actual_inbox['state'] == 0 and actual_inbox['instanceId'] == canary_id and actual_inbox['envelopeFingerprint'] == inbox['envelopeFingerprint'] and
                    actual_inbox['envelope'] == envelope, 'P04 native canary inbox mismatch')
            require(actual_timer[0]['request'] == timer and actual_timer[0]['claimedUntil'] is None, 'P04 native canary timer mismatch')
            require(actual_outbox[0]['write'] == outbound and actual_outbox[0]['instanceId'] == canary_id and actual_outbox[0]['state'] == 0 and actual_outbox[0]['claimedUntil'] is None, 'P04 native canary outbox mismatch')
            projection = exactly(frame, 'projection', 'instanceId', canary_id)
            summary = exactly(frame, 'summary', 'instanceId', canary_id)
            require(projection == canary['projectionOperations'][0] and summary == canary['projectionOperations'][0]['instanceSnapshot'], 'P04 native canary projection mismatch')
        else:
            require(actual_inbox['state'] == 'Received' and actual_inbox['instance_id'] == canary_id and actual_inbox['envelope_fingerprint'] == inbox['envelopeFingerprint'] and
                    actual_inbox['payload'] == envelope['payload'] and actual_inbox['event_name'] == envelope['eventName'] and actual_inbox['correlation_id'] == envelope['correlationId'], 'P04 native canary inbox mismatch')
            tr = actual_timer[0]
            require(tr['instance_id'] == canary_id and tr['command_id'] == timer['commandId'] and to_time(tr['fire_at']) == to_time(timer['fireAt']) and
                    tr['wakeup_name'] == timer['wakeupName'] and tr['claimed'] is False and tr['claimed_until'] is None, 'P04 native canary timer mismatch')
            actual_write = actual_outbox[0]
            require(actual_write['kind'] == outbound['kind'] and actual_write['payload'] == outbound['payload'] and actual_write['dispatch_attempt'] == 0 and
                    actual_write['state'] == 'Pending' and actual_write['instance_id'] == canary_id and actual_write['claimed_until'] is None, 'P04 native canary outbox mismatch')
            projection = exactly(frame, 'orcacore_instance_projections', 'instance_id', canary_id)
            wait = exactly(frame, 'orcacore_active_wait_projections', 'instance_id', canary_id)
            require(projection['stream_version'] == 3 and projection['status'] == 'Waiting' and projection['definition_id'] == canary['checkpoint']['definitionId'] and
                    wait['wait_id'] == canary['projectionOperations'][0]['instanceSnapshot']['activeWaits'][0]['waitId'], 'P04 native canary projection mismatch')
    gov_key = 'doc:resource-governance:streams' if sql else 'orcacore_resource_governance_streams'
    streams = rows(d['before'], gov_key); require(len(streams) == 1 and streams[0]['partitionId' if sql else 'partition_id'] == 'p04-retained' and streams[0]['version'] == 1, 'P04 governance fixture missing')
    records = streams[0]['records'] if sql else rows(d['before'], 'orcacore_resource_governance_records')
    content = b'P04 retained provider governance journal'
    require(len(records) == 1 and records[0]['sequence'] == 1 and base64.b64decode(records[0]['payload']) == content and
            records[0]['checksum'] == hashlib.sha256(content).hexdigest(), 'P04 governance record mismatch')
    if sql:
        require(d['writeCleanup']['primary']['errors'] == d['writerErrors'] and
                d['writeCleanup']['primary']['innerType'] == d['writerInnerExceptionType'], 'P04 SQL write cleanup primary differs')
    return d
