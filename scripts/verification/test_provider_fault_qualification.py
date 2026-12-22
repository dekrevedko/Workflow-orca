"""Challenge the provider-fault evidence gate using actual native artifacts."""
import argparse
import copy
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
from unittest.mock import patch
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location('provider_fault', Path(__file__).with_name('provider_fault_qualification.py'))
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)


def check_record(tree, folder, provider, case='P01'):
    project, _, prefix, expected, _ = gate.profile(case, provider)
    tree.write(folder / 'candidate.trx', encoding='utf-8', xml_declaration=True)
    return gate.validate_results(folder / 'candidate.trx', provider, prefix, expected,
                                 gate.ROOT / f'tests/{project}/bin/Release/net10.0', project, case)


def run_controls(evidence, output):
    require = gate.require
    output.mkdir(parents=True, exist_ok=False)
    records = []
    inputs = []
    constructed_secondary = []
    for directory in evidence:
        receipt = json.loads((directory / 'qualification.json').read_bytes())
        require(gate.sha(directory / 'results.trx') == receipt['trxSha256'], 'Native TRX receipt hash mismatch')
        require(gate.sha(directory / 'source-inputs.json') == receipt['sourceInputsSha256'], 'Native source manifest hash mismatch')
        inputs.append({'provider': receipt['provider'], 'qualificationSha256': gate.sha(directory / 'qualification.json'),
                       'trxSha256': receipt['trxSha256'], 'sourceInputsSha256': receipt['sourceInputsSha256'],
                       'baseRevision': receipt['baseRevision'], 'sourceRevision': receipt['sourceRevision'], 'sourceKind': receipt['sourceKind']})
        provider = receipt['provider']
        case = receipt['case']
        tree = ET.parse(directory / 'results.trx')
        folder = output / (case + '-' + provider)
        folder.mkdir()
        check_record(tree, folder, provider, case)
        records.append({'provider': provider, 'control': 'restored native positive', 'outcome': 'Passed'})
        def reject(name, alter, expected_failure):
            candidate = copy.deepcopy(tree)
            alter(candidate)
            try: check_record(candidate, folder, provider, case)
            except RuntimeError as failure:
                require(expected_failure in str(failure), name + ': wrong rejection ' + str(failure))
            else: raise RuntimeError('Unkilled gate control: ' + name)
            check_record(tree, folder, provider, case)
            records.append({'provider': provider, 'control': name, 'outcome': 'ExpectedRed', 'namedFailure': expected_failure, 'restoredPositive': True})
        def edit_output(candidate, edit, domain='workflow'):
            result = next(r for r in candidate.findall('.//t:UnitTestResult', gate.NS) if f'domain: "{domain}"' in r.attrib['testName'])
            node = result.find('t:Output/t:StdOut', gate.NS)
            node.text = edit(node.text.replace('\r\n', '\n'))
        if case == 'P04':
            if provider == 'SqlServer':
                fixture = receipt.get('fixtureLifetime'); path = directory / 'fixture-lifetime' / 'results.trx'
                require(isinstance(fixture, dict) and path.is_file() and gate.sha(path) == fixture['trxSha256'], 'Fixture-lifetime receipt hash mismatch')
                fixture_tree = ET.parse(path); fixture_prefix, fixture_expected = gate.fixture_lifetime_profile()
                def check_fixture(candidate=None):
                    candidate_path = path
                    if candidate is not None:
                        candidate_path = folder / 'candidate-lifetime.trx'
                        candidate.write(candidate_path, encoding='utf-8', xml_declaration=True)
                    return gate.validate_results(candidate_path, provider, fixture_prefix, fixture_expected,
                        gate.ROOT / 'tests/OrcaCore.Providers.SqlServer.Tests/bin/Release/net10.0',
                        'OrcaCore.Providers.SqlServer.Tests', 'P04FixtureLifetime')
                counts, fixture_rows = check_fixture()
                require(counts == fixture['counters'] and fixture_rows == fixture['rows'], 'Fixture-lifetime rows differ from receipt')
                records.append({'provider': provider, 'control': 'restored fixture-lifetime positive', 'outcome': 'Passed'})
                def reject_fixture(name, alter, expected_failure):
                    candidate = copy.deepcopy(fixture_tree); alter(candidate)
                    try: check_fixture(candidate)
                    except RuntimeError as failure: require(expected_failure in str(failure), name + ': wrong rejection ' + str(failure))
                    else: raise RuntimeError('Unkilled fixture-lifetime gate control: ' + name)
                    check_fixture()
                    records.append({'provider': provider, 'control': name, 'outcome': 'ExpectedRed', 'namedFailure': expected_failure, 'restoredPositive': True})
                reject_fixture('skipped fixture-lifetime row', lambda t: t.find('.//t:Counters', gate.NS).set('notExecuted', '1'), 'Empty/skipped/failed/non-completed native selection')
                reject_fixture('wrong fixture-lifetime identity', lambda t: t.find('.//t:UnitTestResult', gate.NS).set('testName', 'unrelated'), 'TRX exact result set mismatch')
                reject_fixture('failed fixture-lifetime row', lambda t: t.find('.//t:UnitTestResult', gate.NS).set('outcome', 'Failed'), 'Nonpassing row')
                write_path = directory / 'write-lifetime' / 'results.trx'
                write_prefix, write_expected = gate.write_lifetime_profile()
                def check_write(candidate=None, record=None, actual_path=None):
                    record = receipt if record is None else record
                    value = record.get('writeLifetime'); raw_path = actual_path or write_path
                    require(isinstance(value, dict) and raw_path.is_file() and
                            gate.sha(raw_path) == value.get('trxSha256'), 'Write-lifetime receipt hash mismatch')
                    candidate_path = raw_path
                    if candidate is not None:
                        candidate_path = folder / 'candidate-write-lifetime.trx'
                        candidate.write(candidate_path, encoding='utf-8', xml_declaration=True)
                    counts, rows = gate.validate_results(candidate_path, provider, write_prefix, write_expected,
                        gate.ROOT / 'tests/OrcaCore.Providers.SqlServer.Tests/bin/Release/net10.0',
                        'OrcaCore.Providers.SqlServer.Tests', 'P04WriteLifetime')
                    require(candidate is not None or (counts == value.get('counters') and rows == value.get('rows')),
                            'Write-lifetime rows differ from receipt')
                    return counts, rows
                check_write()
                records.append({'provider': provider, 'control': 'restored write-lifetime positive', 'outcome': 'Passed'})
                write_tree = ET.parse(write_path)
                def reject_write(name, alter, expected_failure):
                    candidate = copy.deepcopy(write_tree); alter(candidate)
                    try: check_write(candidate)
                    except RuntimeError as failure: require(expected_failure in str(failure), name + ': wrong rejection ' + str(failure))
                    else: raise RuntimeError('Unkilled write-lifetime gate control: ' + name)
                    check_write()
                    records.append({'provider': provider, 'control': name, 'outcome': 'ExpectedRed', 'namedFailure': expected_failure, 'restoredPositive': True})
                reject_write('skipped write-lifetime row', lambda t: t.find('.//t:Counters', gate.NS).set('notExecuted', '1'), 'Empty/skipped/failed/non-completed native selection')
                reject_write('wrong write-lifetime identity', lambda t: t.find('.//t:UnitTestResult', gate.NS).set('testName', 'unrelated'), 'TRX exact result set mismatch')
                reject_write('wrong write-lifetime owner', lambda t: t.find('.//t:TestMethod', gate.NS).set('className', 'Unrelated'), 'TRX compiled owner binding mismatch')
                reject_write('failed write-lifetime row', lambda t: t.find('.//t:UnitTestResult', gate.NS).set('outcome', 'Failed'), 'Nonpassing row')
                reject_write('missing write-lifetime observation', lambda t: setattr(t.find('.//t:UnitTestResult/t:Output/t:StdOut', gate.NS), 'text', ''), 'Missing write-lifetime observation')
                for mode in ['missing', 'hash', 'swap', 'rows']:
                    changed = copy.deepcopy(receipt)
                    if mode == 'missing': changed.pop('writeLifetime')
                    elif mode == 'hash': changed['writeLifetime']['trxSha256'] = '0' * 64
                    elif mode == 'rows': changed['writeLifetime']['rows'] = []
                    try: check_write(record=changed, actual_path=path if mode == 'swap' else None)
                    except RuntimeError as failure:
                        expected = 'Write-lifetime rows differ from receipt' if mode == 'rows' else 'Write-lifetime receipt hash mismatch'
                        require(expected in str(failure), mode + ': wrong write receipt rejection')
                    else: raise RuntimeError('Unkilled write receipt control: ' + mode)
                    check_write()
                    records.append({'provider': provider, 'control': 'write-lifetime receipt ' + mode,
                                    'outcome': 'ExpectedRed', 'namedFailure': expected, 'restoredPositive': True})
                from provider_restart_gate_controls import challenge_sql_secondary_classifier
                text = tree.findtext('.//t:UnitTestResult/t:Output/t:StdOut', default='', namespaces=gate.NS)
                constructed_secondary.append(challenge_sql_secondary_classifier(text, receipt['trxSha256'], require))
            from provider_restart_gate_controls import challenge_restart
            challenge_restart(tree, provider, reject)
            check_record(tree, folder, provider, case)
            continue
        if case == 'P03':
            def edit_initialization(candidate, edit, schedule='AlteredDigest'):
                for result in candidate.findall('.//t:UnitTestResult', gate.NS):
                    node = result.find('t:Output/t:StdOut', gate.NS); lines = node.text.splitlines()
                    for index, line in enumerate(lines):
                        if line.startswith('P03_RESULT='):
                            data = json.loads(line.split('=', 1)[1])
                            if data['schedule'] == schedule:
                                edit(data); lines[index] = 'P03_RESULT=' + json.dumps(data); node.text = '\n'.join(lines); return
                raise RuntimeError('P03 native control schedule missing')
            schema_schedule = 'MigrationLock' if provider == 'SqlServer' else 'JournalCreation'
            reject('initialization schedule swap', lambda t: edit_initialization(t, lambda d: d.update(schedule='other')), 'P03 schedule identity mismatch')
            reject('initializer digest unpinned', lambda t: edit_initialization(t, lambda d: d.update(expectedDigest='0' * 64)), 'P03 digest identity mismatch')
            reject('initializer became ready', lambda t: edit_initialization(t, lambda d: d.update(rejectedReady=True)), 'P03 fail-closed readiness/recovery mismatch')
            reject('author ran before readiness', lambda t: edit_initialization(t, lambda d: d.update(effectsBeforeHealthy=1)), 'P03 fail-closed readiness/recovery mismatch')
            reject('restored host never completed', lambda t: edit_initialization(t, lambda d: d.update(effects=0)), 'P03 fail-closed readiness/recovery mismatch')
            reject('wrong digest diagnostic', lambda t: edit_initialization(t, lambda d: d.update(diagnostic='unrelated failure')), 'P03 fail-closed readiness/recovery mismatch')
            reject('failed state changed', lambda t: edit_initialization(t, lambda d: d['rejected'].update(extra=[])), 'P03 incomplete work frame')
            reject('wrong original input', lambda t: edit_initialization(t, lambda d: d['seedOrigin'].update(inputPayload='NDI=')), 'P03 original input mismatch')
            def lost_continuation(data):
                if provider == 'SqlServer':
                    rows = data['recovered']['orcacore_workflow_records']
                    rows[:] = [r for r in rows if json.loads(r)['record_id'] != data['outbox']['outboxRecordId']]
                else:
                    data['recovered']['orcacore_outbox'] = []
            reject('lost original continuation', lambda t: edit_initialization(t, lost_continuation), 'P03 original continuation missing/duplicate')
            reject('terminal proof absent', lambda t: edit_initialization(t, lambda d: d['finalFacts'].remove('WorkflowCompletedEvent')), 'P03 completion/seed control mismatch')
            reject('schema mismatch', lambda t: edit_initialization(t, lambda d: d['schema']['columns'].pop(), schema_schedule), 'P03 native schema/reference mismatch')
            def coherent_empty_schema(data):
                data['schema'] = {k: [] for k in data['schema']}; data['reference'] = data['schema']
            reject('both catalogs empty', lambda t: edit_initialization(t, coherent_empty_schema, schema_schedule), 'P03 incomplete native schema')
            def coherent_index_loss(data):
                data['schema']['indexes'].pop(); data['reference']['indexes'] = data['schema']['indexes']
            reject('same native index lost in both catalogs', lambda t: edit_initialization(t, coherent_index_loss, schema_schedule), 'P03 reviewed native catalog differs')
            def coherent_work_loss(data):
                for stage in ['seed', 'rejected', 'recovered']:
                    frame = data[stage]
                    keys = ['orcacore_stream_events', 'orcacore_stream_heads'] if provider == 'SqlServer' else ['orcacore_events', 'orcacore_start_idempotency', 'orcacore_stream_heads']
                    for key in keys: frame[key] = []
                    if provider == 'SqlServer':
                        rows = frame['orcacore_workflow_records']
                        rows[:] = [r for r in rows if json.loads(r)['family'] != 'start']
            reject('all original persisted start authority removed', lambda t: edit_initialization(t, coherent_work_loss),
                   'P03 native START stream missing' if provider == 'SqlServer' else 'P03 native W mismatch')
            reject('missing migration journal', lambda t: edit_initialization(t, lambda d: d.update(journal=[]), schema_schedule), 'P03 migration journal mismatch')
            reject('one native waiter missing', lambda t: edit_initialization(t, lambda d: d['samples'].pop(), schema_schedule), 'P03 native waiter identity mismatch')
            reject('cold write/read vacuous', lambda t: edit_initialization(t, lambda d: d['cold'].update(output=0), schema_schedule), 'P03 cold usable persistence mismatch')
            reject('Init reinvoked after terminal commit', lambda t: edit_initialization(t, lambda d: d['cold'].update(evaluationsAfterTerminalRetry=3), schema_schedule), 'P03 cold usable persistence mismatch')
            reject('speculative Init happened after commit', lambda t: edit_initialization(t, lambda d: d['cold']['initSpeculation'].update(preCommitW=3), schema_schedule), 'P03 speculative Init boundary mismatch')
            reject('two Init calls from one actor', lambda t: edit_initialization(t, lambda d: d['cold']['initSpeculation'].update(actors=['Public', 'Public']), schema_schedule), 'P03 speculative Init boundary mismatch')
            reject('boolean fabricated as precommit W1', lambda t: edit_initialization(t, lambda d: d['cold']['initSpeculation'].update(preCommitW=True), schema_schedule), 'P03 speculative Init boundary mismatch')
            def cold_terminal_loss(data):
                data['cold']['finalFacts'].remove('WorkflowTerminalEvent'); data['cold']['version'] -= 1
            reject('cold terminal removed with coherent version', lambda t: edit_initialization(t, cold_terminal_loss, schema_schedule), 'P03 cold usable persistence mismatch')
            if provider == 'SqlServer':
                def damaged_activation(data):
                    for stage in ['seed', 'rejected', 'recovered']:
                        marker = json.loads(data[stage]['orcacore_activation'][0])
                        marker['target_object'] += 1
                        data[stage]['orcacore_activation'] = [json.dumps(marker)]
                reject('coherently copied marker', lambda t: edit_initialization(t, damaged_activation), 'P03 activation seal mismatch')
                def mismatched_lane(data):
                    rows = data['recovered']['orcacore_workflow_records']
                    for i, value in enumerate(rows):
                        row = json.loads(value)
                        if row['family'] == 'outbox' and row['record_id'] == data['outbox']['outboxRecordId']:
                            row['lane'] = 'other'
                            rows[i] = json.dumps(row)
                reject('wrong typed continuation lane', lambda t: edit_initialization(t, mismatched_lane), 'P03 native continuation metadata mismatch')
                def altered_coordinate_check(data):
                    for catalog in [data['schema'], data['reference']]:
                        function = json.loads(catalog['functions'][0])
                        function['definition'] = 'return 1'
                        catalog['functions'][0] = json.dumps(function)
                reject('both coordinate checks replaced', lambda t: edit_initialization(t, altered_coordinate_check, schema_schedule), 'P03 reviewed native catalog differs')
                def no_sql_blocker(data):
                    data['holder'] = 0
                    for i, value in enumerate(data['samples']):
                        row = json.loads(value); row['blocking_session_id'] = 0; data['samples'][i] = json.dumps(row)
                reject('zero controller and no SQL blocker', lambda t: edit_initialization(t, no_sql_blocker, schema_schedule), 'P03 native waiter identity mismatch')
                def different_resource(data):
                    row = json.loads(data['samples'][0]); row['resource_description'] += 'other'; data['samples'][0] = json.dumps(row)
                reject('different SQL application resources', lambda t: edit_initialization(t, different_resource, schema_schedule), 'P03 native SQL resource mismatch')
            else:
                def unrelated_pg_waiter(data):
                    rows = sorted(map(json.loads, data['samples']), key=lambda row: row['application_name'])
                    rows[1]['blockers'] = rows[0]['blockers']
                    data['samples'] = list(map(json.dumps, rows))
                reject('PG follower bypassed schema owner', lambda t: edit_initialization(t, unrelated_pg_waiter, schema_schedule), 'P03 native PG barrier mismatch')
                reject('PG initializer failed', lambda t: edit_initialization(t, lambda d: d['nativeErrors'][0].update(
                    ready=False, outcome='NativeFailure'), schema_schedule), 'P03 first-start outcomes mismatch')
            reject('native starts unjoined', lambda t: edit_initialization(t, lambda d: d.update(startsJoined=False), schema_schedule), 'P03 cleanup/schema control mismatch')
            def foreign_waiter(data):
                row = json.loads(data['samples'][0]); row['program_name' if provider == 'SqlServer' else 'application_name'] = 'unrelated'; data['samples'][0] = json.dumps(row)
            reject('foreign native waiter', lambda t: edit_initialization(t, foreign_waiter, schema_schedule), 'P03 native waiter identity mismatch')
            def wrong_initialization_owner(t): t.find('.//t:UnitTest/t:TestMethod', gate.NS).set('className', 'Unrelated.Test')
            reject('wrong compiled initialization class', wrong_initialization_owner, 'TRX compiled owner binding mismatch')
            def initialization_skip(t): t.find('.//t:Counters', gate.NS).set('notExecuted', '1')
            reject('skipped initialization row', initialization_skip, 'Empty/skipped/failed/non-completed native selection')
            check_record(tree, folder, provider, case)
            continue
        if case == 'P02':
            def edit_response(candidate, edit, protocol='Inbox', schedule='Competitor'):
                result = next(r for r in candidate.findall('.//t:UnitTestResult', gate.NS) if f'(protocol: {protocol}, schedule: {schedule})' in r.attrib['testName'])
                node = result.find('t:Output/t:StdOut', gate.NS)
                lines = node.text.splitlines()
                index = next(i for i, line in enumerate(lines) if line.startswith('P02_RESULT='))
                data = json.loads(lines[index].split('=', 1)[1]); edit(data)
                lines[index] = 'P02_RESULT=' + json.dumps(data); node.text = '\n'.join(lines)
            reject('response schedule swap', lambda t: edit_response(t, lambda d: d.update(schedule='Committed')), 'P02 wrong schedule identity')
            reject('response failure differs', lambda t: edit_response(t, lambda d: d.update(visibleMessage='different')), 'P02 wrong visible outcome')
            reject('false native success', lambda t: edit_response(t, lambda d: d.update(originalNativeCommitted=True)), 'P02 wrong original native cut')
            reject('missing result member', lambda t: edit_response(t, lambda d: d.pop('winningFingerprint')), 'P02 malformed result')
            reject('wrong start W', lambda t: edit_response(t, lambda d: d.update(observedVersion=7), 'Start'), 'P02 cold start W mismatch')
            reject('competitor candidate adopted', lambda t: edit_response(t, lambda d: d.update(competitorCandidate=d['originalCandidate']), 'Start'), 'P02 competing intent adopted')
            reject('missing new binding', lambda t: edit_response(t, lambda d: d.update(postRetryBinding=None), 'Start', 'NoCommit'), 'P02 malformed result')
            reject('refused start called existing', lambda t: edit_response(t, lambda d: d.update(retryWasExisting=True), 'Start', 'NoCommit'), 'P02 no-commit reconciliation mismatch')
            reject('two wait IDs collapsed', lambda t: edit_response(t, lambda d: d.update(secondWait=d['firstWait'])), 'P02 wait occurrence evidence mismatch')
            reject('duplicate matched event', lambda t: edit_response(t, lambda d: d.update(matchEvents=[d['eventId'], d['eventId']])), 'P02 matched identity mismatch')
            reject('postterminal inbox changed', lambda t: edit_response(t, lambda d: d['afterTerminalRecord'].update(state=3)), 'P02 immutable inbox record changed')
            def wrong_match(data):
                for key in ('appliedRecord', 'afterTerminalRecord'):
                    data[key]['matchedWaitId'] = data['secondWait']
            reject('delivery bound to second wait', lambda t: edit_response(t, wrong_match),
                   'P02 applied delivery revision or wait binding mismatch')
            for key, value in [('generation', False), ('matchedWaitSequence', True), ('revision', 2.0)]:
                def alias(data, k=key, v=value):
                    for stage in ('appliedRecord', 'afterTerminalRecord'): data[stage][k] = v
                reject('noninteger applied ' + key, lambda t: edit_response(t, alias),
                       'P02 applied delivery revision or wait binding mismatch')
            reject('noninteger received revision', lambda t: edit_response(t, lambda d: d['beforeRecord'].update(revision=True)),
                   'P02 Received-to-Applied identity changed')
            reject('Received stage fabricated', lambda t: edit_response(t, lambda d: d['beforeRecord'].update(state=1)), 'P02 Received-to-Applied identity changed')
            def wrong_cause(data):
                for key in ['beforeRecord', 'appliedRecord', 'afterTerminalRecord']: data[key]['envelope']['causationEventId'] = data['originalCause']
            reject('coherent wrong owner cause', lambda t: edit_response(t, wrong_cause), 'P02 submitted inbox envelope mismatch')
            reject('missing terminal fact', lambda t: edit_response(t, lambda d: d['finalFacts'].remove('WorkflowCompletedEvent')), 'P02 terminal facts mismatch')
            reject('fake public interface', lambda t: edit_response(t, lambda d: d.update(publicIngress='Internal.Test.Core')), 'P02 public DI boundary mismatch')
            reject('mock native provider', lambda t: edit_response(t, lambda d: d.update(nativeProvider='MyMocks.Not' + provider + 'EventStore')), 'P02 wrong native provider')
            reject('third repeated matched event', lambda t: edit_response(t, lambda d: d['matchEvents'].append(d['matchEvents'][1])), 'P02 matched identity mismatch')
            def foreign_origin(data):
                foreign = '00000000-0000-0000-0000-000000000002'
                data['stagedStart']['eventId'] = foreign; data['finalOrigin']['eventId'] = foreign
            reject('coherent foreign origin', lambda t: edit_response(t, foreign_origin, 'Start', 'Committed'), 'P02 recorded origin identity mismatch')
            def foreign_definition(data):
                for key in ['binding', 'postRetryBinding', 'stagedStart', 'finalOrigin']:
                    data[key]['definitionId'] = '00000000-0000-0000-0000-000000000003'
            reject('coherent foreign definition', lambda t: edit_response(t, foreign_definition, 'Start', 'Committed'), 'P02 durable definition mismatch')
            reject('unequal observed inbox versions', lambda t: edit_response(t, lambda d: d.update(parkedVersion=1)), 'P02 indistinguishable inbox W differs')
            def response_skip(t): t.find('.//t:Counters', gate.NS).set('notExecuted', '1')
            reject('skipped response row', response_skip, 'Empty/skipped/failed/non-completed native selection')
            check_record(tree, folder, provider, case)
            continue
        reject('missing abort frame', lambda t: edit_output(t, lambda s: '\n'.join(l for l in s.splitlines() if not l.startswith('FRAME_ABORT='))), 'Missing/duplicate cold frame: FRAME_ABORT')
        reject('duplicate native cut', lambda t: edit_output(t, lambda s: s + '\n' + next(l for l in s.splitlines() if l.startswith('domain='))), 'Missing/duplicate native cut')
        reject('zero writer', lambda t: edit_output(t, lambda s: gate.re.sub(r'writer=[0-9]+', 'writer=0', s)), 'Invalid native session/transaction identity')
        reject('missing native error', lambda t: edit_output(t, lambda s: '\n'.join(l for l in s.splitlines() if not l.startswith('NATIVE_ABORT='))), 'Missing/duplicate native failure')
        reject('wrong native error', lambda t: edit_output(t, lambda s: gate.re.sub(r'; state=[^;]+; cause=', '; state=wrong; cause=', s)), 'Wrong native failure discriminator')
        reject('duplicate component control', lambda t: edit_output(t, lambda s: gate.re.sub(r'^COMMITTED_CONTROL=.*$', next(l for l in s.splitlines() if l.startswith('COMMITTED_CONTROL=')), s, flags=gate.re.M)), 'Wrong/duplicate control identity')
        reject('wrong positive assertion', lambda t: edit_output(t, lambda s: s.replace('positiveMember=Payload', 'positiveMember=unrelated')), 'Wrong/duplicate control identity')
        reject('missing DAG replay', lambda t: edit_output(t, lambda s: '\n'.join(l for l in s.splitlines() if not l.startswith('FRAME_REPLAY=')), 'dag'), 'Missing/duplicate cold frame: FRAME_REPLAY')
        reject('malformed frame', lambda t: edit_output(t, lambda s: gate.re.sub(r'^FRAME_ABORT=.*$', 'FRAME_ABORT={"a":"12345678"}', s, flags=gate.re.M)), 'Malformed/truncated cold frame')
        def coherent_retry(s, unrelated=False, alter=None):
            before = next(l[len('FRAME_BEFORE='):] for l in s.splitlines() if l.startswith('FRAME_BEFORE='))
            old = next(l.split(';')[0].split('=')[1] for l in s.splitlines() if l.startswith('retry='))
            if alter:
                frame = json.loads(next(l.split('=', 1)[1] for l in s.splitlines() if l.startswith('FRAME_RETRY=')))
                alter(frame, json.loads(before))
                replacement = json.dumps(frame)
            elif unrelated:
                frame = json.loads(before)
                key = 'orcacore_schema_migrations' if provider == 'PostgreSql' else 'orcacore_migrations'
                row = json.loads(frame[key][0]); row['oracle'] = 'unrelated-only'; frame[key][0] = json.dumps(row)
                replacement = json.dumps(frame)
            else: replacement = '  ' + before
            new = gate.hashlib.sha256(replacement.encode()).hexdigest()
            s = gate.re.sub(r'^FRAME_(RETRY|REPLAY)=.*$', lambda m: m.group(0).split('=', 1)[0] + '=' + replacement, s, flags=gate.re.M)
            return s.replace(old, new)
        if provider == 'SqlServer':
            def rewind(component):
                def alter(frame, before): frame[component] = before[component]
                return alter
            def edit_inbox(edit):
                def alter(frame, before):
                    key = 'orcacore_workflow_records'
                    added = next(row for row in frame[key] if row not in before[key] and json.loads(row)['family'] == 'inbox')
                    record = json.loads(added)
                    edit(record)
                    frame[key][frame[key].index(added)] = json.dumps(record)
                return alter
            def sequence(row):
                payload = json.loads(row['payload_json'])
                payload['acceptanceSequence'] = float(payload['acceptanceSequence'])
                row['payload_json'] = json.dumps(payload)
            for name, alter, message in [
                ('unchanged counter', rewind('orcacore_acceptance'), 'inbox acceptance sequence mismatch'),
                ('float sequence', edit_inbox(sequence), 'native inbox differs from payload'),
                ('stale typed inbox', edit_inbox(lambda row: row.update(acceptance=1)), 'inbox acceptance sequence mismatch'),
                ('wrong key digest', edit_inbox(lambda row: row.update(key_digest='AA==')), 'SQL key digest mismatch'),
                ('unchanged worker turn', rewind('orcacore_worker_turn'), 'SQL worker turn mismatch'),
                ('missing family', edit_inbox(lambda row: row.update(family='route')), 'SQL native family delta')]:
                reject('workflow ' + name, lambda t: edit_output(t, lambda s: coherent_retry(s, alter=alter)), message)
            def edit_stage(s, **changes):
                line = next(l for l in s.splitlines() if l.startswith('P01_STAGE='))
                return s.replace(line, 'P01_STAGE=' + json.dumps(dict(json.loads(line.split('=', 1)[1]), **changes)))
            for domain in gate.DOMAINS:
                reject(domain + ' wrong staged identity',
                       lambda t: edit_output(t, lambda s: edit_stage(s, identity='foreign'), domain), 'P01 staged lock or identity mismatch')
                reject(domain + ' unrelated staged statement',
                       lambda t: edit_output(t, lambda s: edit_stage(s, statement='select 1'), domain), 'P01 staged native write mismatch')
        for domain in gate.DOMAINS:
            reject(domain + ' coherently rehashed unchanged retry', lambda t, d=domain: edit_output(t, coherent_retry, d), 'Vacuous retry frame')
            reject(domain + ' unrelated-only retry', lambda t, d=domain: edit_output(t, lambda s: coherent_retry(s, True), d), 'Positive')
        def wrong_owner(t): t.find('.//t:UnitTest/t:TestMethod', gate.NS).set('className', 'Unrelated.Test')
        reject('wrong compiled class', wrong_owner, 'TRX compiled owner binding mismatch')
        def incomplete(t): t.find('.//t:Counters', gate.NS).set('notExecuted', '1')
        reject('skipped row', incomplete, 'Empty/skipped/failed/non-completed native selection')
        def empty(t): t.find('.//t:Counters', gate.NS).set('total', '0')
        reject('empty selection', empty, 'Empty/skipped/failed/non-completed native selection')
        check_record(tree, folder, provider, case)
    require(records, 'Empty native gate controls')
    source_spec = importlib.util.spec_from_file_location('response_source_controls', Path(__file__).with_name('provider_response_source_controls.py'))
    source_gate = importlib.util.module_from_spec(source_spec); source_spec.loader.exec_module(source_gate)
    source_head = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=gate.ROOT).decode().strip()
    source_status = subprocess.check_output(['git', 'status', '--porcelain=v1', '-z', '--untracked-files=all'], cwd=gate.ROOT)
    source_rows = gate.source_index()
    actual_git = source_gate.subprocess.check_output
    def same_tree_new_head(command, *args, **kwargs):
        return b'0000000000000000000000000000000000000001\n' if command == ['git', 'rev-parse', 'HEAD'] else actual_git(command, *args, **kwargs)
    with patch.object(source_gate.subprocess, 'check_output', side_effect=same_tree_new_head):
        try: source_gate.source_end(gate.ROOT, source_head, source_status, source_rows)
        except RuntimeError as error: require('Source control HEAD drift' in str(error), 'Wrong HEAD-drift rejection')
        else: raise RuntimeError('Changed same-tree HEAD accepted')
    source_gate.source_end(gate.ROOT, source_head, source_status, source_rows)
    commands = []
    gate.launch([sys.executable, '-B', '-c', 'print("joined-positive")'], 'child-positive', output, commands, timeout=10)
    try: gate.launch([sys.executable, '-B', '-c', 'raise SystemExit(7)'], 'child-nonzero', output, commands, timeout=10)
    except RuntimeError as error: require('Native command failed' in str(error), 'Wrong nonzero rejection')
    else: raise RuntimeError('Nonzero child accepted')
    require(commands[-1]['joined'] and commands[-1]['exit'] == 7, 'Nonzero child not joined')
    # A real owned child remains joinable even if the process-tree termination helper fails.
    active_helper = patch.object(gate.subprocess, 'run', side_effect=OSError('intentional tree cleanup failure')) if gate.os.name == 'nt' else patch.object(gate.os, 'killpg', side_effect=OSError('intentional tree cleanup failure'))
    with active_helper:
        try: gate.launch([sys.executable, '-B', '-c', 'import time; time.sleep(10)'], 'child-timeout-fallback', output, commands, timeout=0.1)
        except subprocess.TimeoutExpired: pass
        else: raise RuntimeError('Timeout accepted')
    require(commands[-1]['joined'] and commands[-1]['timedOut'] and commands[-1]['exit'] is not None, 'Timeout fallback failed to join')
    require(any('intentional tree cleanup failure' in e for e in commands[-1]['cleanupErrors']), 'Active OS tree helper failure was not exercised')
    optimized = subprocess.run([sys.executable, '-B', '-O', str(Path(gate.__file__)), '--help'], capture_output=True, timeout=10)
    require(optimized.returncode != 0 and b'Optimized Python is forbidden' in optimized.stderr, 'Optimized assertions accepted')
    result = {'status': 'Passed', 'inputs': inputs, 'nativeArtifactControls': records, 'launcherCommands': commands,
              'constructedSecondaryClassifiers': constructed_secondary,
              'changedSameTreeHeadRejected': True, 'headDriftRestoredPositive': True,
              'optimizedInterpreterRejected': True, 'limits': 'Altered native artifacts exercise gate rejection, not additional provider faults.'}
    (output / 'controls.json').write_bytes((json.dumps(result, indent=2) + '\n').encode())
    print(json.dumps({'status': 'Passed', 'artifactControls': len(records), 'nativeLauncherControls': len(commands)}))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--evidence', type=Path, action='append', required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    run_controls(args.evidence, args.output)
