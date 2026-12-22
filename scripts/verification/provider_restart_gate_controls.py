"""Coherent negative records for the P04 native artifact validator."""
import base64
import json
import copy
import datetime as dt

NS = {'t': 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}


def challenge_sql_secondary_classifier(text, trx_sha256, require):
    """Constructed classifier vectors only; never additional native execution credit."""
    from provider_restart_validation import validate_sql_write_cleanup_output, validate_sql_write_cleanup, SQL_ZERO_MESSAGES
    observed = validate_sql_write_cleanup_output(text, require)
    base = copy.deepcopy(observed)
    base['primary'] = {'innerType': None, 'errors': [dict(number=0, **{'class': 20}, state=0,
                                                       message=SQL_ZERO_MESSAGES['writerErrors'])]}
    base['failures'] = []
    frames = ['Microsoft.Data.SqlClient.SqlInternalTransaction.Rollback()',
              'Microsoft.Data.SqlClient.SqlInternalTransaction.Dispose(Boolean disposing)',
              'Microsoft.Data.SqlClient.SqlInternalTransaction.Dispose()',
              'Microsoft.Data.SqlClient.SqlTransaction.Dispose(Boolean disposing)', 'System.Data.Common.DbTransaction.DisposeAsync()']
    modeled = 'OrcaCore.Providers.SqlServer.Internal.SqlServerWriteLifetime.ModeledArtifactOnly() in constructed.cs:line 1'

    def secondary(nre):
        prefix = [] if nre else ['Microsoft.Data.SqlClient.SqlInternalConnectionTds.ValidateConnectionForExecute(SqlCommand command)']
        return dict(phase='transaction', type='System.NullReferenceException' if nre else 'System.InvalidOperationException',
                    message='Object reference not set to an instance of an object.' if nre else 'Invalid operation. The connection is closed.',
                    innerType=None, stack='\n'.join('   at ' + frame for frame in prefix + frames + [modeled]))

    records = []
    for kind in ['clean', 'invalid-operation', 'rollback-nre']:
        value = copy.deepcopy(base)
        if kind != 'clean': value['failures'] = [secondary(kind == 'rollback-nre')]
        validate_sql_write_cleanup(value, require)
        records.append({'name': kind, 'outcome': 'Passed', 'metadata': value})
    rollback = copy.deepcopy(base); rollback['failures'] = [secondary(True)]
    negatives = [
        ('arbitrary-first-frame', lambda d: d['failures'][0].update(stack='   at Arbitrary.Throw()\n' + d['failures'][0]['stack']), 'P04 SQL unexpected write cleanup stack'),
        ('mixed-native-prefix', lambda d: d['failures'][0].update(stack='   at Microsoft.Data.SqlClient.SqlInternalConnectionTds.ValidateConnectionForExecute(SqlCommand command)\n' + d['failures'][0]['stack']), 'P04 SQL unexpected write cleanup stack'),
        ('barewords', lambda d: d['failures'][0].update(stack=' '.join(frames)), 'P04 SQL unexpected write cleanup stack'),
        ('lookalike', lambda d: d['failures'][0].update(stack=d['failures'][0]['stack'].replace('Microsoft.Data.SqlClient.', 'Lookalike.Microsoft.Data.SqlClient.')), 'P04 SQL unexpected write cleanup stack'),
        ('missing-bool-dispose', lambda d: d['failures'][0].update(stack=d['failures'][0]['stack'].replace('   at ' + frames[1] + '\n', '')), 'P04 SQL unexpected write cleanup stack'),
        ('wrong-primary-number', lambda d: d['primary']['errors'][0].update(number=10054), 'P04 SQL unexpected write cleanup error'),
        ('boolean-primary-class', lambda d: d['primary']['errors'][0].update(**{'class': True}), 'P04 SQL write cleanup primary malformed'),
        ('primary-inner', lambda d: d['primary'].update(innerType='System.IO.IOException'), 'P04 SQL unexpected write cleanup error'),
        ('inner-secondary', lambda d: d['failures'][0].update(innerType='System.IO.IOException'), 'P04 SQL unexpected write cleanup error'),
        ('connection-secondary', lambda d: d['failures'][0].update(phase='connection'), 'P04 SQL unexpected write cleanup error'),
        ('unknown-secondary', lambda d: d['failures'][0].update(type='System.Exception'), 'P04 SQL unexpected write cleanup error'),
        ('wrong-helper-type', lambda d: d['failures'][0].update(stack=d['failures'][0]['stack'].replace('OrcaCore.Providers.SqlServer.Internal.SqlServerWriteLifetime.', 'Lookalike.SqlServerWriteLifetime.')), 'P04 SQL unexpected write cleanup stack'),
    ]
    for name, alter, named in negatives:
        candidate = copy.deepcopy(rollback); alter(candidate)
        try: validate_sql_write_cleanup(candidate, require)
        except RuntimeError as error: require(named in str(error), 'Wrong constructed classifier rejection: ' + name)
        else: raise RuntimeError('Unkilled constructed classifier control: ' + name)
        validate_sql_write_cleanup(rollback, require)
        records.append({'name': name, 'outcome': 'ExpectedRed', 'namedFailure': named, 'restoredRollbackNrePositive': True})
    return {'kind': 'Constructed metadata classifier fixtures', 'nativeQualificationCredit': False,
            'currentNativeArtifact': {'trxSha256': trx_sha256, 'tag': observed['tag'], 'clientConnectionId': observed['clientConnectionId']},
            'historicalLinuxBasis': {'revision': 'cf6de5a436f0ecf72c25ddd6ea37de60bd456022',
                'run': 48921533374, 'trxSha256': 'b619feebb2f0a16613a29a00ffedb092d0b1235a9495cb71ce5aa5abfde37d1a',
                'scope': 'Measured Linux primary and driver frame prefix; helper frame explicitly modeled.'},
            'modeledHelperFrame': modeled, 'records': records}


def challenge_restart(original, provider, reject):
    sql = provider == 'SqlServer'
    def edit(tree, alter):
        node = tree.find('.//t:UnitTestResult/t:Output/t:StdOut', NS); lines = node.text.splitlines()
        index = next(i for i, line in enumerate(lines) if line.startswith('P04_RESULT='))
        data = json.loads(lines[index].split('=', 1)[1]); alter(data)
        lines[index] = 'P04_RESULT=' + json.dumps(data); node.text = '\n'.join(lines)
    def case(name, alter, expected): reject(name, lambda tree: edit(tree, alter), expected)
    def replace_registered_definition(data):
        catalog = data['recovered']['terminal']['orcacore_contract_bindings']
        row = json.loads(catalog[0])
        record = json.loads(row['canonical'])
        record['plan'] = '0' * 64
        row['canonical'] = json.dumps(record)
        catalog[0] = json.dumps(row)
    case('terminal registered definition drift', replace_registered_definition,
         'P04 original registered definition changed during restart')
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
    def change_contract(data, field):
        frame = data['recovered']['terminal']
        instance = data['recovered']['publicRecovery']['instance']
        if field == 'checkpoint':
            records = frame['orcacore_workflow_records' if sql else 'orcacore_checkpoints']
        else:
            records = frame['orcacore_stream_events' if sql else 'orcacore_events']
        for index, raw in enumerate(records):
            record = json.loads(raw)
            if field == 'checkpoint':
                if record['instance_id'] != instance or (sql and record['family'] != 'checkpoint'): continue
                check = json.loads(record['payload_json']) if sql else record
                envelope = json.loads(base64.b64decode(check['payload']))
                envelope['planBinding']['contractDigest'] = '0' * 64
                check['payload'] = base64.b64encode(json.dumps(envelope).encode()).decode()
                if sql: record['payload_json'] = json.dumps(check)
            else:
                if record['instance_id' if sql else 'stream_id'] != instance or record['stream_version' if sql else 'version'] != 1: continue
                origin = json.loads(record['payload'])
                origin[field] = '0' * 64
                record['payload'] = json.dumps(origin)
            records[index] = json.dumps(record)
            return
        raise RuntimeError('Missing original restart workload')
    for field in ('inputSchemaDigest', 'contractDigest'):
        case('terminal START changed ' + field, lambda d, key=field: change_contract(d, key), 'P04 native original intent mismatch')
    case('terminal checkpoint contract changed', lambda d: change_contract(d, 'checkpoint'), 'P04 native terminal plan mismatch')
    def extra_record(data, subscription):
        frame = data['recovered']['terminal']
        if sql and not subscription:
            frame['orcacore_workflow_records'].append(json.dumps({'family': 'episode'}))
        else:
            frame['orcacore_subscription_members' if subscription else 'orcacore_failure_episodes'].append('{}')
    for subscription in (True, False):
        case('extra terminal ' + ('subscription' if subscription else 'failure episode'),
             lambda d, sub=subscription: extra_record(d, sub), 'P04 unexpected subscription or recovery record')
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
    def omit_canary_record(d, family, table):
        for frame in all_frames(d):
            if sql:
                records = frame['orcacore_workflow_records']
                records[:] = [raw for raw in records if json.loads(raw)['family'] != family]
            else:
                frame[table] = []
    case('canary inbox omitted everywhere', lambda d: omit_canary_record(d, 'inbox', 'orcacore_inbox'), 'P04 native canary component missing:')
    case('canary timers omitted everywhere', lambda d: omit_canary_record(d, 'timer', 'orcacore_timers'), 'P04 native canary timer missing')
    def candidate_committed(d):
        ident = d['recovered']['candidate']['streamId']['instanceId']
        for frame in all_frames(d):
            frame['orcacore_stream_heads'].append(json.dumps({'instance_id': ident, 'stream_version': 3}))
    case('staged candidate committed', candidate_committed, 'P04 staged candidate committed')
    gov = 'doc:resource-governance:streams' if sql else 'orcacore_resource_governance_streams'
    def changed_authority(frame):
        row = json.loads(frame[gov][0]); row['version'] = 7; frame[gov][0] = json.dumps(row); physical(frame)
    case('empty early claim changes governance', lambda d: changed_authority(d['recovered']['early']), 'P04 early claim changed authority')
    def reclaim_changes_other(d):
        for k in ['owned', 'afterRelease', 'afterMark']: changed_authority(d['recovered'][k])
    case('reclaim changes unrelated authority', reclaim_changes_other, 'P04 reclaim changed unrelated authority')
    def stale_changed(d):
        frame = d['recovered']['afterMark']; key = 'orcacore_workflow_records' if sql else 'orcacore_outbox'; ident = d['recovered']['claimA']['outboxRecordId']
        for i, value in enumerate(frame[key]):
            row = json.loads(value)
            if (row['record_id'] if sql else row['outbox_record_id']) == ident:
                if sql:
                    item = json.loads(row['payload_json'])
                    item['state'] = 1
                    row['payload_json'] = json.dumps(item)
                row['state'] = 1 if sql else 'Dispatched'
                frame[key][i] = json.dumps(row)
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
        case('staging position not on the candidate', lambda d: d['stage'].update(expectedVersion=9000, stagedVersion=9001),
             'P04 SQL staging cut mismatch')
        case('staged candidate event swapped', lambda d: d['stage'].update(firstEvent='wrong-event'),
             'P04 SQL staging cut mismatch')
        case('wrong submitted native command', lambda d: d['writerCommandDiagnostics']['observations'][0].update(payloadSha256='0' * 64),
             'P04 SQL observed command mismatch')
        def changed_turn(d):
            for key in ['owned', 'afterRelease', 'afterMark']:
                d['recovered'][key]['orcacore_worker_turn'] = [json.dumps({'high_water': 9000})]
        case('reclaim coherently changes turn allocation', changed_turn, 'P04 reclaim sequence mismatch')
        def wrong_attempt(d):
            for key in ['owned', 'afterRelease', 'afterMark']:
                records = d['recovered'][key]['orcacore_workflow_records']
                for index, raw in enumerate(records):
                    row = json.loads(raw)
                    if row['family'] == 'outbox' and row['record_id'] == d['recovered']['claimA']['outboxRecordId']:
                        row['attempt'] = 1
                        records[index] = json.dumps(row)
        case('claim payload disagrees with typed attempt', wrong_attempt, 'P04 typed claim metadata mismatch')
        def damaged_activation(d):
            for frame in all_frames(d):
                marker = json.loads(frame['orcacore_activation'][0])
                marker['target_schema'] = 'wrong'
                frame['orcacore_activation'] = [json.dumps(marker)]
        case('all frames carry a foreign marker', damaged_activation, 'P04 activation seal mismatch')
        def empty_doc(d):
            for frame in all_frames(d):
                docs = [json.loads(r) for r in frame['orcacore_provider_state']]
                for doc in docs:
                    if doc['state_key'] == 'resource-governance': doc['payload_json'] = '{}'
                frame['orcacore_provider_state'] = [json.dumps(r) for r in docs]
        case('empty governance document retains logical slices', empty_doc, 'P04 native document member set mismatch')
    def skipped(tree): tree.find('.//t:Counters', NS).set('notExecuted', '1')
    if sql:
        def write_cleanup_record(tree, alter=None, mode=None):
            node = tree.find('.//t:UnitTestResult/t:Output/t:StdOut', NS); lines = node.text.splitlines()
            index = next(i for i, line in enumerate(lines) if line.startswith('P04_SQL_WRITE_CLEANUP='))
            if mode == 'missing': lines.pop(index)
            elif mode == 'duplicate': lines.insert(index, lines[index])
            else:
                value = json.loads(lines[index].split('=', 1)[1]); alter(value)
                lines[index] = 'P04_SQL_WRITE_CLEANUP=' + json.dumps(value)
                result = next(i for i, line in enumerate(lines) if line.startswith('P04_RESULT='))
                data = json.loads(lines[result].split('=', 1)[1]); data['writeCleanup'] = copy.deepcopy(value)
                lines[result] = 'P04_RESULT=' + json.dumps(data)
            node.text = '\n'.join(lines)
        for mode in ['missing', 'duplicate']:
            reject('SQL write cleanup ' + mode, lambda t, m=mode: write_cleanup_record(t, mode=m),
                   'P04 SQL write cleanup missing/duplicate receipt')
        for key, value in [('schemaVersion', True), ('transactionAttempted', False), ('connectionAttempted', False),
                           ('reportingFailure', 'diagnostic slot collision'), ('failures', None)]:
            reject('SQL write cleanup incomplete ' + key,
                   lambda t, k=key, v=value: write_cleanup_record(t, lambda d: d.update({k: v})),
                   'P04 SQL write cleanup incomplete')
        stack = '\n'.join(['ValidateConnectionForExecute', 'SqlInternalTransaction.Rollback', 'SqlInternalTransaction.Dispose',
                           'SqlTransaction.Dispose', 'DbTransaction.DisposeAsync', 'SqlServerWriteLifetime'])
        secondary = dict(phase='transaction', type='System.InvalidOperationException',
                         message='Invalid operation. The connection is closed.', innerType=None, stack=stack)
        for key, value in [('phase', 'connection'), ('type', 'System.NullReferenceException'), ('message', 'different'),
                           ('innerType', 'System.OperationCanceledException'), ('stack', None)]:
            def bad_secondary(data, k=key, v=value):
                error = copy.deepcopy(secondary); error[k] = v; data['failures'] = [error]
            reject('SQL unexpected secondary ' + key,
                   lambda t, edit=bad_secondary: write_cleanup_record(t, edit), 'P04 SQL unexpected write cleanup error')
        reject('SQL secondary stack missing frame',
               lambda t: write_cleanup_record(t, lambda d: d.update(failures=[dict(secondary, stack='SqlServerWriteLifetime')])),
               'P04 SQL unexpected write cleanup stack')
        reject('SQL bare words substituted for a stack',
               lambda t: write_cleanup_record(t, lambda d: d.update(failures=[secondary])),
               'P04 SQL unexpected write cleanup stack')
        lookalike = '\n'.join('   at Lookalike.' + frame + '()' for frame in stack.splitlines())
        reject('SQL lookalike declaring types substituted',
               lambda t: write_cleanup_record(t, lambda d: d.update(failures=[dict(secondary, stack=lookalike)])),
               'P04 SQL unexpected write cleanup stack')
        reject('SQL multiple secondary failures',
               lambda t: write_cleanup_record(t, lambda d: d.update(failures=[secondary, secondary])),
               'P04 SQL write cleanup incomplete')
        case('SQL secondary omitted from result', lambda d: d.pop('writeCleanup'), 'P04 SQL write cleanup output mismatch')
        for key, value in [('schemaVersion', True), ('transactionAttempted', 1), ('connectionAttempted', 1)]:
            case('SQL nested cleanup uses boolean/integer alias ' + key,
                 lambda d, k=key, v=value: d['writeCleanup'].update({k: v}), 'P04 SQL write cleanup incomplete')
        for key, value in [('tag', 'p04-writer-' + '0' * 32), ('clientConnectionId', '00000000-0000-0000-0000-000000000001')]:
            reject('SQL write cleanup belongs to another ' + key,
                   lambda t, k=key, v=value: write_cleanup_record(t, lambda d: d.update({k: v})),
                   'P04 SQL write cleanup writer mismatch')
        def cleanup_record(tree, alter=None, mode=None):
            node = tree.find('.//t:UnitTestResult/t:Output/t:StdOut', NS); lines = node.text.splitlines()
            index = next(i for i, line in enumerate(lines) if line.startswith('P04_SQL_FINAL_CLEANUP='))
            if mode == 'missing': lines.pop(index)
            elif mode == 'duplicate': lines.insert(index, lines[index])
            else:
                value = json.loads(lines[index].split('=', 1)[1]); alter(value)
                lines[index] = 'P04_SQL_FINAL_CLEANUP=' + json.dumps(value)
            node.text = '\n'.join(lines)
        for mode in ['missing', 'duplicate']:
            reject('SQL final cleanup ' + mode, lambda t, m=mode: cleanup_record(t, mode=m), 'P04 SQL cleanup missing/duplicate receipt')
        for key, value in [('writerStarted', False), ('writerJoined', False), ('writerOutcome', 'Succeeded'),
                           ('writerErrorType', 'System.NullReferenceException'), ('diagnosticsThroughJoin', False), ('writerCancellationRequested', True),
                           ('failures', [{'phase': 'dispose:database', 'error': 'observed cleanup failure'}])]:
            reject('SQL dirty cleanup ' + key, lambda t, k=key, v=value: cleanup_record(t, lambda d: d.update({k: v})), 'P04 SQL cleanup not complete')
        reject('SQL cleanup disposal omitted', lambda t: cleanup_record(t, lambda d: d['resources'].pop()), 'P04 SQL cleanup not complete')
        reject('SQL cleanup disposal failed', lambda t: cleanup_record(t, lambda d: d['resources'][0].update(succeeded=False)), 'P04 SQL cleanup not complete')
        reject('SQL cleanup belongs to another writer', lambda t: cleanup_record(t, lambda d: d.update(tag='p04-writer-other')), 'P04 SQL cleanup identity mismatch')
        reject('SQL contradictory failed action', lambda t: cleanup_record(t, lambda d: d['actions'][0].update(succeeded=False)), 'P04 SQL cleanup not complete')
        reject('SQL numeric successful action', lambda t: cleanup_record(t, lambda d: d['actions'][0].update(succeeded=1)), 'P04 SQL cleanup not complete')
        reject('SQL cleanup action omitted', lambda t: cleanup_record(t, lambda d: d['actions'].pop()), 'P04 SQL cleanup not complete')
        reject('SQL primary exception concealed', lambda t: cleanup_record(t, lambda d: d.update(primaryErrorType='System.NullReferenceException')), 'P04 SQL cleanup primary mismatch')
        reject('SQL primary record absent', lambda t: cleanup_record(t, lambda d: d.pop('primaryErrorType')), 'P04 SQL cleanup primary mismatch')
        def extra_cleanup_marker(tree, marker):
            node = tree.find('.//t:UnitTestResult/t:Output/t:StdOut', NS); node.text += '\n' + marker
        for marker in ['P04_CLEANUP_FAILURE={}', 'P04_WRITER_FALLBACK_OBSERVATION={}']:
            reject('SQL concealed raw ' + marker.split('=')[0], lambda t, m=marker: extra_cleanup_marker(t, m), 'P04 SQL cleanup not complete')
    if not sql:
        def raw_observation(tree, prefix, mode):
            node = tree.find('.//t:UnitTestResult/t:Output/t:StdOut', NS); lines = node.text.splitlines()
            index = next(i for i, line in enumerate(lines) if line.startswith(prefix))
            if mode == 'missing': lines.pop(index)
            elif mode == 'duplicate': lines.insert(index, lines[index])
            else: lines[index] = lines[index].replace('"on"', '"off"')
            node.text = '\n'.join(lines)
        for prefix in ['P04_DURABILITY_BEFORE=', 'P04_WRITER_DURABILITY_OBSERVED=']:
            for mode in ['contradictory', 'missing', 'duplicate']:
                reject(prefix + ' standalone record ' + mode, lambda tree, p=prefix, m=mode: raw_observation(tree, p, m), 'P04 PG durability raw observation mismatch')
        for field in ['durabilityBefore', 'durabilityAfter']:
            for setting in ['fsync', 'fullPageWrites', 'synchronousCommit']:
                case(field + ' actual ' + setting + ' disabled', lambda d, f=field, s=setting: d[f].update({s: 'off'}), 'P04 PG durable configuration not observed')
        for key, value in [('boot', '1970-01-01 00:00:00+00'), ('database', 'p04_wrong')]:
            case('post-restart durability belongs to another ' + key, lambda d, k=key, v=value: d['durabilityAfter'].update({k: v}), 'P04 PG durable configuration not observed')
        case('actual pre-crash durability not measured', lambda d: d.pop('durabilityBefore'), 'P04 PG durable configuration not observed')
        def writer_proof(d, key, value):
            proof = d['stage']['writerDurability']; proof['values'][key] = value
            pid = proof['values']['pid']
            proof['rawLine'] = f"2026-12-10 12:00:00 UTC [{pid}] LOG:  P04_WRITER_DURABILITY=" + json.dumps(proof['values'])
        for setting in ['fsync', 'fullPageWrites', 'synchronousCommit']:
            case('actual writer ' + setting + ' disabled', lambda d, s=setting: writer_proof(d, s, 'off'), 'P04 PG durable configuration not observed')
        for key, value in [('pid', 99999999), ('xid', '99999999'), ('tag', 'p04-writer-other'),
                ('instance', '00000000-0000-0000-0000-000000000001'), ('timer', '00000000-0000-0000-0000-000000000002')]:
            case('native setting record belongs to another ' + key, lambda d, k=key, v=value: writer_proof(d, k, v), 'P04 PG writer durability attribution mismatch')
        case('native setting record belongs to another container', lambda d: d['stage']['writerDurability'].update(containerId='0' * 64), 'P04 PG writer durability attribution mismatch')
        def wrong_prefix(d):
            proof = d['stage']['writerDurability']; pid = proof['values']['pid']
            proof['rawLine'] = proof['rawLine'].replace(f'[{pid}]', '[99999999]', 1)
        case('native log prefix PID differs from structured PID', wrong_prefix, 'P04 PG writer durability attribution mismatch')
        def contradictory_setting(d): d['stage']['writerDurability']['rawLine'] = d['stage']['writerDurability']['rawLine'].replace('"on"', '"off"')
        case('raw native setting differs from structured value', contradictory_setting, 'P04 PG writer durability attribution mismatch')
        def appended_profile(d):
            for field, command in [('inspectedBefore', 0), ('stopped', 3), ('inspectedAfter', 5)]:
                d[field]['command'] = ['-c', 'fsync=off', '-c', 'full_page_writes=off', '-c', 'synchronous_commit=off'] + d[field]['command']
                d['commands'][command]['stdout'] = json.dumps(d[field])
        case('old disabled profile retained under asserted settings', appended_profile, 'P04 PG durable configuration not observed')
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
