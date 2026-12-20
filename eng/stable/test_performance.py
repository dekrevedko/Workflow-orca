"""Prove that 1.0.0 timing misses are reported without masking failed work."""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest


def load_auditor(name, file):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).parents[1] / "qualification" / file)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


ephemeral = load_auditor("ephemeral", "EphemeralV1/audit.py")
postgres = load_auditor("postgres", "check_rc1_load.py")


def campaign():
    rows = []

    def record(stage, **data):
        rows.append(dict(stage=stage, observations=data))

    record("runtime", dotnet="10")
    record("postgresql", version="17.10", fsync="on", synchronousCommit="on")
    record("retained", events=200)
    for i in range(6):
        ids = range(12 * i + 1, 12 * i + 13)
        record("wave", workers=[1, 2], warm=i < 2,
               parked=dict(Reserved=2, Queued=4, OrdinaryWaiting=6, Held=[dict(Ticket=n) for n in (1, 2)], Pressure={}),
               latencies=[dict(Number=n, IsDag=n % 2 == 0, Seconds=26) for n in ids],
               effects=[dict(EventId=str(n), Attempts=1, Output=dict(Number=n, Value=n + 2)) for n in ids])
        record("drained", effects=12 * (i + 1), reservations=0, queued=0, outstanding=0,
               externalOutboxBacklog=0, activeInstances=0, activeDags=0)
    record("load", processes=[1, 2], accepted=48, duplicates=48, samples=48, seconds=120,
           throughput=.4, dagP95=26, ordinaryP95=26)
    record("window", windows=1, elapsed=120, first=dict(pid=1), second=dict(pid=2))
    record("backup", bytes=1)
    record("drained", effects=76, reservations=0, queued=0, outstanding=0,
           externalOutboxBacklog=0, activeInstances=0, activeDags=0)
    record("restored", restoreSeconds=61, priorIngressDeduplicated=True, sourceOnlyEventAcceptedOnRestore=True,
           workers=[3, 4], effectBefore=dict(EventId="one", Attempts=1),
           effectAfter=dict(EventId="one", Attempts=2), effects=76)
    return rows


class PerformancePolicyTests(unittest.TestCase):
    def inspect(self, rows, version="1.0.0"):
        with tempfile.TemporaryDirectory() as folder:
            log = Path(folder) / "run.log"
            log.write_text("".join("PILOT " + json.dumps(row) + "\n" for row in rows) + "PILOT PASS\n")
            return postgres.audit(log, 2, version)

    def test_timing_is_advisory_only_for_stable(self):
        rows = campaign()
        report = self.inspect(rows)
        self.assertTrue(report["passed"] and report["performanceAdvisory"] and report["restoreTargetMissed"])
        self.assertEqual(report["breachedWindows"], [1])
        for version in ("1.0.0-rc.1", "1.0.0-rc.2", None):
            with self.assertRaisesRegex(ValueError, "false positive load"):
                self.inspect(rows, version)
        for row in rows:
            if row["stage"] == "wave":
                for sample in row["observations"]["latencies"]:
                    sample["Seconds"] = 25
            if row["stage"] == "load":
                row["observations"].update(throughput=.5, seconds=96, dagP95=25, ordinaryP95=25)
        self.assertEqual(self.inspect(rows)["breachedWindows"], [])
        with self.assertRaisesRegex(ValueError, "false positive restore"):
            self.inspect(rows, "1.0.0-rc.2")
        rows[-1]["observations"]["restoreSeconds"] = 60
        self.assertFalse(self.inspect(rows)["restoreTargetMissed"])
        self.assertTrue(self.inspect(rows, "1.0.0-rc.2")["passed"])

    def test_restore_integrity_and_measurements_remain_mandatory(self):
        for stage, field, value in [
            ("drained", "queued", 1), ("drained", "outstanding", 1), ("restored", "restoreSeconds", 0),
            ("restored", "priorIngressDeduplicated", False), ("restored", "effects", 75),
            ("restored", "effectAfter", dict(EventId="other", Attempts=2)),
            ("window", "elapsed", 119), ("load", "throughput", 1), ("load", "dagP95", 25)
        ]:
            with self.subTest(field=field):
                rows = campaign()
                next(r for r in reversed(rows) if r["stage"] == stage)["observations"][field] = value
                with self.assertRaises(ValueError):
                    self.inspect(rows)
        with self.assertRaises(ValueError):
            self.inspect(campaign()[:-1])

    def test_ephemeral_retains_liveness_and_result_checks(self):
        windows = [dict(stage="window", window=i+1, pid=7, start=99*i, elapsed=99*(i+1),
                        throughput=48/99, effects=(i+1)*48, cancellations=4, timerP95=26, joinP95=2,
                        workingSet=1, privateBytes=1, managedBytes=1,
                        samples=[dict(N=n, Id=str(n), Output=3*n+1 if n % 2 else n+1, Seconds=2 if n % 2 else 26)
                                 for n in range(i*48, i*48+48)]) for i in range(2)]
        end = dict(stage="passed", window=2, effects=96, pid=7, drainSeconds=1)

        def evaluate(version="1.0.0"):
            return ephemeral.evaluate(dict(pid=7), windows, end, 3, version)

        self.assertEqual(evaluate()["breachedWindows"], [1, 2])
        with self.assertRaises(ValueError):
            evaluate("1.0.0-rc.2")
        end["drainSeconds"] = 61
        with self.assertRaises(ValueError):
            evaluate()
        end["drainSeconds"] = 1
        windows[-1]["samples"][0]["Output"] = -1
        with self.assertRaises(ValueError):
            evaluate()
