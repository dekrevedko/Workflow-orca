# DAG admission reuses a mapping across a changed run version

Base `f1c52053`. A scheduler maps a ready node once and its real granted
admission response is held before renewal starts. Provider time advances
past that fence's hard deadline. A role-independent second host uses
direct event ingress to finish the parked root, commits the child join
under a newer turn and then releases it.

The first scheduler receives its old grant and reads a newer committed
version. Its exact old fence releases, and the next admission request
is held before reaching the provider. The run history has no intervening
input admission and the mapper has still run once. Allowing the retry
results in one new input admission, one child start and typed output 11.
The version-conflict path follows from the real version change and the
admission branch. The fixture does not instrument the returned enum.

The focused case passed on in-memory, PostgreSQL and experimental SQL
Server. Release build, strict OpenSpec and the exact source crosswalk
passed. This adds the hosted changed-version retry to DG-P19. The
separate hosted capacity-deferral schedule remains open.
