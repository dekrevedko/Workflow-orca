# DAG discovery after the scheduler loses its ready hint

Base `46d00349`. The provider-backed process probe seeds a ready root after
its empty discovery pass. The real ready pump claims its unaddressed notice.
The parent terminates the live child process at four observed cuts:

- The ready pump has accepted the notice, but has not committed its acknowledgement.
- The acknowledgement is committed, but its return to the local coordinator is held.
- The pump has committed `DAG_READY_HINT_INVALID` for a malformed delivery.
- The acknowledgement has completed and the mapper is physically blocked. A
  provider claim at a supplied time beyond the original delivery lease finds
  no redelivery, and the blocked mapper has run once on that process.

Each cut verifies the real dispatch disposition and the unchanged creation
tail with no admitted node. The replacement process observes the same
persisted dispatch disposition, suppresses ready claims and uses the normal
bounded discovery loop. The real child join completes, the public handle
returns output 17, and the store contains one input admission and one child
start. The original dispatch or poison evidence survives recovery.

The Release build passed with warnings as errors. All four distinct
process-death schedules passed on both PostgreSQL and experimental SQL
Server. Strict OpenSpec validation and the 20 selected Infrastructure guards
passed. This covers the process-loss portion of DG-P24 and recovery of
unaddressed progression hints for DG-P17.
