"""Read-only validation of R08 native installed-process receipts."""
import copy
import hashlib
import json
from pathlib import Path
import re
import sys
import uuid

if not __debug__:
    raise RuntimeError('R08 requires enabled validation; optimized Python is forbidden')
sys.dont_write_bytecode = True


def require(condition, message):
    if not condition:
        raise RuntimeError('R08: ' + message)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(',', ':'))


def integer(value, minimum=0):
    return type(value) is int and value >= minimum


def definition(lease, first):
    require(lease['DefinitionId'] == ('4e0e0647-739a-44f7-87dc-4220166cbd41' if first else 'fe161a01-17ac-43ec-a92f-1de93ea65e64') and
            type(lease['DefinitionVersion']) is int and lease['DefinitionVersion'] == 1 and
            type(lease['Generation']) is int and lease['Generation'] == 0, 'independently registered definition/version/workflow generation')


def owner(lease, tickets=True):
    result = {k: v for k, v in lease.items() if k not in {'Status', 'QuarantinedAt', 'AcceptedConfirmationId'}}
    if not tickets:
        result.pop('Tickets')
    return result


def group(lease):
    ts = lease['Tickets']
    require([(t['Pool'], t['Units']) for t in ts] == [('r08-x', 1), ('r08-y', 2)], 'complete ordered X1/Y2 group')
    require(len({t['TicketId'] for t in ts}) == 2 and all(integer(t['ProviderGeneration'], 1) and type(t['Units']) is int and t['ReviewDeadline'] for t in ts), 'ticket identity/generation/deadline')
    require(all(lease[k] for k in ['ObligationId', 'InstanceId', 'DefinitionId', 'Fiber', 'Scope', 'AuthoredLocation', 'ProtectionToken']), 'complete occurrence identity')


def task(proof, lease):
    require(proof['InstanceId'] == lease['InstanceId'] and proof['ProtectionToken'] == lease['ProtectionToken'], 'actual task occurrence')
    require(proof['OperationId'] and all(integer(proof[k], 1) for k in ['Attempt', 'TaskId', 'Entries', 'Returns']) and proof['Attempt'] == 1 and
            proof['Entries'] == proof['Returns'] == 1 and proof['ExactRegisteredTaskJoined'] is True and
            proof['Status'] == 'RanToCompletion', 'actual single returned task successfully joined')


def held_pools(ps, capacity=2, debt=0, queue=1):
    require([(p['Name'], p['Capacity'], p['Reserved'], p['Debt'], p['Queued']) for p in ps] ==
            [('r08-x', 1, 1, 0, queue), ('r08-y', capacity, 2, debt, queue)], 'held pool accounting')


def drained(ps):
    require([(p['Name'], p['Capacity'], p['Reserved'], p['Debt'], p['Queued']) for p in ps] ==
            [('r08-x', 1, 0, 0, 0), ('r08-y', 2, 0, 0, 0)], 'drained pool accounting')


def common(receipt, launch, manifest, packages, external, role, prior=None, consumer_sha=None):
    require(type(receipt['SchemaVersion']) is int and receipt['SchemaVersion'] == 1 and receipt['Role'] == manifest['Role'] == role and
            receipt['Provider'] == manifest['Provider'] and receipt['RunId'] == manifest['RunId'] and
            receipt['Nonce'] == manifest['Nonce'] and receipt['DatabaseRoute'] == manifest['DatabaseRoute'] and
            receipt['Partition'] == manifest['Partition'], 'run/provider/route/role/nonce binding')
    require(type(launch['nativeExit']) is int and launch['nativeExit'] == 0 and launch['joined'] is True and launch['timedOut'] is False and
            all(integer(v, 1) for v in [receipt['Pid'], launch['pid'], launch['controllerPid']]) and
            receipt['Pid'] == launch['pid'] and receipt['Pid'] != launch['controllerPid'], 'controller-observed actual PID and native exit0')
    require(isinstance(consumer_sha, str) and re.fullmatch('[0-9a-f]{64}', consumer_sha) and
            launch['consumerSha256'] == consumer_sha, 'initial built consumer executable pin')
    require(receipt['ManifestSha256'] == launch['manifestSha256'] == sha((canonical(manifest) + '\n').encode()), 'immutable launch manifest')
    require(receipt['PriorReceiptSha256'] == manifest.get('PriorReceiptSha256') == prior, 'immutable predecessor receipt chain')
    require(receipt['HostDisposed'] is True and receipt['HostStarted'] == receipt['HostStopped'] == (role != 'verify'), 'successful host/CLI teardown')
    assemblies = receipt['Assemblies']
    names = {r['Name'] for r in assemblies}
    selected = 'OrcaCore.Providers.PostgreSql' if manifest['Provider'] == 'PostgreSQL' else 'OrcaCore.Providers.SqlServer'
    required = {'OrcaCore', 'OrcaCore.Core', 'OrcaCore.Engine.Durable', 'OrcaCore.Durable.Hosting',
                'OrcaCore.Runtime.Protocol', 'OrcaCore.Provider.Abstractions', selected}
    installed = (required - {selected}) | {'OrcaCore.Providers.PostgreSql', 'OrcaCore.Providers.SqlServer'}
    require(len(names) == len(assemblies) and required <= names <= installed, 'actual loaded common/selected provider closure')
    output = (Path(external) / 'bin/Release/net10.0').resolve()
    for row in assemblies:
        path = Path(row['Path']).resolve()
        require(path.parent == output and path.name == row['Name'] + '.dll' and
                row['Sha256'] == packages[row['Name']]['assemblySha256'] == sha(path.read_bytes()), 'actual installed loaded PE bytes/path')
        require(str(uuid.UUID(row['Mvid'])) == row['Mvid'].lower() == packages[row['Name']]['assemblyMvid'], 'loaded PE MVID matches independent package metadata')
    return receipt['Result']


def seed(receipt, launch, manifest, packages, external, consumer_sha):
    r = common(receipt, launch, manifest, packages, external, 'seed', consumer_sha=consumer_sha)
    group(r['OriginalA']); group(r['A'])
    definition(r['OriginalA'], True); definition(r['A'], True); definition(r['B'], False)
    require(all(t['ProviderGeneration'] == 1 for t in r['OriginalA']['Tickets']), 'fresh first holder generations')
    require(r['OriginalA']['Status'] == 'Held' and r['A']['Status'] == 'Quarantined' and
            r['A']['QuarantinedAt'] and r['A']['AcceptedConfirmationId'] is None and
            owner(r['OriginalA']) == owner(r['A']), 'original A group retained in quarantine')
    require(r['B']['Status'] == 'Queued' and r['B']['Tickets'] == [] and
            r['B']['InstanceId'] != r['A']['InstanceId'] and r['B']['ProtectionToken'] != r['A']['ProtectionToken'], 'distinct empty B queued')
    require(type(r['BodyBEntries']) is int and r['BodyBEntries'] == 0 and r['TerminationStatus'] == 'Terminated', 'terminal A never releases B early')
    held_pools(r['Pools']); task(r['AuthorTask'], r['A'])
    return r


def authorize_and_launch(receipt, launch, manifest, packages, external, consumer_sha, callback):
    """The actual operator launch boundary, also exercised by rejection probes."""
    proof = seed(receipt, launch, manifest, packages, external, consumer_sha)
    return callback(proof)


def operation(receipt, launch, manifest, packages, external, seed_proof, prior, consumer_sha):
    r = common(receipt, launch, manifest, packages, external, 'operate', prior, consumer_sha)
    require(r['DiscoveredA'] == seed_proof['A'], 'fresh enumeration discovers original A')
    require(r['Wait']['EventName'] == 'ResourcePoolGranted' and r['Wait']['WaitId'] and
            r['Wait']['Sequence'] > 0 and r['Wait']['Correlation'], 'observed persisted B wait')
    for value, opid, capacity in [(r['Shrink'], manifest['Shrink'], 1), (r['Restore'], manifest['Restore'], 2)]:
        require(value['OperationId'] == opid and value['Pool'] == 'r08-y' and type(value['Capacity']) is int and value['Capacity'] == capacity, 'full Applied independent operation/pool/capacity')
    shrink, restore = r['Shrink']['Snapshot'], r['Restore']['Snapshot']
    require((shrink['Name'], shrink['Capacity'], shrink['Reserved'], shrink['Debt'], shrink['Queued']) ==
            ('r08-y', 1, 2, 1, 1), 'shrink preserves debt and blocked queue')
    require((restore['Name'], restore['Capacity'], restore['Reserved'], restore['Debt'], restore['Queued']) ==
            ('r08-y', 2, 2, 0, 1) and r['Replay'] == r['Shrink'], 'restore and whole original replay response')
    conflict = json.loads(r['Conflict'])
    ident = lambda value: value if isinstance(value, str) else value['Value']
    require(ident(conflict['OperationId']) == manifest['Shrink'] and ident(conflict['RecordedPool']) == 'r08-y' and
            conflict['RecordedCapacity'] == 1 and ident(conflict['AttemptedPool']) == 'r08-x' and conflict['AttemptedCapacity'] == 1,
            'full changed-intent conflict')
    pending, held = r['PendingB'], r['HeldB']; group(pending); group(held)
    definition(pending, False); definition(held, False)
    original_generations = {t['Pool']:t['ProviderGeneration'] for t in seed_proof['A']['Tickets']}
    require(all(t['ProviderGeneration'] == original_generations[t['Pool']] + 1 for t in pending['Tickets']), 'per-pool generation advances exactly once')
    require(r['ConfirmationStatus'] == 'Released', 'actual native first stop confirmation result')
    require(pending['Status'] == 'PendingCommit' and held['Status'] == 'Held' and
            owner(pending, False) == owner(seed_proof['B'], False) and owner(pending) == owner(held), 'same promoted B group is acquired')
    require({t['TicketId'] for t in pending['Tickets']}.isdisjoint(t['TicketId'] for t in seed_proof['A']['Tickets']), 'fresh ticket identities')
    released = r['ReleasedA']
    # QuarantinedAt is exposed only for Quarantined status. Cold verification
    # compares the entire actual Released tombstone, including its null timestamp.
    require(owner(released) == owner(seed_proof['A']) and released['Status'] == 'Released' and
            released['QuarantinedAt'] is None and released['AcceptedConfirmationId'] == manifest['Confirmation'], 'original released A tombstone')
    j = r['Journal']
    require(0 <= j['MatchedIndex'] < j['ConsumedIndex'] < j['AcquiredIndex'] and
            j['GrantEventId'] == manifest['GrantEvent'] and j['Wait'] == r['Wait'] and
            j['ConsumedCommand'] == j['AcquiredCommand'] and j['Tickets'] == pending['Tickets'] and j['Holder'] == r['Wait']['Correlation'], 'grant→match→consume→same promoted acquisition')
    require(len({j[k] for k in ['MatchedJournalEventId', 'ConsumedJournalEventId', 'AcquiredJournalEventId']}) == 3,
            'distinct actual journal event identities')
    task(r['BodyTask'], held); drained(r['Drained'])
    require(r['Acceptance'] == 'Accepted' and r['Output'] == {'Value': 42}, 'real accepted delivery and successful B output')
    return r


def verification(receipt, launch, manifest, packages, external, operated, prior, consumer_sha):
    r = common(receipt, launch, manifest, packages, external, 'verify', prior, consumer_sha)
    require(r['A'] == operated['ReleasedA'] and r['Pools'] == operated['Drained'] and
            r['Same'] == r['Unused'] == 'AlreadyConfirmed' and r['Conflict'] == 'ConfirmationConflict' and r['BodyEntries'] == 0,
            'cold persisted tombstone, safe replay and original binding precedence')
    drained(r['Pools'])
    return r


def complete(stages, packages, external, consumer_sha):
    require(len(stages) == 3 and [s['role'] for s in stages] == ['seed', 'operate', 'verify'], 'all three cold stage receipts')
    for s in stages:
        require(all(k in s for k in ['receipt', 'receiptSha256', 'manifest', 'launch', 'artifactDirectory']), 'actual receipt retained with successful launch row')
        folder = Path(s['artifactDirectory']); role = s['role']
        raw = (folder/(role+'-receipt.json')).read_bytes()
        require(sha(raw) == s['receiptSha256'] and json.loads(raw) == s['receipt'], 'same actual raw receipt bytes parsed and chained')
        require(json.loads((folder/(role+'-launch.json')).read_bytes()) == s['launch'] and
                json.loads((folder/(role+'-manifest.json')).read_bytes()) == s['manifest'], 'actual retained launch and immutable manifest')
    first = stages[0]['manifest']; keys = ['RunId', 'Provider', 'DatabaseRoute', 'Partition', 'Correlation', 'Confirmation', 'Shrink', 'Restore', 'GrantEvent']
    require(all(all(s['manifest'][k] == first[k] for k in keys) for s in stages), 'one actual run/provider/database/operator chain')
    require(len({s['manifest']['Nonce'] for s in stages}) == len({s['launch']['manifestSha256'] for s in stages}) ==
            len({s['launch']['pid'] for s in stages}) == 3, 'three distinct native PIDs/nonces/manifests')
    a, b, c = stages
    seeded = seed(a['receipt'], a['launch'], a['manifest'], packages, external, consumer_sha)
    require(b['manifest']['Seed'] == seeded and c['manifest']['Seed'] == seeded, 'authentic embedded seed evidence')
    operated = operation(b['receipt'], b['launch'], b['manifest'], packages, external, seeded, a['receiptSha256'], consumer_sha)
    require(c['manifest']['Operate'] == operated, 'authentic embedded operator evidence')
    verification(c['receipt'], c['launch'], c['manifest'], packages, external, operated, b['receiptSha256'], consumer_sha)


def prerequisite_probes(receipt, launch, manifest, packages, external, consumer_sha):
    proofs = []
    cases = ['missing-return', 'unjoined-task', 'wrong-pid', 'wrong-nonce', 'wrong-provider', 'wrong-installed-PE', 'wrong-valid-MVID', 'substituted-consumer', 'boolean-counter', 'wrong-definition']
    for name in cases:
        r, l, m, ps = copy.deepcopy((receipt, launch, manifest, packages))
        if name == 'missing-return': r['Result']['AuthorTask']['Returns'] = 0
        elif name == 'unjoined-task': r['Result']['AuthorTask']['ExactRegisteredTaskJoined'] = False
        elif name == 'wrong-pid': r['Pid'] += 1
        elif name == 'wrong-nonce': r['Nonce'] += '-other'
        elif name == 'wrong-provider': r['Provider'] = 'SQLServer' if m['Provider'] == 'PostgreSQL' else 'PostgreSQL'
        elif name == 'wrong-installed-PE': ps['OrcaCore']['assemblySha256'] = '0' * 64
        elif name == 'wrong-valid-MVID': r['Assemblies'][0]['Mvid'] = str(uuid.uuid4())
        elif name == 'substituted-consumer': l['consumerSha256'] = '0' * 64
        elif name == 'boolean-counter': r['Result']['AuthorTask']['Entries'] = True
        else: r['Result']['A']['DefinitionVersion'] = 2
        reached = []
        try:
            authorize_and_launch(r, l, m, ps, external, consumer_sha, lambda _: reached.append('operate-Popen'))
        except RuntimeError as error:
            require(not reached, 'invalid prerequisite reached operator launch')
            proofs.append({'name': name, 'rejected': True, 'operatorLaunches': 0, 'error': str(error)})
        else:
            raise RuntimeError('R08 prerequisite mutation survived: ' + name)
    return proofs
