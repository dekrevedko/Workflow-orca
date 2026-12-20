# Fill a cancelled appointment

**Small business · PostgreSQL · [Business SQL](HealthcareClinicWaitlist.cs) · [All examples](../../README.md)**

A clinic has one open appointment. Offer it to the first person on the waiting list who can attend.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres clinic-slot7
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
Slot 7 booked for client 102
```

## How it works

The transaction locks the next eligible person, fills slot 7 only if it is empty, and removes the booked person from the list. Client 101 keeps their place.

One transaction writes the result and its receipt together. A retry can look up the receipt before applying the change again. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Make client 101 available. The booking should go to them instead of client 102.
