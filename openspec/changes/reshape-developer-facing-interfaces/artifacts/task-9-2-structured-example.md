# Task 9.2 structured execution example

The [runnable structured example](../../../../samples/OrcaCore.Examples/StructuredExample.cs)
uses public authoring and handle APIs. One fixed root `Parallel` uses
`WhenAll` to return 8 and 5 in authored branch order. Another uses
`WhenAllOutcomes` to keep value 4 and count one failed branch, then runs a
root-sequence `If` to request review. The bounded durable root `ForEach`
accepts three items, allows two concurrent items and returns 30, 10 and 20
in the supplied order. The examples assert those outputs.

```powershell
dotnet run --project samples/OrcaCore.Examples -- --structured
```

The example uses separate services for the two engine modes. Its durable
provider stores data for the life of the process.
