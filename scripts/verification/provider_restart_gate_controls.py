"""Coherent negative records for the P04 native artifact validator."""
import json
import copy
import datetime as dt

NS = {'t': 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}


def challenge_restart(original, provider, reject):
    sql = provider == 'SqlServer'
    def edit(tree, alter):
        node = tree.find('.//t:UnitTestResult/t:Output/t:StdOut', NS); lines = node.text.splitlines()
        index = next(i for i, line in enumerate(lines) if line.startswith('P04_RESULT='))
        data = json.loads(lines[index].split('=', 1)[1]); alter(data)
        lines[index] = 'P04_RESULT=' + json.dumps(data); node.text = '\n'.join(lines)
    def case(name, alter, expected): reject(name, lambda tree: edit(tree, alter), expected)
    def physical(frame):
        if not sql: return
        documents = [json.loads(row) for row in frame['orcacore_provider_state']]
        for doc in documents:
            payload = json.loads(doc['payload_json']); prefix = 'doc:' + doc['state_key'] + ':'
            for key, old in payload.items():
                values = [json.loads(row) for row in frame[prefix + key]]
                payload[key] = values if isinstance(old, list) else values[0]
            doc['payload_json'] = json.dumps(payload)
        frame['orcacore_provider_state'] = [json.dumps(row) for row in documents]
    case('restart schedule swapped', lambda d: d.update(schedule='WorkerLoss'), 'P04 schedule/client mode mismatch')
    case('outage probe uses undisclosed mode', lambda d: d['diagnosticMode'].update(pooling=True), 'P04 diagnostic login mode mismatch')
    case('same engine called restarted', lambda d: d['afterIdentity'].update(boot=d['originalIdentity']['boot']), 'P04 boot/same-store identity mismatch')
    case('retained marker changed', lambda d: d['afterIdentity'].update(marker=d['wrong']['marker']), 'P04 boot/same-store identity mismatch')
    case('wrong database negative is target', lambda d: d.update(wrong=d['originalIdentity']), 'P04 wrong-database control mismatch')
    case('engine still running at outage', lambda d: d['stopped']['state'].update(Running=True), 'P04 engine crash not observed')
    case('graceful exit called crash137', lambda d: d['stopped']['state'].update(ExitCode=0), 'P04 engine crash not observed')
    case('different recovered image', lambda d: d['inspectedAfter'].update(image='sha256:other'), 'P04 container/image identity mismatch')
    def empty_images(d):
        for field, command in [('inspectedBefore', 0), ('stopped', 3), ('inspectedAfter', 5)]:
            d[field]['image'] = ''; d['commands'][command]['stdout'] = json.dumps(d[field])
    case('empty images coherently called same', empty_images, 'P04 container/image identity mismatch')
    def different_volume(d):
        next(m for m in d['inspectedAfter']['mounts'] if m['Destination'] == ('/var/opt/mssql' if sql else '/var/lib/postgresql/data'))['Name'] = 'p04-other'
    case('new volume called retained', different_volume, 'P04 retained named mount mismatch')
    case('original endpoint changed', lambda d: d.update(port=d['port'] + 1), 'P04 original endpoint changed')
    case('native Docker child not joined', lambda d: d['commands'][0].update(joined=False), 'P04 native Docker commands incomplete')
    case('kill targets another container', lambda d: d['commands'][2].update(arguments=['kill', '--signal=KILL', '0' * 64]), 'P04 wrong engine kill command')
    def restarted_route(d):
        d['routeAfter']['state']['StartedAt'] = d['inspectedAfter']['state']['StartedAt']
        d['commands'][6]['stdout'] = json.dumps(d['routeAfter'])
    case('same-ID forwarder restarted', restarted_route, 'P04 forwarding route lifetime mismatch')
    def wrong_target(d):
        for field, command in [('routeBefore', 1), ('routeDuring', 4), ('routeAfter', 6)]:
            d[field]['command'][-1] = 'tcp-connect:unrelated:5432'; d['commands'][command]['stdout'] = json.dumps(d[field])
    case('forwarder route targets unrelated alias', wrong_target, 'P04 native route target/network mismatch')
    case('inspect comes from another command', lambda d: d['commands'][0].update(stdout='{}'), 'P04 native inspect attribution mismatch')
    def literal_inspect(d):
        for index, field in [(0, 'inspectedBefore'), (1, 'routeBefore'), (3, 'stopped'), (4, 'routeDuring'), (5, 'inspectedAfter'), (6, 'routeAfter')]:
            d['commands'][index]['arguments'][2] = json.dumps(d[field])
    case('native inspect replaced with literal asserted JSON', literal_inspect, 'P04 native inspect attribution mismatch')
    def fixed_binding(d):
        for field, index in [('routeBefore', 1), ('routeDuring', 4), ('routeAfter', 6)]:
            d[field]['bindings']['1433/tcp' if sql else '5432/tcp'][0]['HostPort'] = str(d['port'])
            d['commands'][index]['stdout'] = json.dumps(d[field])
    case('coherent fixed host-port request', fixed_binding, 'P04 route did not request dynamic host allocation')
    case('committed crash frame differs', lambda d: d['after'].update(extra=[]), 'P04 crash-only committed frame changed')
    case('staged transaction never identified', lambda d: d['stage'].update(**{'transaction' if sql else 'xid': 0}), 'P04 native staged writer missing')
    case('original client replaced', lambda d: d['recovered']['clientAfterRecovery'].update(nonce='replacement'), 'P04 original live client/effect witness mismatch')
    case('cold retry started a new instance', lambda d: d['recovered']['publicRecovery'].update(wasExisting=False), 'P04 public persisted recovery mismatch')
    case('public output missing', lambda d: d['recovered']['publicRecovery'].update(output=0), 'P04 public persisted recovery mismatch')
    case('claim B changes ID', lambda d: d['recovered']['claimB'].update(outboxRecordId='00000000-0000-0000-0000-000000000001'), 'P04 selected claim identities mismatch')
    case('old claim attempt absent', lambda d: d['recovered']['claimA'].update(dispatchAttempt=0), 'P04 selected claim identities mismatch')
    case('boolean used as claim ordinal', lambda d: d['recovered']['claimA'].update(dispatchAttempt=True), 'P04 selected claim identities mismatch')
    def expiry(d):
        at = dt.datetime.fromisoformat(d['recovered']['expiryA']); d['recovered']['expiryA'] = (at + dt.timedelta(seconds=1)).isoformat()
    case('expiry inferred incorrectly', expiry, 'P04 exact request-time expiry mismatch')
    case('early claim sent at expiry', lambda d: d['recovered']['earlyRequest'].update(claimedAt=d['recovered']['expiryA']), 'P04 actual request/disposition evidence mismatch')
    case('stale disposition return concealed', lambda d: d['recovered'].update(staleReleaseApplied=True), 'P04 actual request/disposition evidence mismatch')
    def all_frames(d): return [d['before'], d['after']] + [d['recovered'][k] for k in ['early', 'owned', 'afterRelease', 'afterMark', 'terminal']]
    def missing_marker(d):
        for frame in all_frames(d): frame['p04_store_identity'] = []
    case('all native store markers absent', missing_marker, 'P04 retained native marker row missing')
    def missing_component(d):
        for frame in all_frames(d): frame.pop('dag_run_subscriptions')
    case('same native table omitted everywhere', missing_component, 'P04 component set changed')
    def missing_canary_inbox(d):
        for frame in all_frames(d): frame['doc:workflow:inbox' if sql else 'orcacore_inbox'] = []; physical(frame)
    case('canary inbox omitted everywhere', missing_canary_inbox, 'P04 native canary component missing:')
    def missing_canary_timer(d):
        for frame in all_frames(d): frame['doc:workflow:timers' if sql else 'orcacore_timers'] = []; physical(frame)
    case('canary timers omitted everywhere', missing_canary_timer, 'P04 native canary timer missing')
    def candidate_committed(d):
        ident = d['recovered']['candidate']['streamId']['instanceId']
        frames = [d['before'], d['after']] + [d['recovered'][k] for k in ['early', 'owned', 'afterRelease', 'afterMark', 'terminal']]
        for frame in frames:
            if sql:
                frame['doc:workflow:streams'].append(json.dumps({'instanceId': ident, 'events': []})); physical(frame)
            else: frame['orcacore_stream_heads'].append(json.dumps({'instance_id': ident, 'stream_version': 3}))
    case('staged candidate committed', candidate_committed, 'P04 staged candidate committed')
    gov = 'doc:resource-governance:streams' if sql else 'orcacore_resource_governance_streams'
    def changed_authority(frame):
        row = json.loads(frame[gov][0]); row['version'] = 7; frame[gov][0] = json.dumps(row); physical(frame)
    case('empty early claim changes governance', lambda d: changed_authority(d['recovered']['early']), 'P04 early claim changed authority')
    def reclaim_changes_other(d):
        for k in ['owned', 'afterRelease', 'afterMark']: changed_authority(d['recovered'][k])
    case('reclaim changes unrelated authority', reclaim_changes_other, 'P04 reclaim changed unrelated authority')
    def stale_changed(d):
        frame = d['recovered']['afterMark']; key = 'doc:workflow:outbox' if sql else 'orcacore_outbox'; ident = d['recovered']['claimA']['outboxRecordId']
        for i, value in enumerate(frame[key]):
            row = json.loads(value)
            if (row['write']['outboxRecordId'] if sql else row['outbox_record_id']) == ident:
                row['state'] = 1 if sql else 'Dispatched'; frame[key][i] = json.dumps(row)
        physical(frame)
    case('stale A marks current B', stale_changed, 'P04 stale disposition changed live authority')
    if sql:
        # These two distinct messages were measured in five hosted native pairs at 781e98eb.
        measured = {
            'outageErrors': 'A connection was successfully established with the server, but then an error occurred during the pre-login handshake. (provider: TCP Provider, error: 0 - Success)',
            'writerErrors': 'A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 2 - Connection was terminated)',
        }
        def zero(d, role):
            text, inner = ('outageDiagnostic', 'outageInnerExceptionType') if role == 'outageErrors' else ('nativeFailure', 'writerInnerExceptionType')
            d[role] = [{'number': 0, 'class': 20, 'state': 0, 'message': measured[role]}]
            d[text] = 'Microsoft.Data.SqlClient.SqlException (0x80131904): ' + measured[role]
            d[inner] = None
        def swap_roles(d):
            zero(d, 'outageErrors'); zero(d, 'writerErrors')
            d['outageErrors'], d['writerErrors'] = d['writerErrors'], d['outageErrors']
            d['outageDiagnostic'], d['nativeFailure'] = d['nativeFailure'], d['outageDiagnostic']
        case('coherent SQL transport roles swapped', swap_roles, 'P04 SQL native error attribution mismatch')
        def wrong_zero_message(d):
            zero(d, 'writerErrors'); message = 'An unrelated operation failed. (provider: TCP Provider, error: 2 - Connection was terminated)'
            d['writerErrors'][0]['message'] = message; d['nativeFailure'] = 'Microsoft.Data.SqlClient.SqlException (0x80131904): ' + message
        case('unrelated SQL message retains observed TCP tail', wrong_zero_message, 'P04 SQL native error attribution mismatch')
        def zero_field(d, field, value):
            zero(d, 'writerErrors'); d['writerErrors'][0][field] = value
        for name, field, value in [('wrong zero class', 'class', 21), ('wrong zero state', 'state', 1), ('boolean zero class', 'class', True)]:
            case(name, lambda d, f=field, v=value: zero_field(d, f, v), 'P04 SQL native error attribution mismatch')
        def extra_zero(d):
            zero(d, 'writerErrors'); d['writerErrors'].append(copy.deepcopy(d['writerErrors'][0]))
        case('multiple SQL zero errors', extra_zero, 'P04 SQL native error attribution mismatch')
        def zero_inner(d, raw_only=False):
            zero(d, 'writerErrors'); d['nativeFailure'] += '\n ---> System.IO.IOException: unrelated nested failure'
            if not raw_only: d['writerInnerExceptionType'] = 'System.IO.IOException'
        case('SQL zero has a nested exception', zero_inner, 'P04 SQL native error attribution mismatch')
        case('SQL raw inner concealed by null structured value', lambda d: zero_inner(d, True), 'P04 SQL native error attribution mismatch')
        def timeout_zero(d):
            zero(d, 'writerErrors'); d['nativeFailure'] += '\n ---> System.TimeoutException: unrelated timeout'
        case('SQL zero conceals nested timeout', timeout_zero, 'P04 SQL transport/recovery evidence mismatch')
        def decorated_zero(d):
            zero(d, 'writerErrors'); d['nativeFailure'] += '\nError Number:0,State:0,Class:20'
        case('SQL zero has an unobserved error trailer', decorated_zero, 'P04 SQL native error attribution mismatch')
        def missing_inner(d):
            zero(d, 'outageErrors'); d.pop('outageInnerExceptionType')
        case('SQL zero inner status not measured', missing_inner, 'P04 SQL native error attribution mismatch')
        def wrong_header(d):
            zero(d, 'writerErrors'); d['nativeFailure'] = 'System.Exception: unrelated\n' + d['nativeFailure']
        case('SQL exact message occurs below unrelated header', wrong_header, 'P04 SQL transport/recovery evidence mismatch')
        def unknown_zero(d):
            for errors, text in [('outageErrors', 'outageDiagnostic'), ('writerErrors', 'nativeFailure')]:
                first = d[errors][0]; first['number'] = 0
                d[text] = 'Microsoft.Data.SqlClient.SqlException: ' + first['message'] + f"\nError Number:0,State:{first['state']},Class:{first['class']}"
        case('unattributed zero called native transport', unknown_zero, 'P04 SQL native error attribution mismatch')
        case('unrelated SQL constraint failure', lambda d: d.update(nativeFailure='Microsoft.Data.SqlClient.SqlException: Violation of PRIMARY KEY constraint'), 'P04 SQL native error attribution mismatch')
        case('unrelated SQL login diagnostic', lambda d: d.update(outageDiagnostic='Login failed for user'), 'P04 SQL native error attribution mismatch')
        def secondary_transport_forgery(d):
            d['writerErrors'].insert(0, {'number': 2627, 'class': 14, 'state': 1, 'message': 'Violation of PRIMARY KEY constraint.'})
            d['nativeFailure'] = 'Microsoft.Data.SqlClient.SqlException: Violation of PRIMARY KEY constraint.\nError Number:2627,State:1,Class:14'
        case('unattested secondary transport hides constraint failure', secondary_transport_forgery, 'P04 SQL native error attribution mismatch')
        def wrong_revision(d): d['stage'].update(priorRevision=9000, requiredStagedRevision=9001)
        case('staging revision not original native row', wrong_revision, 'P04 SQL staging cut mismatch')
        def empty_doc(d):
            for frame in [d['before'], d['after']] + [d['recovered'][k] for k in ['early', 'owned', 'afterRelease', 'afterMark', 'terminal']]:
                docs = [json.loads(r) for r in frame['orcacore_provider_state']]
                for doc in docs:
                    if doc['state_key'] == 'workflow': doc['payload_json'] = '{}'
                frame['orcacore_provider_state'] = [json.dumps(r) for r in docs]
        case('empty native document retains logical slices', empty_doc, 'P04 native document member set mismatch')
    def skipped(tree): tree.find('.//t:Counters', NS).set('notExecuted', '1')
    if not sql:
        def server_writer(d, key, value):
            message = 'terminating connection due to unexpected postmaster exit'
            server = {'sqlState': '57P01', 'severity': 'FATAL', 'invariantSeverity': 'FATAL', 'messageText': message, 'innerExceptionType': None}
            server[key] = value
            d.update(writerType='Npgsql.PostgresException', writerCause='Npgsql.PostgresException', writerServerDiagnostic=server,
                nativeFailure=f"Npgsql.PostgresException (0x80004005): {server['sqlState']}: {server['messageText']}\n  Exception data:\n    Severity: {server['severity']}\n    SqlState: {server['sqlState']}\n    MessageText: {server['messageText']}")
        for name, key, value in [('wrong postmaster SQLSTATE', 'sqlState', '57P02'), ('wrong postmaster severity', 'severity', 'ERROR'),
                ('wrong invariant severity', 'invariantSeverity', 'ERROR'), ('administrator shutdown substituted', 'messageText', 'terminating connection due to administrator command'),
                ('postmaster typed inner is nonnull', 'innerExceptionType', 'System.IO.IOException')]:
            case(name, lambda d, k=key, v=value: server_writer(d, k, v), 'P04 PG staged writer diagnostic mismatch')
        def raw_server_inner(d):
            server_writer(d, 'sqlState', '57P01'); d['nativeFailure'] += '\n ---> System.IO.IOException: concealed inner'
        case('postmaster raw inner concealed by null structured value', raw_server_inner, 'P04 PG staged writer diagnostic mismatch')
        def raw_server_severity(d):
            server_writer(d, 'sqlState', '57P01'); d['nativeFailure'] = d['nativeFailure'].replace('Severity: FATAL', 'Severity: ERROR')
        case('postmaster raw severity differs from structured value', raw_server_severity, 'P04 PG staged writer diagnostic mismatch')
        def duplicate_server_severity(d):
            server_writer(d, 'sqlState', '57P01'); d['nativeFailure'] += '\n    Severity: ERROR'
        case('postmaster conflicting duplicate raw severity', duplicate_server_severity, 'P04 PG staged writer diagnostic mismatch')
        def raw_server_cancel(d):
            server_writer(d, 'sqlState', '57P01'); d['nativeFailure'] += '\n ---> System.OperationCanceledException: cancelled'
        case('postmaster raw nested cancellation', raw_server_cancel, 'P04 PG native transport evidence mismatch')
        case('wrong actual writer class', lambda d: d.update(writerType='System.Exception'), 'P04 PG staged writer diagnostic mismatch')
    reject('skipped restart row', skipped, 'Empty/skipped/failed/non-completed native selection')
    def wrong_owner(tree): tree.find('.//t:UnitTest/t:TestMethod', NS).set('className', 'Unrelated.Test')
    reject('wrong compiled restart owner', wrong_owner, 'TRX compiled owner binding mismatch')
