# Compressed record transport

**Reject.** This isolated control transmits a GZip member containing the exact UTF-16LE JSON bytes as varbinary(max). SQL Server reconstructs nvarchar(max) before executing the existing typed write. No change to markers, stored keys, null handling, affected-row checks, transaction, connection string or schema. Compression remains an experimental control. Trigger no fallback write on a decoding failure.

Across both placements bytes sent fell approximately 7% on small inputs and 24% at 12 KiB. No cell improved median handle latency by 10%. Windows large pass one was 6.9% slower. The byte savings concern the record command within the whole trace. Other payloads, separate authority commands, durable commits and result traffic still contribute to elapsed time.

## Comparison

Isolated [patch](binary.patch) SHA-256 beaa6a189321555cf8eea25e542a39dd9ede1a3d63a66f6c4c110d35a5e464d5 on [stock](baseline.md). See [per-cell samples](binary.json) and [callers](binary-account.json). Run [compare.py](lab/compare.py) with argument binary to reproduce the relative differences. Positive percentages indicate increases. The [predeclared rule](protocol.md) applies independently to every pass. Each arm verified 120 starts including warmup.

| Placement and pass | Calls | Trips | Handle median | Handle p95 | Output p95 | CPU | Allocated |
|---|---:|---:|---:|---:|---:|---:|---:|
| linux large1 | +0.00% | +0.00% | -0.57% | -2.25% | -1.87% | -0.73% | +7.76% |
| linux large2 | +0.00% | -0.20% | +1.32% | -57.52% | -56.70% | -2.34% | -2.39% |
| linux small1 | +0.00% | +0.00% | -2.70% | +5.07% | +4.34% | -7.87% | +3.11% |
| linux small2 | +0.00% | -0.10% | +5.45% | +56.93% | +55.48% | +0.87% | +3.50% |
| win large1 | +0.00% | +0.00% | +6.86% | -29.75% | -29.19% | -27.08% | +6.15% |
| win large2 | +0.00% | +0.00% | +1.76% | -9.23% | -8.68% | +22.73% | +4.91% |
| win small1 | +0.00% | +0.00% | -1.46% | -13.87% | -13.64% | -2.80% | +4.42% |
| win small2 | +0.00% | +0.00% | -1.65% | -30.52% | -30.00% | -12.50% | +3.91% |

## Correctness trial

Apply just this patch to e5b6bb57 plus the [transport tests](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerRecordTransportTests.cs) in a disposable checkout. The focused Release trial passed 15/15. It exercises independent transport values and malformed-input rollback alongside real provider operations on the candidate build. Verify metadata, key identity and clock behavior again on the unmodified path during final qualification.

~~~powershell
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release --filter 'FullyQualifiedName~SqlServerRecordTransportTests|FullyQualifiedName~OutboxSelectionCoordinates|FullyQualifiedName~SqlServerProviderResponseFaultTests|FullyQualifiedName~OverflowInExtraMember|FullyQualifiedName~SqlServerStartIsolationTests|FullyQualifiedName~EmptyPollAfterFirstSettlement'
~~~
