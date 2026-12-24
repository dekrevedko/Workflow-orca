"""Reduce the five paired samples in each cell. Optional path points to fresh output."""
from pathlib import Path
from statistics import median
import csv
import sys

root = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).parent / 'evidence'
for run in ['array1', 'array2']:
    rows = list(csv.DictReader((root / (run + '.csv')).read_text('ascii').splitlines()))
    assert len(rows) == 45
    print(run, 'instances/workers arm Mdecisions/s p95ns bytes/decision retainedB coldMs screen')
    for size, workers in [(1, 1), (10000, 1), (10000, 8)]:
        samples = {}
        for arm in ['Control', 'B', 'C']:
            group = [{k: int(v) for k, v in r.items() if k != 'arm'} for r in rows
                     if int(r['instances']) == size and int(r['workers']) == workers and r['arm'] == arm]
            assert sorted(r['pass'] for r in group) == [1, 2, 3, 4, 5]
            assert all(r['count'] == 120000 * workers and r['checksum'] == 1087500 * workers for r in group)
            data = [(r['count'] * r['hz'] / r['elapsedTicks'] / 1e6, r['p95Ticks'] * 1e9 / r['hz'],
                     r['allocatedBytes'] / r['count'], r['retainedBytes'], r['coldTicks'] * 1e3 / r['hz']) for r in group]
            m = samples[arm] = list(map(median, zip(*data)))
            b = samples['Control']
            passed = (m[0] >= b[0] * .70 and m[1] <= b[1] + max(150, b[1] * .25)
                      and m[2] <= b[2] + 64 and m[3] <= b[3] + 1048576 * workers + 64 * size)
            print(f'{size}/{workers}', arm, *(round(v, 2) for v in m), 'pass' if passed else 'fail')
