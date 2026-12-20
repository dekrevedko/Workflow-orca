"""R07 raw-evidence checks promoted from the reviewed bounded phase tools."""
if not __debug__:
    raise RuntimeError('Qualification requires enabled assertions.')
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import base64, copy, hashlib, json, re, subprocess, uuid, xml.etree.ElementTree as E
from prepare_resource_management_probes import validate_invocation
from test_resource_settlement_qualification import ROOT, NS

def write_proof(path, value, read_only):
    expected = (json.dumps(value, indent=2) + '\n').encode('utf-8')
    if read_only:
        assert path.read_bytes() == expected, ('[R07.RetainedProofMismatch]', path)
    else:
        path.write_bytes(expected)


def verify_admission_and_age(directory, *, read_only=False):
    """Corroborate the independent B2 grant and Q-entry/parent-progress facts."""
    directory = Path(directory); summaries = []
    for provider in ['InMemory', 'PostgreSql', 'SqlServer']:
        tests = E.parse(directory / provider / 'native.trx').findall('.//t:UnitTestResult', NS)
        def facts(case):
            row = next(p for p in tests if p.get('testName').endswith('(schedule: ' + case + ')'))
            return [json.loads(line) for line in row.findtext('t:Output/t:StdOut', '', NS).splitlines() if line.startswith('{')]
        admission = facts('AdmissionVisibility')
        def one(phase):
            matches = [p for p in admission if p.get('phase') == phase]; assert len(matches) == 1, phase
            return matches[0]
        b1 = one('R07-native-B1-queued-zero'); b2 = one('R07-native-B2-reserved-before-W-acquisition'); active = one('R07-native-after-activation')
        observed = one('R07-independent-native-B2-proof'); proof, fact = observed['proof'], observed['fact']; owner = proof['Owner']
        assert (b1['get']['Status'], b2['get']['Status'], active['get']['Status']) == (0, 1, 2)
        assert b1['get']['Tickets'] == [] and len(b2['get']['Tickets']) == len(active['get']['Tickets']) == 2
        assert b1['W'] == b2['W'] == proof['WorkflowVersion'] == fact['WorkflowVersion']
        assert b1['G'] < proof['Position']['Version'] == fact['GovernanceVersion'] <= b2['G'] < active['G'] and active['W'] > b2['W']
        for field, key in [('InstanceId', 'InstanceId'), ('Generation', 'Generation'), ('ObligationId', 'ObligationId'),
                           ('FiberOccurrence', 'FiberOccurrence'), ('ScopeOccurrence', 'ScopeOccurrence'), ('ProtectionToken', 'LeaseProtectionToken')]:
            assert owner[field] == fact[key]
        assert proof['Position']['PartitionId'] == fact['PartitionId']
        def native_tickets(rows):
            return sorted((uuid.UUID(p['TicketId']).hex, p['PoolName'], p['Count'], p['ProviderGeneration'], p['ReviewDeadline'], p['ReviewMarked']) for p in rows)
        def public_tickets(rows):
            return sorted((uuid.UUID(p['TicketId']).hex, p['Pool'], p['Units'], p['ProviderGeneration'], p['ReviewDeadline'], p['ReviewMarked']) for p in rows)
        assert native_tickets(proof['Tickets']) == public_tickets(fact['Tickets']) == public_tickets(b2['get']['Tickets']) == public_tickets(active['get']['Tickets'])
        assert sorted((p['PoolName'], p['Count']) for p in observed['LeaseRequirements']) == [('X', 1), ('Y', 2)]
        for p in [b1, b2, active]:
            assert p['get']['ProtectionToken'] == owner['ProtectionToken'] and p['get']['InstanceId'] == owner['InstanceId'] and p['ownerCalls'] == 0
        for phase, read in [('R07-native-B1-queued-zero-raw-native', b1), ('R07-native-B2-reserved-before-W-acquisition-raw-native', b2), ('R07-native-after-activation-raw-native', active)]:
            raw = one(phase); assert raw['W'] == raw['checkpointW'] == read['W'] and raw['G'] == read['G'] and raw['OwnerCalls'] == 0
            workflow = json.loads(raw['workflow']); assert workflow['instanceId'] == owner['InstanceId']
            lease = [p for p in workflow['ownedObligations'] if p.get('protectionToken') == owner['ProtectionToken']]
            assert len(lease) == 1
            assert lease[0]['leasePhase'] == ('Held' if read is active else 'Queued'), '[R07.NativeAdmissionPhase]'
            tickets = lease[0]['leaseTickets']
            assert sorted(uuid.UUID(p['ticketId']).hex for p in tickets) == (sorted(uuid.UUID(p['TicketId']).hex for p in proof['Tickets']) if read is active else []), '[R07.NativeAdmissionTickets]'
        age = facts('QuarantineAge'); times = [p for p in age if p.get('phase') == 'R07-Q-time-native-discriminator']
        assert len(times) == 3 and {p['legacyMode'] for p in times} == {None, 'absent', 'explicit-null'}
        witnesses = [p for p in age if p.get('phase') == 'R07-first-Q-native-entry-witness']; assert len(witnesses) == 3
        parked = [v for v in age if v.get('phase') == 'R07-Q-unbound-parked']
        assert len(parked) == 1, '[R07.UnboundPark]'
        for p, witness in zip(times, witnesses):
            assert p['enteredAt'] == p['firstTime'] == '2030-01-01T00:00:30+00:00' and p['parentUpdatedAt'] == '2030-01-01T00:05:30+00:00'
            # The old writer arm adds a real VersionBinding park and a fixture-only
            # operator migration between the raw historical checkpoint and parent.
            parent_w = {None: 13, 'absent': 16, 'explicit-null': 14}
            assert p['entryW'] == 8 and p['parentW'] == parent_w[p['legacyMode']] and p['G'] == 6
            assert p['existingTime'] == p['coldTime'] == (p['enteredAt'] if p['legacyMode'] is None else None)
            assert (p['OwnerCalls'], p['RivalCalls'], p['LiveCalls'], p['MergeCalls'], p['AfterMergeCalls']) == (1, 0, 0, 1, 1)
            assert (witness['entryAt'], witness['entryW']) == (p['enteredAt'], p['entryW'])
            token, instance = witness['token'], witness['InstanceId']
            def selected(phase):
                candidates = [v for v in age if v.get('phase') == phase and
                    (v.get('get', {}).get('ProtectionToken') == token or ('workflow' in v and json.loads(v['workflow'])['instanceId'] == instance))]
                assert len(candidates) == 1, ('[R07.RawAgeObservation]', phase, token)
                return candidates[0]
            initial = selected('R07-Q-time-before-parent-progress')
            assert initial['get']['QuarantinedAt'] == p['firstTime'] and initial['W'] == p['entryW']
            for phase, expected_w, expected_at in [('R07-Q-time-before-parent-progress', p['entryW'], p['enteredAt']),
                ('R07-Q-time-after-parent-existing-root', p['parentW'], p['existingTime']),
                ('R07-Q-time-after-parent-cold-root', p['parentW'], p['coldTime'])]:
                view, raw = selected(phase), selected(phase + '-raw-native')
                assert view['get']['QuarantinedAt'] == expected_at and view['get']['Status'] == 5, '[R07.RawAgeGet]'
                assert raw['W'] == raw['checkpointW'] == view['W'] == expected_w and raw['G'] == view['G'] == p['G']
                obligations = [v for v in json.loads(raw['workflow'])['ownedObligations'] if v.get('protectionToken') == token]
                assert len(obligations) == 1 and obligations[0]['leasePhase'] == 'Quarantined'
                lease = obligations[0]; assert lease.get('leaseQuarantinedAt') == expected_at
                if expected_at is None:
                    assert 'leaseQuarantinedAt' not in lease
            if p['legacyMode'] is not None:
                legacy = selected('R07-Q-legacy-before-parent-' + p['legacyMode'])
                assert legacy['get']['QuarantinedAt'] is None and legacy['W'] == p['entryW'] + 1
                raw_legacy = selected('R07-Q-legacy-before-parent-' + p['legacyMode'] + '-raw-native')
                obligation = next(v for v in json.loads(raw_legacy['workflow'])['ownedObligations'] if v.get('protectionToken') == token)
                assert obligation.get('leaseQuarantinedAt') is None and ('leaseQuarantinedAt' in obligation) is (p['legacyMode'] == 'explicit-null')

            if p['legacyMode'] == 'absent':
                assert parked[0] == dict(phase='R07-Q-unbound-parked', InstanceId=instance, checkpointW=9, W=10,
                    reason='VersionBinding', OwnerCalls=1, LiveCalls=0, MergeCalls=0, AfterMergeCalls=0), '[R07.UnboundPark]'
                rebound = selected('R07-Q-rebound-before-parent-raw-native')
                assert rebound['W'] == rebound['checkpointW'] == 11 and rebound['G'] == p['G'], '[R07.ReboundHead]'
                original = json.loads(selected('R07-Q-time-before-parent-progress-raw-native')['workflow'])
                lease, = original['ownedObligations']
                assert lease['protectionToken'] == token and lease.pop('leaseQuarantinedAt') == p['enteredAt']
                assert json.loads(rebound['workflow']) == original, '[R07.ExactRebound]'
                for phase in ['R07-Q-time-after-parent-existing-root', 'R07-Q-time-after-parent-cold-root']:
                    parent = json.loads(selected(phase + '-raw-native')['workflow'])
                    assert parent['planBinding'] == original['planBinding'], '[R07.ReboundParentBinding]'

        summaries.append({'provider': provider, 'independentB2': proof['Position'], 'workflowBeforeG': proof['WorkflowVersion'], 'ageDiscriminators': times})
    write_proof(directory / 'admission-age-proofs.json', summaries, read_only)
    return summaries

# Origin: R07-legacy-single-copy-check-proofs.py; only paths and enclosing function scopes adapted.
def verify_legacy(directory, builds, *, read_only=False):
    r = ROOT; out = Path(directory); ns = n = NS; results = []; proof = []; sha = lambda p: hashlib.sha256(p.read_bytes()).hexdigest()
    result = []; shared = {}
    def payload(head):
        raw = base64.b64decode(head['payload']); assert hashlib.sha256(raw).hexdigest() == head['Checksum']
        assert head['Version'] == head['Sequence'] and head['FormatId'] == 'orcacore-resource-governance-v1'
        return json.loads(raw)
    for provider in ['InMemory', 'PostgreSql', 'SqlServer']:
        cell = out / provider; tree = E.parse(cell / 'native.trx'); legacy = next(row for row in tree.findall('.//t:UnitTestResult', ns) if 'LegacyResizeReplay' in row.get('testName'))
        proof = [json.loads(line) for line in legacy.findtext('t:Output/t:StdOut', '', ns).splitlines() if line.startswith('{')]
        complete = [p for p in proof if p.get('phase') == 'R07-legacy-scenario-complete']; assert len(complete) == 9
        expected_scenarios = {'latest-unmarked', 'latest-marked', 'same-pool', 'other-pool', 'non-resize', 'mixed-null', 'modern-null', 'modern-malformed', 'modern-saved'}
        assert len({p['scenario'] for p in complete}) == 9 and {p['scenario'] for p in complete} == expected_scenarios
        assert len({p['head']['PartitionId'] for p in complete}) == 9
        scenarios_by_partition = {p['head']['PartitionId']: p['scenario'] for p in complete}
        old_marks = [p for p in proof if p.get('phase') == 'R07-legacy-native-old-mark']; assert len(old_marks) == 2
        assert {scenarios_by_partition[p['head']['PartitionId']] for p in old_marks} == {'latest-marked', 'non-resize'}
        for mark in old_marks:
            raw = payload(mark['head']); assert raw['Operation'] == 'tickets-review-marked'
            assert raw['State']['Tickets'] and all(t['ReviewMarked'] for t in raw['State']['Tickets'])
        writers = [p for p in proof if p.get('phase') == 'R07-actual-old-resize-writer']; assert len(writers) == 9
        assert (cell / 'loaded-pe-identities.exit').read_text().strip() == '0'
        staged = {p['path']: p for p in json.loads((cell / 'loaded-pe-identities.json').read_text())}
        project = {'InMemory': 'OrcaCore.ProviderCertification', 'PostgreSql': 'OrcaCore.Providers.PostgreSql.Tests', 'SqlServer': 'OrcaCore.Providers.SqlServer.Tests'}[provider]
        release = ROOT / 'tests' / project / 'bin/Release/net10.0'
        expected_contracts = {
            'OrcaCore.Runtime.Protocol.ResourceGovernance.DurableResourcePoolResizeResult': 'OrcaCore.Runtime.Protocol.dll',
            'OrcaCore.Provider.Abstractions.ResourceGovernance.IDurableResourceGovernanceStore': 'OrcaCore.Provider.Abstractions.dll',
            'OrcaCore.Hosting.ResourceLeases.IDurableResourcePoolManagement': 'OrcaCore.Durable.Hosting.dll'}
        for writer in writers:
            assert len(writer['sharedContracts']) == 3 and {p['type'] for p in writer['sharedContracts']} == set(expected_contracts), '[R07.SharedContracts]'
            assert all(Path(p['Location']).resolve() == (release / expected_contracts[p['type']]).resolve() for p in writer['sharedContracts'])
            assert len(writer['isolatedAssemblies']) == 2
            assert {Path(p['Location']).resolve() for p in writer['isolatedAssemblies']} == \
                {Path(p['path']).resolve() for p in builds['historical']['resize']['assemblies']}
            for actual in writer['isolatedAssemblies']:
                expected = next(a for a in builds['historical']['resize']['assemblies'] if Path(a['path']).resolve() == Path(actual['Location']).resolve())
                assert actual['mvid'] == expected['mvid'] and actual['sha256'] == expected['sha256'] == sha(Path(expected['path']))
            for actual in writer['sharedContracts']:
                expected = staged[actual['Location']]
                assert (expected['sha256'], expected['mvid']) == (actual['sha256'], actual['mvid']); shared[actual['Location']] = actual
        calls = [p for p in proof if p.get('phase') == 'R07-legacy-public-call']; assert len(calls) == len({(p['scenario'], p['label']) for p in calls}) == 92, '[R07.UniqueLegacyCalls]'
        expected_calls = {(scenario, prefix + suffix) for scenario in expected_scenarios for prefix in ['warm-', 'cold-'] for suffix in (['A'] if scenario == 'modern-malformed' else ['A', 'Get', 'List', 'Conflict-Y', 'Conflict-X'])}
        expected_calls |= {(scenario, label) for scenario in ['same-pool', 'other-pool', 'non-resize', 'mixed-null', 'modern-null'] for label in ['warm-A-after-fresh', 'warm-Conflict-after-fresh']}
        assert {(p['scenario'], p['label']) for p in calls} == expected_calls, '[R07.RequiredLegacyCalls]'
        def current_snapshot(state, pool):
            tickets = [t for t in state['Tickets'] if t['PoolName'] == pool['Name']]
            deadlines = [t['ReviewDeadline'] for t in tickets if t['ReviewDeadline'] is not None]
            units = sum(t['Units'] for t in tickets)
            return {'Name': pool['Name'], 'ConfiguredCapacity': pool['CurrentCapacity'], 'ReservedUnits': units,
                'ResizeDebt': max(0, units - pool['CurrentCapacity']),
                'QueuedRequestCount': sum(any(r['PoolName'] == pool['Name'] for r in w['Requirements']) for w in state['Waiters']),
                'OldestReviewDeadline': min(deadlines) if deadlines else None}
        for call in calls:
            assert scenarios_by_partition[call['head']['PartitionId']] == call['scenario'], '[R07.LegacyScenarioPartition]'
            state = payload(call['head']); assert call['appendDelta'] == call['historyDelta'] == 0 and call['reads']
            for read in call['reads']:
                assert read['Requested'] == read['Returned'] == call['head']['PartitionId']
                assert (read['Version'], read['Sequence'], read['Format'], read['Checksum'], read['PayloadSha256']) == \
                    (call['head']['Version'], call['head']['Sequence'], call['head']['FormatId'], call['head']['Checksum'], call['head']['Checksum'])
            accounting = state['State']; label = call['label']
            if label.endswith('-Get') or label.endswith('-List'):
                snapshots = [current_snapshot(accounting, pool) for pool in sorted(accounting['Pools'], key=lambda p: p['Name'])]
                expected_result = next(v for v in snapshots if v['Name'] == 'Y') if label.endswith('-Get') else snapshots
                assert call['errorType'] is None and call['result'] == expected_result, '[R07.LegacyCurrentRead]'
            elif 'Conflict' in label:
                binding = next(v for v in accounting['ResizeOperations'] if v['OperationId'] == 'legacy-A')
                expected_result = {'OperationId': 'legacy-A', 'RecordedPool': binding['PoolName'], 'RecordedCapacity': binding['Capacity'],
                    'AttemptedPool': 'Y' if label.endswith('-Y') else 'X', 'AttemptedCapacity': 2 if label.endswith('-Y') else 1}
                assert call['errorType'] is None and call['result'] == expected_result, '[R07.LegacyConflict]'
            elif label == 'warm-A-after-fresh':
                assert call['result'] is None and call['errorType'] == 'System.InvalidOperationException'
                assert call['Message'] == "The original response for legacy resource pool resize operation 'legacy-A' is unavailable in the latest committed state."
        old_writes = [p for p in proof if p.get('phase') == 'R07-legacy-native-old-write']; assert len(old_writes) == 8
        expected_writes = {(scenario, 'legacy-A') for scenario in ['latest-unmarked', 'latest-marked', 'same-pool', 'other-pool', 'non-resize', 'mixed-null']} | {(scenario, 'legacy-B') for scenario in ['same-pool', 'other-pool']}
        assert {(scenarios_by_partition[p['head']['PartitionId']], p['id']) for p in old_writes} == expected_writes, '[R07.UniqueLegacyWrites]'
        for write in old_writes:
            state = payload(write['head'])['State']; binding = state['ResizeOperations'][-1]; assert 'Snapshot' not in binding
            assert write['result']['OperationId'] == binding['OperationId'] == write['id'] and write['result']['Pool'] == binding['PoolName']
            tickets = [t for t in state['Tickets'] if t['PoolName'] == binding['PoolName']]
            marked = [t['ReviewDeadline'] for t in tickets if t['ReviewMarked'] and t['ReviewDeadline'] is not None]
            reserved = sum(t['Units'] for t in tickets)
            snapshot = {'Name': binding['PoolName'], 'ConfiguredCapacity': binding['Capacity'], 'ReservedUnits': reserved,
                'ResizeDebt': max(0, reserved - binding['Capacity']),
                'QueuedRequestCount': sum(any(q['PoolName'] == binding['PoolName'] for q in w['Requirements']) for w in state['Waiters']),
                'OldestReviewDeadline': min(marked) if marked else None}
            assert write['result']['Capacity'] == binding['Capacity'] and write['result']['Snapshot'] == snapshot
        for done in complete:
            mode = done['scenario']; a = done['expectedA']; calls_a = [p for p in calls if p['scenario'] == mode and p['label'] in ['warm-A', 'cold-A']]; assert len(calls_a) == 2 and {p['label'] for p in calls_a} == {'warm-A', 'cold-A'}
            assert done['OwnerCalls'] == done['RivalCalls'] == 0
            if mode in ['latest-unmarked', 'latest-marked', 'modern-saved']:
                assert all(p['result'] == a and p['errorType'] is None for p in calls_a)
            else:
                assert all(p['result'] is None and p['errorType'] == 'System.InvalidOperationException' for p in calls_a)
                expected = 'A governance state contains malformed resource accounting.' if mode == 'modern-malformed' else \
                    "The original response for legacy resource pool resize operation 'legacy-A' is unavailable in the latest committed state."
                assert all(p['Message'] == expected for p in calls_a)
            state = payload(calls_a[0]['head'])['State']
            if mode == 'latest-marked':
                tickets = [p for p in state['Tickets'] if p['PoolName'] == 'Y']; assert len(tickets) == 2 and all(p['ReviewMarked'] for p in tickets)
                deadlines = sorted({p['ReviewDeadline'] for p in tickets}); assert len(deadlines) == 2
                assert a['Snapshot']['OldestReviewDeadline'] == deadlines[0] != deadlines[1]
            if mode == 'latest-unmarked':
                assert a['Snapshot']['OldestReviewDeadline'] is None and all(not p['ReviewMarked'] for p in state['Tickets'])
            if mode == 'non-resize':
                assert payload(calls_a[0]['head'])['Operation'] == 'tickets-review-marked'
                assert state['ResizeOperations'][-1]['OperationId'] == 'legacy-A' and 'Snapshot' not in state['ResizeOperations'][-1]
            if mode == 'other-pool':
                assert state['ResizeOperations'][-1]['PoolName'] == 'X' and state['ResizeOperations'][-1]['Capacity'] == 1
            if mode in ['mixed-null', 'modern-null']:
                assert 'Snapshot' in state['ResizeOperations'][0] and state['ResizeOperations'][0]['Snapshot'] is None
            if mode == 'modern-saved':
                assert state['ResizeOperations'][0]['Snapshot'] == a['Snapshot']
                assert done['current']['ConfiguredCapacity'] == done['current']['ReservedUnits'] == 3 and a['Snapshot']['ReservedUnits'] == 2
        age = next(row for row in tree.findall('.//t:UnitTestResult', ns) if 'QuarantineAge' in row.get('testName'))
        age_rows = [json.loads(line) for line in age.findtext('t:Output/t:StdOut', '', ns).splitlines() if line.startswith('{')]
        chain = next(p for p in age_rows if p.get('phase') == 'R07-actual-old-writer-native-parent-chain')
        entry = next(p for p in age_rows if p.get('phase') == 'R07-first-Q-native-entry-witness' and p['token'] == chain['token'])
        before = next(p for p in age_rows if p.get('phase') == 'R07-Q-time-before-parent-progress-raw-native' and json.loads(p['workflow'])['instanceId'] == chain['Owner'])
        after = next(p for p in age_rows if p.get('phase') == 'R07-Q-legacy-before-parent-absent-raw-native')
        assert before['W'] == before['checkpointW'] == entry['entryW'] == chain['W'] and after['W'] == after['checkpointW'] == chain['W'] + 1
        native = {**chain, 'entryAt': entry['entryAt'], 'outputW': after['W'], 'inputSha256': hashlib.sha256(before['workflow'].encode()).hexdigest(),
            'outputSha256': hashlib.sha256(after['workflow'].encode()).hexdigest()}
        directory = Path(chain['directory']); assert directory.resolve().is_relative_to((cell / 'old-worker').resolve()) and directory.name.startswith('old-protocol-'), '[R07.ProviderWorkerCell]'
        assert (directory / 'new-Q.json').read_bytes() == before['workflow'].encode()
        assert (directory / 'old-rewritten-Q.json').read_bytes() == after['workflow'].encode()
        write_proof(directory / 'expected-native.json', native, read_only)
        age_proof = validate_invocation(directory, builds, 'OldProtocol', expected_native=native)
        result.append({'provider': provider, 'innerLegacyScenarios': 9, 'oldResizeWrites': 8, 'oldMarkWrites': len(old_marks), 'publicNonmutatingCalls': len(calls), 'ageWorker': age_proof})
    write_proof(out / 'legacy-proof-results.json', {'providers': result,
        'sharedContractPeIdentities': len(shared), 'scope': 'independent bounded candidate raw proof check; no current-pins/clean/full-R07 claim'}, read_only)
    print('Three native providers: 8 actual old resize writes,9 scenarios,92 nonmutating calls each; Age W8 to W9 and trusted PE identities', flush=True)
    return result


# Origin: R07-latest-readcut-check-proofs.py; only paths and enclosing function scopes adapted.
def verify_latest_read_cut(directory):
    r = ROOT; out = Path(directory); ns = n = NS; results = []; proof = []; sha = lambda p: hashlib.sha256(p.read_bytes()).hexdigest()
    for provider in ['InMemory','PostgreSql','SqlServer']:
     d=out/provider;t=E.parse(d/'native.trx');tests=t.findall('.//t:UnitTestResult',ns)
     def read(case):
      row=next(q for q in tests if q.get('testName').endswith('(schedule: '+case+')'))
      lines=row.findtext('t:Output/t:StdOut','',ns).splitlines();return [(line,json.loads(line)) for line in lines if line.startswith('{')]
     latest=read('LatestHead');valid=[o for _,o in latest if o.get('phase')=='R07-valid-latest-public-call'];invalid=[o for _,o in latest if o.get('phase')=='R07-invalid-latest-public-call']
     assert len(valid)==10 and len(invalid)==36
     assert len({(o['shape'],o['regime'],o['method']) for o in invalid})==36
     assert {o['regime'] for o in invalid}=={'warm','cold'}
     for o in valid+invalid:
      assert o['observations'] and o['HistoryReads']==o['AppendAttempts']==0
      assert all(q['Version']==q['Sequence']==o['Version'] and q['Checksum']==q['PayloadSha256'] for q in o['observations'])
     for o in invalid:assert o['errorType']=='System.InvalidOperationException' and o['Message']
     by={o['label']:o for o in valid}
     assert by['Get']['result']['ConfiguredCapacity']==3 and by['Get']['result']['ResizeDebt']==0
     assert by['ReplayA']['result']['Snapshot']['ConfiguredCapacity']==1 and by['ReplayA']['result']['Snapshot']['ResizeDebt']==1
     assert (by['ConflictA']['result']['RecordedCapacity'],by['ConflictA']['result']['AttemptedCapacity'])==(1,2)
     cut=read('ReadCut');frames={};endpoints=[]
     for line,o in cut:
      if o.get('phase')!='R07-read-cut-native-frame':continue
      endpoints.append((o['label'],o['hash']))
      if 'frame' in o:
       start=line.index('"frame":')+len('"frame":');_,stop=json.JSONDecoder().raw_decode(line[start:]);raw=line[start:start+stop].encode()
       assert hashlib.sha256(raw).hexdigest()==o['hash'];frames[o['hash']]=o['frame']
      else:assert o['frameRef']==o['hash'] and o['hash'] in frames
     assert [label for label,_ in endpoints]==['pre-query','both-gates','postwriter','queries-complete']
     assert len(frames)==2 and endpoints[0][1]==endpoints[1][1] and endpoints[2][1]==endpoints[3][1] and endpoints[0][1]!=endpoints[2][1]
     before=frames[endpoints[0][1]];after=frames[endpoints[2][1]]
     assert after['G']['Version']==before['G']['Version']+1
     assert before['B']==after['B'] and before['historyB']==after['historyB'] and before['A']!=after['A']
     assert all(k in before['A'] and k in after['A'] for k in ['Payload','RuntimeState','Status','StreamVersion'])
     assert all(q['type'] and q['data']['EventId'] for f in frames.values() for q in f['historyA']+f['historyB'])
     summary=next(o for _,o in cut if o.get('phase')=='R07-read-cut-complete');assert all(v==0 for v in summary['queryWrites'])
     assert summary['freshA']['Status']==summary['get']['Status']==summary['listed']['Status']==8
     assert all(not q['ReviewMarked'] for q in summary['freshA']['Tickets'])
     assert summary['freshB']['Status']==1 and len(summary['freshB']['Tickets'])==2
     bproof=[o for o in summary['bObservations'] if o.get('kind')=='reservation'];assert bproof and all(o['value']['result'] is not None for o in bproof)
     assert all(o['value']['owner']['ProtectionToken']==summary['freshB']['ProtectionToken'] for o in bproof)
     (d/'latest-readcut-proofs.json').write_text(json.dumps({'latest':valid+invalid,'readCut':summary,'nativeFrames':frames,'endpoints':endpoints},indent=2)+'\n',newline='\n')
     results.append({'provider':provider,'validLatestCalls':len(valid),'invalidLatestCalls':len(invalid),'rawNativeFrames':len(frames),'nativeFrameEndpoints':endpoints,'ownBProofReads':len(bproof)})
     print(provider,'warm/cold36 errors, 10 fresh valid calls, exact native4endpoints/2frames, own B proof validated',flush=True)
    (out/'latest-readcut-proof-results.json').write_text(json.dumps(results,indent=2)+'\n',newline='\n')


# Origin: R07-detached-final-check-proofs.py; only paths and enclosing function scopes adapted.
def verify_detached(directory):
    r = ROOT; base = Path(directory); ns = n = NS; results = []; proof = []; sha = lambda p: hashlib.sha256(p.read_bytes()).hexdigest()
    def native(rows):return sorted((uuid.UUID(t['TicketId']).hex,t['PoolName'],t['Count'],t['ProviderGeneration'],t['ReviewDeadline'],t['ReviewMarked']) for t in rows)
    def public(rows):return sorted((uuid.UUID(t['TicketId']).hex,t['Pool'],t['Units'],t['ProviderGeneration'],t['ReviewDeadline'],t['ReviewMarked']) for t in rows)
    for path in sorted(base.glob('*/native.trx')):
     for result in E.parse(path).findall('.//t:UnitTestResult',n):
      name=result.get('testName')
      if not any('schedule: '+case+')' in name for case in ['QuarantinePartial','QuarantineEmpty']):continue
      assert result.get('outcome')=='Passed';facts=[]
      for s in result.findtext('t:Output/t:StdOut','',n).splitlines():
       try:q=json.loads(s.strip())
       except (ValueError,TypeError):continue
       if isinstance(q,dict) and 'phase' in q:facts.append(q)
      def one(phase):
       rows=[x for x in facts if x['phase']==phase];assert len(rows)==1,(name,phase,len(rows));return rows[0]
      origin=one('R07-Q-mark-sources-before-query');marked=origin['currentG'];unmarked=origin['originalW'];assert len(marked)==len(unmarked)==2;assert all(not t['ReviewMarked'] for t in unmarked)
      before=one('R07-detached-before-G-release');gap=one('R07-detached-G-released-W-still-Q');complete=one('R07-complete-Q-cache-receipt-only-X-mark');bad=one('R07-Q-malformed-full-receipt-cannot-enrich');legacy=one('R07-complete-known-cache-unavailable-original');settled=one('R07-detached-confirmed-Released-Get-only')
      for row in [before,gap,complete]:assert public(row['get']['Tickets'])==native(marked) and row['get']['Status']==5 and row['get']['AcceptedConfirmationId'] is None
      for row in [legacy,bad]:assert public(row['get']['Tickets'])==native(unmarked) and row['get']['Status']==5 and row['get']['AcceptedConfirmationId'] is None
      assert (before['W'],before['G'],gap['W'],gap['G'],complete['W'],complete['G'],settled['W'],settled['G'])==(7,7,7,8,8,8,9,8)
      flanks=[x for x in facts if x['phase']=='R07-unavailable-original-native-query-flank'];assert len(flanks)==6
      assert {(x['cut'],x['variant']) for x in flanks}=={(c,v) for c in ['before-native-G-release','after-native-G-release-with-genuine-receipt'] for v in ['missing-prefix','duplicate-acquisition','provider-io']}
      for row in flanks:
       assert row['emitted'] is False and row['afterGetReads']==row['beforeReads']+1 and row['afterEnumerationReads']==row['beforeReads']+2
       expected='R07 controlled selected history I/O failure.' if row['variant']=='provider-io' else 'A resource lease diagnostic has incomplete original grant evidence.'
       assert row['getError']==row['enumerationError']==expected
      transfer=one('R07-Q-receipt-mark-source-after-native-transfer');receipt=transfer['released'];rival=transfer['rival'];assert native(receipt['ReleasedTickets'])==native(marked)
      assert len(rival)==len({t['TicketId'] for t in rival})==2 and {t['PoolName'] for t in rival}=={'X','Y'} and not ({t['TicketId'] for t in rival}&{t['TicketId'] for t in unmarked})
      for t in rival:
       original=next(o for o in unmarked if o['PoolName']==t['PoolName']);assert t['Count']==original['Count'] and t['ProviderGeneration']==original['ProviderGeneration']+1
      assert public(settled['get']['Tickets'])==native(marked) and settled['get']['Status']==6 and settled['get']['AcceptedConfirmationId']==receipt['ConfirmationId']
      assert not any(x['ProtectionToken']==settled['get']['ProtectionToken'] for x in settled['outstanding'])
      for row in [before,gap,complete,bad,legacy,settled]:assert row['ownerCalls']==0
      assert len([x for x in facts if x['phase']=='R07-controlled-receipt-observation'])==2
      old=one('R07-controlled-retained-earlier-G-sample');assert (old['sampleG'],old['currentG'])==(7,8)
      one('R07-detached-all-current-assertions-complete')
      proof.append({'provider':path.parent.name,'name':name,'trxSha256':hashlib.sha256(path.read_bytes()).hexdigest(),'ordinaryWGCuts':[[7,7],[7,8],[8,8],[9,8]],'unavailableQueryFlanks':6,'receiptNegativeObservations':2,'fullOriginalGroup':native(unmarked),'validatedMarkedGroup':native(marked),'winner':receipt['ConfirmationId']})
    assert len(proof)==6
    (base/'detached-query-proofs.json').write_text(json.dumps(proof,indent=2)+'\n',newline='\n');print('Validated six detached rows:36 unavailable/I-O flanks,12 rejected receipt observations, and exact membership/mark/W-G/winner cuts')

    split_proofs=[]
    for path in sorted(base.glob('*/native.trx')):
     for result in E.parse(path).findall('.//t:UnitTestResult',n):
      if 'schedule: QuarantineSplitCache)' not in result.get('testName'):continue
      assert result.get('outcome')=='Passed';facts=[]
      for line in result.findtext('t:Output/t:StdOut','',n).splitlines():
       try:q=json.loads(line.strip())
       except (ValueError,TypeError):continue
       if isinstance(q,dict):facts.append(q)
      shown=[x for x in facts if x.get('phase')=='R07-unmarked-native-Q-split-cache'];observed=[x for x in facts if x.get('phase')=='R07-split-cache-native-unmarked-no-receipt'];assert len(shown)==len(observed)==1
      shown=shown[0];observed=observed[0];cache=shown['split']['LeaseTickets'];assert len(cache)==len({uuid.UUID(x['TicketId']).hex for x in cache})==3
      assert sorted((x['PoolName'],x['Units']) for x in cache)==[('X',1),('Y',1),('Y',1)] and not any(x['ReviewMarked'] for x in cache)
      assert native(shown['actualG'])==native(shown['originalW']) and shown['receipt'] is False and public(observed['get']['Tickets'])==native(shown['originalW'])
      assert (observed['W'],observed['G'],observed['get']['Status'])==(7,6,5) and observed['get']['AcceptedConfirmationId'] is None
      assert observed['historyReads']=={'beforeHistory':0,'afterGetHistory':1,'afterOutstandingHistory':2} and observed['ownerCalls']==0
      split_proofs.append({'provider':path.parent.name,'name':result.get('testName'),'trxSha256':hashlib.sha256(path.read_bytes()).hexdigest(),'cachePoolsAndUnits':[('X',1),('Y',1),('Y',1)],'nativeW':7,'nativeG':6,'originalGroup':native(shown['originalW']),'publicGroup':public(observed['get']['Tickets'])})
    assert len(split_proofs)==3
    (base/'split-query-proofs.json').write_text(json.dumps(split_proofs,indent=2)+'\n',newline='\n');print('Validated all three native unmarked/no-receipt split-cache positives')


# Origin: R07-integrity-check-proofs.py; only paths and enclosing function scopes adapted.
def verify_integrity(directory):
    r = ROOT; base = Path(directory); ns = n = NS; results = []; proof = []; sha = lambda p: hashlib.sha256(p.read_bytes()).hexdigest()
    fields={'Id':'TicketId','Pool':'PoolName','AcquiredAt':'AcquiredAt','ExpiresAt':'ExpiresAt','Deadline':'ReviewDeadline','Units':'Count','Generation':'ProviderGeneration','Fiber':'FiberId','Scope':'ScopeId','Holder':'HolderKey','Instance':'HolderInstanceId'}
    for p in sorted(base.glob('*/native.trx')):
     for row in E.parse(p).findall('.//t:UnitTestResult',n):
      if 'schedule: IntegrityViews)' not in row.get('testName'):continue
      assert row.get('outcome')=='Passed';facts=[]
      for line in row.findtext('t:Output/t:StdOut','',n).splitlines():
       try:q=json.loads(line.strip())
       except (ValueError,TypeError):continue
       if isinstance(q,dict):facts.append(q)
      def one(phase):
       selected=[x for x in facts if x.get('phase')==phase];assert len(selected)==1,(p,phase,len(selected));return selected[0]
      order=one('R07-integrity-native-eligible-order');assert order['earlier']['InstanceId']<order['damagedTarget']['InstanceId'];assert order['intact'][0]['ProtectionToken']==order['earlier']['ProtectionToken']
      observed=[x for x in facts if x.get('phase')=='R07-unsupported-phase-public-observation'];restored=[x for x in facts if x.get('phase')=='R07-integrity-canonical-native-restore'];assert len(observed)==len(restored)==6
      assert {x['injectedPhase'] for x in observed}=={'FuturePhase',None,'0','2','999','held'}
      for q in observed:
       assert q['getError']==q['enumerationError']=='A resource lease diagnostic has an unsupported phase.' and q['emitted'] is False and q['returned'] is None and q['G']==6
       assert all(q[k]==0 for k in ['beforeReads','afterGetReads','afterEnumerationReads','afterUnknownReads']);r=next(x for x in restored if x['injectedPhase']==q['injectedPhase']);assert r['beforeRestore']==q['W'] and r['afterRestore']==q['W']+1
      assert len({q['payloadSha256'] for q in restored})==1
      views=[x for x in facts if x.get('phase')=='R07-foreign-current-ticket-consumed'];assert len(views)==11 and {x['field'] for x in views}==set(fields)
      for q in views:
       assert q['PoolSampleReads']==2 and q['originalY']['ReviewMarked'] is False and q['foreign']['ReviewMarked'] is True
       changed={k for k in q['originalY'] if q['originalY'][k]!=q['foreign'][k]};assert changed=={fields[q['field']],'ReviewMarked'},(q['field'],changed)
       snapshot=one('R07-foreign-current-ticket-'+q['field']);tickets=snapshot['get']['Tickets'];assert [(t['Pool'],t['ReviewMarked']) for t in tickets]==[('X',True),('Y',False)]
       assert {uuid.UUID(t['TicketId']).hex for t in tickets}=={uuid.UUID(t['TicketId']).hex for t in snapshot['original']} and snapshot['ownerCalls']==0
      lost=one('R07-real-ownership-loss-original-group');assert lost['get']['Status']==8 and lost['get']['AcceptedConfirmationId'] is None and lost['ownerCalls']==0 and lost['G']==8
      assert {uuid.UUID(t['TicketId']).hex for t in lost['get']['Tickets']}=={uuid.UUID(t['TicketId']).hex for t in lost['original']}
      rival=[x for x in lost['outstanding'] if x['ProtectionToken']!=lost['get']['ProtectionToken']];assert len(rival)==1 and rival[0]['Status']==1 and len(rival[0]['Tickets'])==2
      proof.append({'provider':p.parent.name,'name':row.get('testName'),'trxSha256':hashlib.sha256(p.read_bytes()).hexdigest(),'phaseProbes':6,'nativeRestores':6,'foreignViews':11,'observedViewLookups':22,'lostStatus':8,'rivalPendingStatus':1,'restoredPayloadSha256':restored[0]['payloadSha256']})
    assert len(proof)==3
    (base/'integrity-query-proofs.json').write_text(json.dumps(proof,indent=2)+'\n',newline='\n');print('Verified18 phase failures/restores,33 immutable-ticket views/66 lookups,3 real loss queries and rival PendingCommit groups')


# Origin: R07-retry-hosted-check-proofs.py; only paths and enclosing function scopes adapted.
def verify_retry_hosted(directory, *, read_only=False):
    r = ROOT; out = Path(directory); ns = n = NS; results = []; proof = []; sha = lambda p: hashlib.sha256(p.read_bytes()).hexdigest()
    for provider in ['InMemory','PostgreSql','SqlServer']:
     d=out/provider;t=E.parse(d/'native.trx');o=next(json.loads(line) for line in next(row for row in t.findall('.//t:UnitTestResult',ns) if '.ExhaustedResizeLeavesNoMutationAndSameOperationCanBeRetried' in row.get('testName')).findtext('t:Output/t:StdOut','',ns).splitlines() if line.startswith('{') and json.loads(line).get('phase')=='R07-native-exhausted-retry')
     decoded={}
     for stage in ['initial','exhausted','afterApplied','final']:
      frame=o[stage];data=base64.b64decode(frame['payload']);assert hashlib.sha256(data).hexdigest()==frame['Checksum'];decoded[stage]=json.loads(data)['State']
     start = o['initialVersion']; attempts = o['attempts']
     assert len(attempts) == 32, '[R07.ExactNativeRetryAttempts]'
     for index, attempt in enumerate(attempts):
      assert (attempt['Expected'], attempt['CompetingVersion'], attempt['ActualConflict'], attempt['CompetingOperation']) == (start + index, start + index + 1, start + index + 1, 'rival-' + str(index)), '[R07.NativeRetryCAS]'
      assert re.fullmatch('[0-9a-f]{64}', attempt['CompetingChecksum'])
     assert len({a['CompetingChecksum'] for a in attempts}) == 32
     assert o['initial']['Sequence'] == start and o['exhausted']['Version'] == start + 32 and o['afterApplied']['Version'] == o['final']['Version'] == start + 33
     assert attempts[-1]['CompetingChecksum'] == o['exhausted']['Checksum']
     assert [v['OperationId'] for v in decoded['exhausted']['ResizeOperations']] == ['rival-' + str(i) for i in range(32)]
     assert [(v['PoolName'], v['Capacity']) for v in decoded['exhausted']['ResizeOperations']] == [('cache', i + 2) for i in range(32)]
     assert decoded['initial']['Tickets']==decoded['exhausted']['Tickets'] and decoded['initial']['Waiters']==decoded['exhausted']['Waiters']
     assert decoded['afterApplied']==decoded['final'] and o['afterApplied']['payload']==o['final']['payload']
     assert len(decoded['exhausted']['ResizeOperations'])==32 and all(q['OperationId']!='victim' for q in decoded['exhausted']['ResizeOperations'])
     assert len([q for q in decoded['final']['ResizeOperations'] if q['OperationId']=='victim'])==1
     assert o['applied']==o['replay'] and (o['conflict']['RecordedCapacity'],o['conflict']['AttemptedCapacity'])==(2,3)
     assert o['originalTarget']==o['persisted'] and not o['promoted']['QueuedWaiters'] and len(o['promoted']['HeldTickets'])==2
     write_proof(d/'proof.json', o, read_only);results.append({'provider':provider,'realConflicts':len(o['attempts']),'initialVersion':o['initialVersion'],'finalVersion':o['final']['Version']})
    t=E.parse(out/'Hosting/native.trx');host=[]; modes=set()
    for row in [q for q in t.findall('.//t:UnitTestResult',ns) if '.OperationalSweep_FailurePacing(' in q.get('testName')]:
     o=next(json.loads(line) for line in row.findtext('t:Output/t:StdOut','',ns).splitlines() if line.startswith('{') and json.loads(line).get('phase')=='R07-hosted-pacing-result');cancel=o['stopDuringDelay'];obs=o['observations']
     assert type(cancel) is bool and row.get('testName').endswith('(stopDuringDelay: ' + str(cancel) + ')') and cancel not in modes, '[R07.HostedNamedMode]'
     modes.add(cancel)
     expected_timers = [{'Id': 1, 'At': '2030-01-01T00:00:00+00:00', 'Due': '00:00:05', 'Period': '-00:00:00.0010000', 'Fired': 0 if cancel else 1, 'Disposed': 1}]
     if not cancel: expected_timers.append({'Id': 2, 'At': '2030-01-01T00:00:05+00:00', 'Due': '00:00:20', 'Period': '00:00:20', 'Fired': 1, 'Disposed': 1})
     assert o['timers'] == expected_timers, '[R07.HostedTimerSchedule]'
     unmarked = [v['value'] for v in obs if v['kind'] == 'native-unmarked-frame']
     labels = {'failure-delay-installed', 'stopped-delay-no-late-work'} if cancel else {'failure-delay-installed', 'before-backoff-due', 'backoff-ended-periodic-installed', 'before-first-periodic-due'}
     assert len(unmarked) == len(labels) and {v['label'] for v in unmarked} == labels
     assert len({(v['Version'], v['Checksum'], v['payload']) for v in unmarked}) == 1
     initial = json.loads(base64.b64decode(unmarked[0]['payload']))['State']
     assert len(initial['Tickets']) == len(initial['Waiters']) == 1 and initial['ExpiredTickets'] == []
     assert initial['Tickets'][0]['ReviewMarked'] is False and initial['Tickets'][0]['HolderKey'] == 'owner' and initial['Waiters'][0]['HolderKey'] == 'rival'
     assert o['cleanupJoined'] is True and not any(q['kind'] in ['cleanup-failure','failure-only-cleanup-clock-drain'] for q in obs)
     assert o['Failures']==1 and len([q for q in obs if q['kind']=='log' and q['value']['id']==1901])==1
     joined=next(q for q in obs if q['kind']=='host-service-joined');assert joined['value']['stopDeadlineExpired'] is False
     assert all(timer['Disposed']==1 for timer in o['timers'])
     assert [timer['Fired'] for timer in o['timers']]==([0] if cancel else [1,1])
     frames=[q['value'] for q in obs if q['kind'] in ['native-unmarked-frame','native-success-frame']]
     for frame in frames:
      payload=base64.b64decode(frame['payload']);assert hashlib.sha256(payload).hexdigest()==frame['Checksum']
     if cancel:
      assert joined['value']['at']=='2030-01-01T00:00:00+00:00' and o['HostedAppends']==o['successes']==o['statistics']['Refreshes']==o['statistics']['Reads']==0
      assert len(o['timers'])==1 and o['Discoveries']==1 and o['HostedReads']==2
      assert len({q['payload'] for q in frames})==1
     else:
      assert joined['value']['at']=='2030-01-01T00:00:25+00:00' and o['HostedAppends']==o['successes']==o['statistics']['Refreshes']==o['statistics']['Reads']==1
      assert o['statistics']['Request']['ObservedAt']=='2030-01-01T00:00:25+00:00'
      success=next(q['value'] for q in obs if q['kind']=='native-success-frame');raw=json.loads(base64.b64decode(success['payload']))
      expected = copy.deepcopy(initial); expected['Tickets'][0]['ReviewMarked'] = True
      expected['ExpiredTickets'] = [{'TicketId': initial['Tickets'][0]['TicketId'], 'ExpiredAt': '2030-01-01T00:00:25+00:00'}]
      assert raw['State'] == expected and success['Version'] == unmarked[0]['Version'] + 1, '[R07.HostedNativeMark]'
      ticket = success['pool']['HeldTickets'][0]; native = expected['Tickets'][0]
      assert (uuid.UUID(ticket['TicketId']), ticket['PoolName'], ticket['Count'], ticket['HolderInstanceId'], ticket['HolderKey'], ticket['ProviderGeneration'], ticket['ReviewDeadline'], ticket['ReviewMarked']) == (uuid.UUID(native['TicketId']), native['PoolName'], native['Units'], native['InstanceId'], native['HolderKey'], native['ProviderGeneration'], native['ReviewDeadline'], native['ReviewMarked'])
      waiter = success['pool']['QueuedWaiters'][0]; queued = expected['Waiters'][0]
      assert (uuid.UUID(waiter['WaiterId']), waiter['HolderInstanceId'], waiter['HolderKey']) == (uuid.UUID(queued['WaiterId']), queued['InstanceId'], queued['HolderKey'])
      assert raw['Operation']=='tickets-review-marked' and raw['State']['ExpiredTickets'][0]['ExpiredAt']=='2030-01-01T00:00:25+00:00'
      assert success['pool']['Capacity']==1 and len(success['pool']['HeldTickets'])==len(success['pool']['QueuedWaiters'])==1
      assert o['timers'][0]['At']=='2030-01-01T00:00:00+00:00' and o['timers'][1]['At']=='2030-01-01T00:00:05+00:00'
      assert len([q for q in obs if q['kind']=='log' and q['value']['id']==1801])==1
     host.append(o)
    assert modes == {True, False}, '[R07.BothHostedModes]'
    write_proof(out/'Hosting/pacing-proofs.json', host, read_only)
    write_proof(out/'retry-hosted-proof-results.json', {'retry':results,'hosted':{'rows':len(host),'allJoinedWithoutCleanupAdvance':True,'allNativePayloadChecksums':True}}, read_only);print('Native3 retry/fullstate/replay +2 hosted timers/statistics/stop/native payloads independently checked',flush=True)
