"""Replay #76 or #77 with the original DAG workload and a local package feed."""

import argparse
import hashlib
import json
from pathlib import Path
import runpy
import shutil
import struct
import subprocess
import textwrap
import zipfile

REPO = Path(__file__).resolve().parents[3]
PILOT = "76fa666dd80801afac6cfce0fce7ffb1ebf63988"
SAMPLE = "samples/OrcaCore.BusinessWorkflows"
DRIVER = "eng/qualification/BusinessWorkflows"
CONTRACT = "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/v1-public-contract.json"


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def stage(work, hosts):
    """Only change the host wiring and the diagnostic snapshot in the detached example."""
    archive = work / "original.zip"
    subprocess.run(["git", "archive", "-o", archive, PILOT, SAMPLE, DRIVER], cwd=REPO, check=True)
    with zipfile.ZipFile(archive) as source:
        source.extractall(work)
    for name in ("global.json", "eng/Test-ReleasePackages.ps1", CONTRACT):
        (work / name).parent.mkdir(exist_ok=True, parents=True)
        shutil.copyfile(REPO / name, work / name)

    sample = work / SAMPLE
    pilot = sample / "InvoicePilot.cs"
    text = pilot.read_text()
    if hosts == 2:
        boundaries = sample / "InvoiceBoundaries.cs"
        graph = boundaries.read_text().replace("Define<Invoice>(DefinitionId.New(),", "Define<Invoice>(GraphId,")
        graph = graph.replace("    public static DagDefinitionHandle<Invoice> Register(",
                              "    private static readonly DefinitionId GraphId = DefinitionId.New();\n"
                              "    public static DagDefinitionHandle<Invoice> Register(")
        boundaries.write_text(graph, newline="\n")
        text = text.replace("        var receipts = new PostingReceipt();\n", "")
        start = text.index("        var builder = Host.CreateEmptyApplicationBuilder(null);")
        marker = "        using var host = builder.Build();"
        stop = text.index(marker, start)
        text = (text[:start] + "        var receipts = new PostingReceipt();\n        IHost Worker()\n        {\n" +
                textwrap.indent(text[start:stop], "    ") + """            return builder.Build();
        }
        using var host = Worker();
        using var peer = Worker();
        InvoiceBoundaries.Register(peer.Services.GetRequiredService<IDagDefinitionRegistry>(),
            reconciliation, credit, filing, out _);""" + text[stop + len(marker):])
        text = text.replace("await host.StartAsync();", "await host.StartAsync();\n        await peer.StartAsync();")

    # Preserve failure evidence before Testcontainers removes the database.
    snapshot = """        finally
        {
            var saved = await database.ExecAsync(new[] { "pg_dump", "-U", "postgres", "-d", "postgres", "-Fc",
                "-t", "orcacore_events", "-t", "orcacore_instance_projections", "-t", "orcacore_checkpoints",
                "-t", "orcacore_resource_governance_records", "-t", "orcacore_outbox",
                "-t", "orcacore_instance_authority", "-f", "/tmp/observation.dump" });
            if (saved.ExitCode != 0) throw new InvalidOperationException(saved.Stderr);
            await File.WriteAllBytesAsync("observation.dump", await database.ReadFileAsync("/tmp/observation.dump"));
            var summary = await database.ExecAsync(new[] { "psql", "-U", "postgres", "-Atc",
                "select status,count(*) from orcacore_instance_projections group by status; select kind,state,count(*) from orcacore_outbox group by kind,state; select event_type,count(*) from orcacore_events group by event_type order by event_type;" });
            await File.WriteAllTextAsync("summary.txt", summary.Stdout);
"""
    if hosts == 2:
        snapshot += "            await peer.StopAsync(TimeSpan.FromSeconds(30));\n"
    marker = "        finally { await host.StopAsync(TimeSpan.FromSeconds(30)); }"
    require(text.count(marker) == 1, "missing host shutdown")
    pilot.write_text(text.replace(marker, snapshot + "            await host.StopAsync(TimeSpan.FromSeconds(30));\n        }"),
                     newline="\n")


def ledger(rows, invoices):
    """Read only the recorded invoice partition. Expand PostgreSqlGovernancePayload shared records."""
    records = {}
    for line in rows:
        if line.startswith("invoices\t"):
            _, seq, fmt, payload, checksum = line.split("\t")
            require(int(seq) not in records and payload.startswith(r"\\x"), "unexpected COPY format or duplicate")
            records[int(seq)] = fmt, bytes.fromhex(payload[3:]), checksum
    require(records and sorted(records) == list(range(1, len(records) + 1)), "missing governance history")
    queued = released = confirmed = 0
    for seq, (fmt, data, checksum) in sorted(records.items()):
        if fmt == "orcacore-resource-governance-v1/pg-shared-64-v1":
            anchor = records[seq - (seq - 1) % 64][1]
            prefix, offset, count = struct.unpack("<iii", data[:12])
            data = data[12:12 + prefix] + anchor[offset:offset + count] + data[12 + prefix:]
        require(hashlib.sha256(data).hexdigest() == checksum.lower(), f"damaged ledger record {seq}")
        change = json.loads(data)
        queued += change["Operation"] == "reservation-queued"
        released += change["Operation"] == "holder-released"
        confirmed += change["Operation"] == "active-ownership-confirmed"
    state = change["State"]
    require(not any(state[k] for k in ("Tickets", "ExpiredTickets", "Waiters", "OwnershipConfirmations")),
            "ledger did not drain")
    require(confirmed == released == len(state["ReleaseEvidence"]) ==
            len({r["HolderKey"] for r in state["ReleaseEvidence"]}) == invoices, "missing or duplicate ledger release")
    return dict(records=len(records), queued=queued, released=released, confirmed=confirmed)


def check(root, invoices):
    summary = (root / "summary.txt").read_text().splitlines()
    for name, count in (("Completed", 3 * invoices), ("WorkflowStartedEvent", 3 * invoices),
                        ("workflow-event|Dispatched", invoices), ("WorkflowResourcePoolAcquiredEvent", invoices),
                        ("WorkflowResourcePoolReleasedEvent", invoices)):
        require(f"{name}|{count}" in summary, f"unexpected {name} count")
    require(all("|Dispatched|" in line for line in summary if line.count("|") == 2), "undispatched outbox")
    dump = subprocess.check_output(["docker", "run", "--rm", "--network", "none", "-v", f"{root}:/sample:ro",
                                    "postgres:17.10", "pg_restore", "-f", "-", "-a", "-t",
                                    "orcacore_resource_governance_records", "/sample/observation.dump"])
    return ledger(dump.decode().splitlines(), invoices)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("work", type=Path, help="New evidence directory outside the checkout")
    parser.add_argument("--hosts", type=int, choices=(1, 2), required=True)
    parser.add_argument("--batches", type=int, default=8)
    parser.add_argument("--version", default="1.0.0-rc.2")
    args = parser.parse_args()
    feed, work = args.feed.resolve(), args.work.resolve()
    source = json.loads((feed / "build.json").read_bytes())["source"]
    work.mkdir(parents=True)
    stage(work, args.hosts)
    driver = work / DRIVER
    subprocess.run(["pwsh", "-NoProfile", "-File", driver / "Invoke-Pilot.ps1", "-PackageDirectory", feed,
                    "-SourceCommit", source, "-Version", args.version, "-EvidenceRoot", work, "-Scenario", "Dag",
                    "-Batches", str(args.batches)], cwd=work, check=True)
    root, = work.glob("business-*")
    record = work / "record"
    record.mkdir()
    manifest = record / "SHA256SUMS"
    shutil.copyfile(feed / manifest.name, manifest)
    (record / "build.json").write_text(json.dumps(dict(source=source, version=args.version,
                                                       manifestSha256=hashlib.sha256(manifest.read_bytes()).hexdigest())))
    audit = runpy.run_path(str(driver / "audit.py"))["audit"]
    result = audit(root, record, args.batches, 0, "Dag")
    result.update(hosts=args.hosts, pilot=PILOT, ledger=check(root, result["invoices"]))
    (work / "result.json").write_text(json.dumps(result, indent=2))
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
