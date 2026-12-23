"""Reconcile reference instrumentation and transaction samples on raw SQL Server profiles."""
from collections import Counter
import hashlib
import json
from pathlib import Path
import sys

root = Path(sys.argv[1])
result = {}
for path in sorted(root.glob("SqlServer-*/*.json")):
    data = json.loads(path.read_bytes())
    count = data["count"]
    trace = data["track"]
    executed = [call for call in trace if " Execute" in call["name"]]
    assert data["wire"]["commands"] == len(executed)
    def caller(call):
        return call["name"].split(chr(92))[-1].split(":")[0]
    counts = Counter(caller(call) for call in executed)
    result[path.parent.name + "/" + path.stem] = dict(
        rawSha256=hashlib.sha256(path.read_bytes()).hexdigest(),
        server=data["Log"]["server"], mode=data["Log"]["isolation"],
        callsPerStart={name: total/count for name, total in sorted(counts.items())},
        asyncCommitsPerStart=sum(" CommitAsync" in x["name"] for x in trace)/count,
        driverTransactionsPerStart=data["wire"]["total"]["Transactions"]/count,
        tripsPerStart=data["wire"]["total"]["ServerRoundtrips"]/count)
assert len(result) == 8
print(json.dumps(result, indent=2))
