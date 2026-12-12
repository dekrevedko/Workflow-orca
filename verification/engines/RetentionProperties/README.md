# Ephemeral terminal retention properties

Run this standalone FsCheck 3.6.0 pilot from the repository root with the SDK selected by `global.json`.

```powershell
dotnet run -c Release --project verification/engines/RetentionProperties
dotnet run -c Release --project verification/engines/RetentionProperties -- --replay 971 31729
dotnet run -c Release --project verification/engines/RetentionProperties -- --negative-control
dotnet run -c Release --project verification/engines/RetentionProperties -- --negative-control --replay 10583536689520296826 7831668272599417759 12
```

The default seed checks 500 traces against the production retention coordinator and instance lifetimes. Every trace forces same-timestamp capacity pressure, checks one tick before expiry and at expiry, and distinguishes a pinned terminal from a terminal with physical work still outstanding. The remaining generated admissions vary timing and protection. A simple settlement list predicts which entries should be retired and in which order. After each action the property checks cleanup, tracked membership, and physical settlement.

The control gives the production sweep a clock one tick behind at the inclusive age boundary. It exits with code 1 because an eligible entry remains. The default control shrinks to capacity one, age one tick, and no additional admissions. The replay command supplies the failing case's seed, odd gamma, and size.

The pilot uses a manually driven sweep timer and a monotonic timestamp source. It covers sequential retention and protection release. Concurrent interleavings, timestamp wrapping, timer scheduling precision, and the public query surface are outside its scope.
