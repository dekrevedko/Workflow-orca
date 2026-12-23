import json
from pathlib import Path
import sys

base = Path(__file__).resolve().parents[1]
control = sys.argv[2] if len(sys.argv)>2 else "stock"
stock = json.loads((base / (control + ".json")).read_text())
candidate = json.loads((base / (sys.argv[1] + ".json")).read_text())
assert len(stock) == 8 and stock.keys() == candidate.keys()

print("| Placement and pass | Calls | Trips | Handle median | Handle p95 | Output p95 | CPU | Allocated |")
print("|---|---:|---:|---:|---:|---:|---:|---:|")
def metrics(cell):
    return [cell["execute"], cell["wire"]["total"]["ServerRoundtrips"] / cell["starts"],
            *cell["handle"], cell["output"][1], cell["cpuMs"], cell["allocated"]]

for key, before in stock.items():
    after = candidate[key]
    assert before["verified"] == after["verified"] == 15
    changes = [100 * (b/a - 1) for a, b in zip(metrics(before), metrics(after), strict=True)]
    label = key.removeprefix("SqlServer-").replace("/sql-", " ")
    print("| " + label + " | " + " | ".join(f"{v:+.2f}%" for v in changes) + " |")
