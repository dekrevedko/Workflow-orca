"""Exact-head R08 build/package/installed/ordinary/spec and input-gate checks.

The 23 maintained resource lanes and inherited hosted campaigns are separate;
this receipt cannot substitute for their actual native results.
"""
import sys
if not __debug__:
    raise RuntimeError('R08 requires enabled validation; optimized Python is forbidden')
sys.dont_write_bytecode = True

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import re
import xml.etree.ElementTree as E
import zipfile
from test_resource_installed_evidence import require, sha
from test_resource_installed_qualification import native, source_index, write
from test_resource_settlement_qualification import assert_trx, NS


def entrypoint_checks(repo, out, source):
    native(['pwsh', '-NoProfile', '-File', 'scripts/verification/Write-QualificationCheckout.ps1',
        '-OutputPath', str(out/'actual-checkout.json')], out/'actual-checkout.log', repo)
    actual = json.loads((out/'actual-checkout.json').read_text(encoding='utf-8-sig'))
    require(actual['sourceRevision'] == source and actual['sourceTree'] == subprocess.check_output(['git', 'rev-parse', 'HEAD^{tree}'], cwd=repo).decode().strip(), 'actual matching checkout record')
    wrong = subprocess.check_output(['git', 'rev-parse', 'HEAD^'], cwd=repo).decode().strip()
    require(wrong != source, 'distinct real mismatch commit')
    event = out/'synthetic-mismatched-pr-event.json'
    write(event, dict(pull_request=dict(head=dict(sha=wrong), base=dict(sha=wrong), merge_commit_sha=source)))
    env = os.environ.copy(); env.update(GITHUB_ACTIONS='true', GITHUB_EVENT_NAME='pull_request', GITHUB_EVENT_PATH=str(event),
        GITHUB_SHA=source, GITHUB_RUN_ID='1', GITHUB_RUN_ATTEMPT='1')
    target = out/'rejected-checkout.json'
    with (out/'wrong-checkout.log').open('wb') as log:
        result = subprocess.run(['pwsh', '-NoProfile', '-File', 'scripts/verification/Write-QualificationCheckout.ps1', '-OutputPath', str(target)],
            cwd=repo, env=env, stdout=log, stderr=subprocess.STDOUT, timeout=60)
    (out/'wrong-checkout.exit').write_text(str(result.returncode)+'\n', encoding='utf-8')
    text = re.sub(r'\x1b\[[0-?]*[ -/]*[@-~]', '', (out/'wrong-checkout.log').read_text(encoding='utf-8-sig'))
    require(result.returncode == 1 and source in text and wrong in text and 'differs from expected' in ' '.join(text.split()) and not target.exists(),
        'exact wrong-checkout rejection before receipt')
    optimized = []
    for name in ['test_resource_area_closeout.py', 'test_resource_installed_qualification.py', 'test_resource_installed_evidence.py', 'test_resource_installed_harness.py']:
        with (out/(name+'.optimized.log')).open('wb') as log:
            result = subprocess.run([sys.executable, '-O', 'scripts/verification/'+name, '--help'], cwd=repo,
                stdout=log, stderr=subprocess.STDOUT, timeout=30)
        text = (out/(name+'.optimized.log')).read_text(encoding='utf-8-sig')
        require(result.returncode == 1 and 'optimized Python is forbidden' in text, 'native optimized entrypoint rejection '+name)
        optimized.append(dict(entrypoint=name, nativeExit=result.returncode, rejectedBeforeWork=True))
    value = dict(status='passed', case='R08-entrypoint-checks', actualSource=source,
        wrongCheckout=dict(syntheticEvent=True, expectedSource=wrong, actualSource=source, nativeExit=1, receiptProduced=False), optimized=optimized,
        validatorRoutes=dict(installed='This job: installed-harness36', resourceRuntime='R07 Runtime job: 25 parser rejects',
            resourceControls='R07 Controls job: 5 outcome/stack/fresh-output rejects', models='R07 Models job: 4 capture/role rejects'))
    write(out/'qualification.json', value)
    return value


def strict_inventory(repo, log):
    # Retain every pre-ownership spec/change, and require each added change by ID.
    baseline = '065cf1f4f0a59ade0851dccff13f4b2a289a7a42'
    retained = {kind + '/' + item for kind in ('spec', 'change')
        for item in subprocess.check_output(['git', 'ls-tree', '-d', '--name-only',
            baseline + ':openspec/' + kind + 's'], cwd=repo).decode().splitlines()
        if item != 'archive' and not item.startswith('.')}
    additions = {
        'change/serialize-workflow-instance-execution',
        'change/version-workflow-and-event-contracts',
        'change/select-compatible-workflow-workers',
        'change/support-typed-event-subscriptions',
        'change/manage-workflow-dead-letters',
        'change/define-protected-execution-lifecycle',
        'change/unify-durable-continuation-scheduling',
        'change/rebuild-dag-run-projections',
        'change/bound-durable-continuation-grouping',
        'change/configure-durable-host-policies',
        'change/isolate-workflow-storage-contention',
        'change/optimize-postgresql-workflow-storage',
        'change/optimize-sqlserver-workflow-storage',
        'change/observe-durable-workflow-state',
        'change/serialize-lease-confirmation-outcomes',
        'change/add-shared-execution-resource-limits',
        'change/add-managed-resource-integration',
        'change/plan-resource-aware-scheduling',
        'change/validate-outbox-settlement-targets',
        'change/centralize-internal-lifecycle-transitions',
    }
    expected = retained | additions
    require(len(retained) == 49 and len(expected) == 69, 'exact OpenSpec inventory')
    rows = re.findall(r'^([\u2713\u2717]) ((?:change|spec)/\S+)$', log, re.MULTILINE)
    passed = {name for status, name in rows if status == '\u2713'}
    require(len(rows) == len(expected) and passed == expected, 'exact strict OpenSpec identities')
    total = f'Totals: {len(expected)} passed, 0 failed ({len(expected)} items)'
    require([line for line in log.splitlines() if line.startswith('Totals:')] == [total], total)
    return len(passed)


def ordinary(repo, out):
    suites = json.loads((repo/'verification/tla/durable-coverage/probes/D04/runtime-suites.json').read_text(encoding='utf-8'))['suites']
    require(len(suites) == 1, 'exact policy suite')
    suite = suites[0]; policy = json.loads((repo/suite['expectation']).read_text(encoding='utf-8'))['names']
    policy += ['OrcaCore.Engine.Durable.Tests.Driver.ThrottleCapacityTests.CancelledWait_DoesNotLeakCapacityOrBlockTheNextWaiter',
        'OrcaCore.Engine.Durable.Tests.Driver.ThrottleCapacityTests.PhysicalAttemptCompletion_ReturnsExactlyOneTransferredSlot(fault: False)',
        'OrcaCore.Engine.Durable.Tests.Driver.ThrottleCapacityTests.PhysicalAttemptCompletion_ReturnsExactlyOneTransferredSlot(fault: True)']
    require(len(policy) == len(set(policy)) == 33, 'exact policy/capacity identities')
    native(['dotnet', 'test', suite['project'], '-c', 'Release', '--no-build', '--no-restore', '--filter', suite['filter']+'|FullyQualifiedName~ThrottleCapacityTests',
        '--logger', 'trx;LogFileName=policy.trx', '--results-directory', str(out)], out/'policy.log', repo, timeout=1200)
    results = [dict(id='policy', **assert_trx(out/'policy.trx', policy))]
    packet = repo/'verification/tla/resource-coverage/R06-native-evidence.zip'
    require(sha(packet.read_bytes()) == '6a4215a3c53260c0ff231f0bbe33ba2005350d3efbbba988151f44199ec34fcc', 'trusted ordinary expectation provenance')
    with zipfile.ZipFile(packet) as z:
        raw = z.read('Regressions/ordinary.trx')
    require(sha(raw) == '2c2efc1f2b202d3333d68d5e099c0625b8ef94a2700bd0ca8ef18fc78c67c6b9', 'trusted 270-name expectation member')
    names = [row.get('testName') for row in E.fromstring(raw).findall('.//t:UnitTestResult', NS)]
    require(len(names) == len(set(names)) == 270, 'exact inherited ordinary identities')
    current_additions = [
        'OrcaCore.ProviderCertification.InMemoryResourceOwnershipTests.ResourceOwnership_Protocol'
        '(schedule: JournalMovesBeforeConfirmation)',
        'OrcaCore.ProviderCertification.InMemoryProviderCertificationTests.'
        'DagObserverCapacity_SerializesAndPreservesRenewal',
        'OrcaCore.ProviderCertification.InMemoryProviderCertificationTests.'
        'DagScheduler_UsesOnlyDirectDetachedResultfulOutputs',
        'OrcaCore.ProviderCertification.InMemoryProviderCertificationTests.'
        'DagScheduler_ClassifiesMapperFaultsAndHostStop',
        'OrcaCore.ProviderCertification.InMemoryProviderCertificationTests.'
        'DagScheduler_EagerlyDecodesUnusedDependencyAndPreservesNull',
        'OrcaCore.ProviderCertification.InMemoryProviderCertificationTests.'
        'DagObservers_RecipientReplacementRejectsLateOldCleanup',
        *('OrcaCore.ProviderCertification.InMemoryProviderCertificationTests.'
          f'DagCancellation_RejectsFreshBarrierOutsideRunning(scenario: {scenario})'
          for scenario in range(3)),
        *('OrcaCore.ProviderCertification.InMemoryResourceQueueResizeTests.Governance_ColdOwnership'
          f'(resize: {resize}, deadline: {deadline}, reserveFirst: {reserve_first})'
          for resize in (False, True) for deadline in (False, True) for reserve_first in (False, True)),
        *('OrcaCore.ProviderCertification.InMemoryTimerSchedulerCertificationTests.'
          f'ForeignStreamCannotReplaceOrRetargetAClaimedTimer(sameTarget: {same_target})'
          for same_target in (False, True)),
        'OrcaCore.ProviderCertification.InMemoryTimerSchedulerCertificationTests.'
        'NewOwnerRescheduleRetiresLiveClaimAndRejectsOldOwnerAtSameVersion',
        *('OrcaCore.ProviderCertification.InMemoryResourceSettlementTests.'
          f'ProtectedDisposition_RequiresExactAuthorityAndRecovery(schedule: {schedule})'
          for schedule in ('DeadlineBeforeTombstone', 'FirstWins', 'RejectLive', 'RejectOldGrant',
                           'SecondWins', 'SubstitutedCheckpoint', 'SubstitutedClose', 'WorkerCapability')),
        *('OrcaCore.ProviderCertification.InMemoryResourcePoolStoreCertificationTests.'
          f'WaiterRequirements_ChangingCallerValuesPreservesSnapshotsAndPromotion(source: "{source}")'
          for source in ('request', 'acquire', 'retry', 'get', 'list', 'release')),
        *(f'OrcaCore.ProviderCertification.{fixture}.{case}'
          for fixture in ('FakeEventStoreCertificationTests', 'InMemoryProviderCertificationTests')
          for case in ('RootLifecycleError_KeepsItsOwnCodeAndWholeMessage(mode: "return")',
                       'RootLifecycleError_KeepsItsOwnCodeAndWholeMessage(mode: "throw")',
                       'ThrowingBranchState_CommitsTheAuthoredFailureAtItsParallel')),
    ]
    names.extend(current_additions)
    require(len(names) == len(set(names)) == 310, 'exact current ordinary identities')
    classes = sorted({n.split('(')[0].rsplit('.', 1)[0] for n in names})
    selector = '|'.join('FullyQualifiedName~'+n+'.' for n in classes)
    write(out/'ordinary-expectation.json', dict(sourceArchiveSha256=sha(packet.read_bytes()),
        memberSha256=sha(raw), currentAdditions=current_additions, filter=selector, names=names))
    native(['dotnet', 'test', 'tests/OrcaCore.ProviderCertification', '-c', 'Release', '--no-build', '--no-restore', '--filter', selector,
        '--logger', 'trx;LogFileName=ordinary.trx', '--results-directory', str(out)], out/'ordinary.log', repo, timeout=1200)
    results.append(dict(id='ordinary', **assert_trx(out/'ordinary.trx', names)))
    name = 'OrcaCore.Providers.PostgreSql.Tests.PostgreSqlProviderCertificationTests.DagObserverUpdates_OnlyWriteChangedRegistrations'
    native(['dotnet', 'test', 'tests/OrcaCore.Providers.PostgreSql.Tests', '-c', 'Release', '--no-build', '--no-restore', '--filter', 'FullyQualifiedName='+name,
        '--logger', 'trx;LogFileName=master-postgresql.trx', '--results-directory', str(out)], out/'master-postgresql.log', repo)
    results.append(dict(id='master-postgresql', **assert_trx(out/'master-postgresql.trx', [name])))
    require(sum(r['passed'] for r in results) == 344, 'complete independent ordinary selections')
    write(out/'qualification.json', dict(status='passed', case='R08-ordinary', results=results))
    return results


def damaged_candidates(repo, out, source):
    """Each fresh clean candidate is a direct child of the exact current source."""
    results = []
    for case, discriminator in [('second-model-weakened-config', '[R07.ReviewedConfigClosure]'),
                                ('provider-project-reassignment', '[R07.ReviewedInputs]')]:
        folder = out/case; folder.mkdir(parents=True)
        parent = Path(tempfile.mkdtemp(prefix='oc-r08-neg-', dir=repo.anchor if os.name == 'nt' else None))
        candidate = parent/'repo'
        subprocess.run(['git', '-c', 'core.longpaths=true', 'worktree', 'add', '--detach', str(candidate), source], cwd=repo, check=True,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        git = lambda *a: subprocess.check_output(['git', '-c', 'core.longpaths=true', *a], cwd=candidate)
        if case == 'second-model-weakened-config':
            path = 'verification/tla/lease-confirmation-race/Source.cfg'; current = (candidate/path).read_text(encoding='utf-8')
            require(current.count('PROPERTY GapCloses') == 1, 'exact second-model temporal rule')
            (candidate/path).write_text(current.replace('PROPERTY GapCloses\n', ''), encoding='utf-8', newline='\n')
        else:
            path = 'verification/tla/resource-coverage/R07-runtime-inventory.json'
            value = json.loads((candidate/path).read_text(encoding='utf-8'))
            group = next(g for g in value['groups'] if g['project'] == 'tests/OrcaCore.Providers.SqlServer.Tests/OrcaCore.Providers.SqlServer.Tests.csproj')
            group['project'] = 'tests/OrcaCore.Providers.PostgreSql.Tests/OrcaCore.Providers.PostgreSql.Tests.csproj'
            (candidate/path).write_text(json.dumps(value, indent=2)+'\n', encoding='utf-8', newline='\n')
        git('add', '--', path)
        git('-c', 'user.name=Codex qualification', '-c', 'user.email=codex-qualification@invalid.local',
            'commit', '--no-gpg-sign', '-m', 'R08 negative candidate '+case)
        require(not git('status', '--porcelain=v1', '-z'), 'actual clean damaged candidate')
        commit = git('rev-parse', 'HEAD').decode().strip(); tree = git('rev-parse', 'HEAD^{tree}').decode().strip()
        require(git('rev-parse', 'HEAD^').decode().strip() == source and
            git('diff', '--name-only', source, 'HEAD').decode().splitlines() == [path], 'one exact direct-child damaged tree')
        patch = git('diff', '--binary', source, 'HEAD'); (folder/'damage.patch').write_bytes(patch)
        source_index(candidate, folder/'source-index.jsonl', True)
        output = candidate/'.codex-run/R08-negative'; lane = 'Models' if case.startswith('second-model') else 'Runtime'
        with (folder/'gate.log').open('wb') as log:
            result = subprocess.run([sys.executable, 'scripts/verification/test_resource_management_qualification.py', '--lane', lane,
                '--output', str(output)], cwd=candidate, stdout=log, stderr=subprocess.STDOUT, timeout=120)
        (folder/'gate.exit').write_text(str(result.returncode)+'\n', encoding='utf-8')
        text = (folder/'gate.log').read_text(encoding='utf-8-sig')
        require(result.returncode == 1 and discriminator in text and not list(output.rglob('qualification.json')) and
            not any(s in text for s in ['Starting... (', 'TLC2 Version', 'Finished computing initial states']), 'precise early candidate rejection')
        artifacts = sorted(p.relative_to(output).as_posix() for p in output.rglob('*') if p.is_file())
        permitted = ['current-source-blobs.jsonl'] if case.startswith('second-model') else []
        require(artifacts == permitted and (output.exists() if permitted else not output.exists()), 'exact preflight-only candidate artifact set; no redirected model/native logs')
        for name in permitted: shutil.copyfile(output/name, folder/('gate-'+name))
        require(not git('status', '--porcelain=v1', '-z') and git('rev-parse', 'HEAD').decode().strip() == commit,
            'damaged candidate source stays clean')
        results.append(dict(case=case, sourceParent=source, sourceRevision=commit, sourceTree=tree,
            changedPaths=[path], nativeExit=1, requiredDiscriminator=discriminator, qualificationProduced=False,
            permittedPreflightArtifacts=permitted, actualPreflightArtifacts=artifacts,
            gateScope='Reviewed gate fails before model/native launch; no runtime/model credit',
            patchSha256=sha(patch), worktree=str(candidate), sourceClean=True))
    write(out/'qualification.json', dict(status='passed', case='R08-actual-damaged-candidates', results=results))
    return results


def main():
    parser = argparse.ArgumentParser(); parser.add_argument('--output', required=True); args = parser.parse_args()
    repo = Path.cwd().resolve(); out = Path(args.output).resolve()
    git = lambda *a: subprocess.check_output(['git', *a], cwd=repo)
    require(not out.exists() and not git('status', '--porcelain=v1', '-z'), 'fresh output/clean exact-head qualification source')
    source = git('rev-parse', 'HEAD').decode().strip(); tree = git('rev-parse', 'HEAD^{tree}').decode().strip(); out.mkdir(parents=True)
    for key, value in [('MSBUILDDISABLENODEREUSE', '1'), ('DOTNET_CLI_USE_MSBUILD_SERVER', '0'), ('UseSharedCompilation', 'false')]: os.environ[key] = value
    rows = source_index(repo, out/'source-index.jsonl', True)
    shutil.copyfile(__file__, out/'executed-driver.py')
    preflight = out/'entrypoints'; preflight.mkdir(); entries = entrypoint_checks(repo, preflight, source)
    native(['dotnet', 'restore', 'OrcaCore.slnx'], out/'restore.log', repo)
    native(['dotnet', 'build', 'OrcaCore.slnx', '-c', 'Release', '--no-restore', '-warnaserror'], out/'build.log', repo)
    native(['pwsh', '-NoProfile', '-File', 'tests/OrcaCore.DeveloperSurface.Guards/pack-exact-package-feed.ps1',
        '-OutputDirectory', 'artifacts/phase0-packages', '-NoBuild'], out/'pack.log', repo)
    native([sys.executable, 'scripts/verification/test_resource_installed_qualification.py', '--feed', 'artifacts/phase0-packages',
        '--output', str(out/'installed')], out/'installed.log', repo, timeout=1200)
    native([sys.executable, 'scripts/verification/test_resource_installed_harness.py', '--installed-output', str(out/'installed'),
        '--output', str(out/'installed-harness.json')], out/'installed-harness.log', repo)
    env = os.environ.copy(); env['ORCACORE_PUBLIC_API_PACKAGE_FEED'] = str(repo/'artifacts/phase0-packages')
    native(['dotnet', 'test', 'tests/OrcaCore.DeveloperSurface.Guards', '-c', 'Release', '--no-build', '--no-restore', '--filter',
        'Disposition=Infrastructure', '--logger', 'trx;LogFileName=guards.trx', '--results-directory', str(out/'guards')], out/'guards.log', repo, env=env, timeout=1200)
    packet = repo/'verification/tla/resource-coverage/R07-combined-evidence.zip'
    require(sha(packet.read_bytes()) == 'a9501223a36e7d6b951bff0be063d4a7df6ccde7158d6b99546875943d0257ed', 'trusted exact Infrastructure identity source')
    with zipfile.ZipFile(packet) as z: old = E.fromstring(z.read('BuildAndPackages/guards/guards.trx'))
    names = [r.get('testName') for r in old.findall('.//t:UnitTestResult', NS)]
    require(len(names) == len(set(names)) == 324, '324 exact guard expectation')
    renamed_guards = {
        ('OrcaCore.DeveloperSurface.Guards.DagRuntimeViewBoundaryGuards.'
         'Hosting_ConsumesExactlyTheThreeTypesAndSeventeenReviewedSignatures'):
        ('OrcaCore.DeveloperSurface.Guards.DagRuntimeViewBoundaryGuards.'
         'Hosting_ConsumesOnlyReviewedDagTypesAndSignatures'),
        ('OrcaCore.DeveloperSurface.Guards.ProductionDeletionLedgerInfrastructureGuards.'
         'Ledger_RequiredCapabilityGapsStayDeferredToTheirLoadBearingTasks'):
        ('OrcaCore.DeveloperSurface.Guards.ProductionDeletionLedgerInfrastructureGuards.'
         'Ledger_RestoredCapabilitiesNameTheirActiveOwners'),
    }
    for old_name, current_name in renamed_guards.items():
        require(names.count(old_name) == 1 and current_name not in names, 'exact renamed guard: ' + old_name)
        names[names.index(old_name)] = current_name
    names.extend(
        'OrcaCore.DeveloperSurface.Guards.DagMappingCompileTests.'
        f'OutputOf_RequiresAResultfulReferenceOfTheRequestedType(scenario: "{scenario}")'
        for scenario in ('resultless', 'wrong-type', 'valid')
    )
    names.extend([
        'OrcaCore.DeveloperSurface.Guards.OpenSpecCorpusGuards.Section8_UsesCompiledStandaloneAndCombinedAttributes',
        'OrcaCore.DeveloperSurface.Guards.PackageConsumerProductGuards.KubernetesCompanion_HasOneWaySampleProjectReferences',
    ])
    names.append('OrcaCore.DeveloperSurface.Guards.NativeMetadataApiGuards.'
                 'MetadataContract_IsObservedInAFreshProcess(scenario: "execution-resource")')
    require(len(names) == len(set(names)) == 330, 'exact current Infrastructure identities')
    infrastructure = assert_trx(out/'guards/guards.trx', names)
    native(['pwsh', '-NoProfile', '-Command', "$ErrorActionPreference = 'Stop'; openspec --version; exit $LASTEXITCODE"], out/'openspec-version.log', repo)
    require((out/'openspec-version.log').read_text(encoding='utf-8-sig').strip() == '2.4.0', 'pinned OpenSpec CLI 2.4.0')
    native(['pwsh', '-NoProfile', '-Command', "$ErrorActionPreference = 'Stop'; openspec validate --all --strict; exit $LASTEXITCODE"], out/'strict.log', repo)
    strict_items = strict_inventory(repo, (out/'strict.log').read_text(encoding='utf-8-sig'))
    ordinary_out = out/'ordinary'; ordinary_out.mkdir(); regressions = ordinary(repo, ordinary_out)
    negative_out = out/'candidate-negatives'; negative_out.mkdir(); negatives = damaged_candidates(repo, negative_out, source)
    require(not git('status', '--porcelain=v1', '-z') and git('rev-parse', 'HEAD').decode().strip() == source and
        git('rev-parse', 'HEAD^{tree}').decode().strip() == tree, 'exact-head clean closeout')
    for row in rows: require(sha((repo/row['path']).read_bytes()) == row['workingSha256'], 'final input byte identity '+row['path'])
    write(out/'qualification.json', dict(schemaVersion=1, status='passed', case='R08-head-readiness', sourceRevision=source,
        sourceTree=tree, sourceClean=True, scope='Build/feed/installed/Infrastructure/strict/344 ordinary/input-gate qualification only; 23 area lanes and inherited/final hosted checks are separately mandatory',
        infrastructure=infrastructure, strictItems=strict_items, ordinary=regressions, candidateNegatives=negatives, entrypointChecks=entries,
        sourcePaths=len(rows), distinctGitBlobs=len({r['gitOid'] for r in rows})))
    print('R08 exact-head readiness passed; separate resource/inherited/final-HEAD hosted gates remain.', flush=True)


if __name__ == '__main__':
    main()
