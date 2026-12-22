"""Summarize captured runs by provider and cohort. Keep failed observations in the raw export."""
import json,sys,math,collections,re
from pathlib import Path
out=Path(sys.argv[1])
out.mkdir(exist_ok=True)
def export(path, data):
    if type(data)==dict and 'rows' in data:
        for row in data['rows']:
            if row.get('location'):
                row['location']=re.sub(r' in .*[\\/](Storage(?:Lab|Pressure)\.cs:line \d+)',r' in \1',row['location']).strip()
    (out / path).write_text(json.dumps(data,ensure_ascii=False,indent=2)+'\n','utf-8')
def ranks(rows):
    s=sorted(rows)
    return len(s), s[math.ceil(len(s)*.95)-1],s[math.ceil(len(s)*.99)-1]
def table(headers,items):
    def row(values):return "| "+" | ".join(str(round(x,2)) if type(x) is float else str(x) for x in values)+" |"
    return '\n'.join([row(headers),row(['---']*len(headers)),*(row(item) for item in items)])+'\n'
profiles=[]
paired=[]
pressure=[]
trials=[]
schedules=[]
metrics=collections.defaultdict(list)
for folder in map(Path,sys.argv[2:]):
    for sample in sorted(folder.glob('*/samples.json')):
        export(folder.name+'-'+sample.parent.name+'-manifest.json',json.loads((sample.parent/'manifest.json').read_text('utf-8')))
        for item in json.loads(sample.read_text('utf-8')):
            claims=item.get('claims',{})
            details={k:v for k,v in item.items() if k not in ['entryMs','claims']}
            details['run']=folder.name
            details['claims']={k:v for k,v in claims.items() if k!='reads'}
            profiles.append(details)
            if item['starts']!=96:continue
            row=[folder.name,item['provider'],item['mode'],item['trial']]
            if 'error' in item:row+=['failed'] +['—']*8
            else:
                n,p95,p99=ranks(item['latencies']);assert n==96 and p95==item['p95'] and p99==item['p99']
                row+=[item['submittedMs'],p95,p99,item['elapsedMs'],item['drainMs'],item['cpuMs'],item['allocatedBytes']/1048576,claims['requests'],item['sqlCalls'] if item['sqlCalls'] is not None else '—']
            trials.append(row)
    for sample in sorted(folder.glob('*/results.json')):
        manifest=json.loads((sample.parent/'manifest.json').read_text('utf-8'))
        for item in json.loads(sample.read_text('utf-8')):
            item['run']=folder.name
            if item['name'] in ['pressure','history','baseline','control','short','compact','small','current'] or 'pointTail' in item:
                pressure.append(item)
                if 'error' in item:continue
                for op in ('start','pointTail','headClaimRelease'):
                    x=item[op]
                    assert x['unrelatedCharacters']==0
                    metrics[(folder.name,item['provider'],item['name'],op)].extend(x['times'])
            else:
                paired.append(item)
                schedules.append([folder.name,item['provider'],item['name'],item['round'],item.get('writerWait','—'),item.get('peerWait') or '—','failed' if 'error' in item else item['beforeRelease'],item.get('peerObservedMs','—'),item.get('newProcess','—')])
        export(folder.name+'-'+sample.parent.name+'.json',dict(manifest=manifest,rows=json.loads(sample.read_text('utf-8'))))
export('bursts.json',profiles)
report='## Burst trials\n\n'+table(['Run','Store','Mode','Trial','Submit ms','p95 ms','p99 ms','Output ms','Drain ms','CPU ms','MiB','Requests','SQL calls'],trials)
report+='\n## Barrier observations\n\n'+table(['Run','Store','Schedule','Round','Writer wait','Peer wait','Before release','Peer ms','Fresh process'],schedules)
report+='\n## Retained history and pressure\n\n'+table(['Run','Store','Condition','Operation','n','p95 ms','p99 ms'],[list(k)+list(ranks(v)) for k,v in sorted(metrics.items())])
(out/'tables.md').write_text(report,'utf-8')
for items in [profiles,paired,pressure]:
    print(len(items),'trials, failures',[(r['provider'],r.get('name',r.get('mode')),r['error']) for r in items if 'error' in r])
