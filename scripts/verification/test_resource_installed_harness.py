"""R08 read-only semantic/identity rejects and one actual launch-I/O cleanup probe."""
import sys
if not __debug__:
    raise RuntimeError('R08 requires enabled validation; optimized Python is forbidden')
sys.dont_write_bytecode = True

import argparse
import copy
import json
import os
from pathlib import Path
import subprocess
from unittest.mock import patch
import xml.etree.ElementTree as E
import test_resource_installed_evidence as check
import test_resource_installed_qualification as driver


def main():
    parser = argparse.ArgumentParser(); parser.add_argument('--installed-output', required=True); parser.add_argument('--output', required=True)
    parser.add_argument('--development', action='store_true'); args = parser.parse_args()
    root = Path(args.installed_output).resolve(); output = Path(args.output).resolve()
    check.require(not output.exists(), 'fresh harness output')
    q = json.loads((root/'qualification.json').read_bytes())
    check.require(q['case'] == 'R08-installed' and q['status'] == ('development-only' if args.development else 'passed'), 'correct installed source qualification scope')
    packages = q['packages']; restored = json.loads((root/'restore-identities.json').read_bytes()); external = Path(restored['external']); consumer = restored['consumerSha256']
    check.require(q['consumerSha256'] == consumer and check.sha((root/'installed-assemblies/R08Consumer.dll').read_bytes()) == consumer, 'independent original consumer byte identity')
    metadata = json.loads((root/'metadata-receipt.json').read_bytes()); launch = json.loads((root/'metadata-launch.json').read_bytes())
    check.require(metadata['Pid'] == launch['pid'] == q['metadata']['pid'] and launch['nativeExit'] == 0 and launch['joined'] and
        check.sha((root/'metadata-receipt.json').read_bytes()) == q['metadata']['receiptSha256'], 'actual independent PE metadata measurement')
    for row in metadata['Assemblies']:
        if row['Name'] == '__consumer__': check.require(row['Sha256'] == consumer, 'metadata consumer identity')
        else:
            ident = row['Name']; check.require(row['Sha256'] == packages[ident]['assemblySha256'] ==
                check.sha((root/'package-libraries'/(ident+'.dll')).read_bytes()) and row['Mvid'] == packages[ident]['assemblyMvid'], 'metadata measurement binds actual package bytes/MVID')
    check.require(len(q['results']) == 2 and {r['provider'] for r in q['results']} == {'PostgreSQL', 'SQLServer'}, 'both actual providers')
    probes = []
    def reject(name, action, discriminator):
        try: action()
        except RuntimeError as error:
            check.require(discriminator in str(error), 'precise harness discriminator for '+name)
            probes.append(dict(name=name, rejected=True, discriminator=discriminator, error=str(error)))
        else: raise RuntimeError('R08 harness mutation survived: '+name)
    for result in q['results']:
        stages = result['stages']; check.complete(stages, packages, external, consumer)
        a, b, c = stages
        checks = check.prerequisite_probes(a['receipt'], a['launch'], a['manifest'], packages, external, consumer)
        check.require(len(checks) == 10 and all(r['operatorLaunches'] == 0 for r in checks), 'all prelaunch boundary rejections')
        probes.extend(dict(provider=result['provider'], **row) for row in checks)
        for name in ['wrong-increment', 'false-Applied-operation', 'wrong-confirm-status']:
            bad = copy.deepcopy(b['receipt']); r = bad['Result']
            if name == 'wrong-increment':
                for ticket in r['PendingB']['Tickets']: ticket['ProviderGeneration'] -= 1
                discriminator = 'per-pool generation advances exactly once'
            elif name == 'false-Applied-operation':
                r['Shrink']['OperationId'] += '-false'; r['Replay']['OperationId'] = r['Shrink']['OperationId']
                discriminator = 'full Applied independent operation/pool/capacity'
            else:
                r['ConfirmationStatus'] = 'AlreadyConfirmed'; discriminator = 'actual native first stop confirmation result'
            reject(result['provider']+'-'+name, lambda bad=bad: check.operation(bad, b['launch'], b['manifest'], packages, external,
                a['receipt']['Result'], a['receiptSha256'], consumer), discriminator)
        missing = copy.deepcopy(stages); del missing[-1]['receipt']
        reject(result['provider']+'-missing-cold-receipt-with-native-launch', lambda: check.complete(missing, packages, external, consumer),
            'actual receipt retained with successful launch row')
        bad = copy.deepcopy(a['launch']); bad['nativeExit'] = False
        reject(result['provider']+'-boolean-native-exit', lambda: check.seed(a['receipt'], bad, a['manifest'], packages, external, consumer),
            'controller-observed actual PID and native exit0')
    foreign = q['results'][0]['stages'][:-1]+q['results'][1]['stages'][-1:]
    reject('genuine-successful-foreign-cold-stage', lambda: check.complete(foreign, packages, external, consumer),
        'one actual run/provider/database/operator chain')
    project = E.parse(root/'R08Consumer.csproj').getroot(); driver.validate_project(project)
    for tag in ['ProjectReference', 'Import', 'Compile', '{urn:msbuild}Compile']:
        xml = copy.deepcopy(project); E.SubElement(xml, tag, Include='outside.cs')
        reject('leaf-'+tag, lambda xml=xml: driver.validate_project(xml), 'no import/linked compile/source reference')
    # A real native Python child is created. Inject failure in its first launch
    # bookkeeping write and require the same Popen object to have been reaped.
    io = output.parent/(output.stem+'-io-probe'); check.require(not io.exists(), 'fresh actual I/O probe'); io.mkdir(parents=True)
    children = []; original_popen = subprocess.Popen; original_write = driver.write; writes = 0
    def popen(*values, **kwargs):
        child = original_popen(*values, **kwargs); children.append(child); return child
    def failing_write(path, value):
        nonlocal writes
        writes += 1
        if writes == 1: raise OSError('R08 injected first post-Popen bookkeeping failure')
        return original_write(path, value)
    launch = dict(controllerPid=os.getpid(), joined=False, timedOut=False)
    try:
        with patch.object(driver.subprocess, 'Popen', side_effect=popen), patch.object(driver, 'write', side_effect=failing_write):
            driver.captured([sys.executable, '-c', 'import time; time.sleep(60)'], Path.cwd(), os.environ.copy(),
                io/'stdout.log', io/'stderr.log', io/'launch.json', launch)
    except OSError as error:
        check.require('injected first post-Popen' in str(error), 'correct injected I/O failure')
    else: raise RuntimeError('R08 injected launch I/O failure did not propagate')
    check.require(len(children) == 1 and children[0].pid == launch['pid'] and children[0].poll() is not None and
        launch['joined'] is True and launch.get('killedOnFailure') is True and type(launch['nativeExit']) is int and launch['nativeExit'] != 0,
        'actual child killed and reaped after first bookkeeping failure')
    probes.append(dict(name='actual-post-Popen-IO-failure', rejected=True, pid=launch['pid'], nativeExit=launch['nativeExit'],
        joined=True, scope='actual fixture child cleanup, no runtime source-fault credit'))
    driver.write(output, dict(status='passed', case='R08-installed-harness', qualificationStatus=q['status'],
        sourceRevision=q['sourceRevision'], sourceTree=q['sourceTree'], count=len(probes), probes=probes))
    print('R08 installed harness passed '+str(len(probes))+' controls.', flush=True)


if __name__ == '__main__':
    main()
