# R07 quarantine-age tests-only baseline review

All three Astra6.2 peers approve tests-only source tree
047ef8ff48ae9f227fbbcc1bb7c5508fecc13da0 on parent58725195. Each independently
read all three native TRXs, exact one-row named failure/all sixteen counters,
actual first Held-to-Q W7-to-W8 event IDs and time, subsequent parent progress,
read-only query intervals, physical settlement and finally resume/join. These
are same-authoring-session technical reviews, not outside/owner acceptance.

First native entry is2030-01-01T00:00:30Z; parent completion is W13 at00:05:30Z.
Existing and cold query roots incorrectly return00:05:30Z; the initial detached
snapshot retains00:00:30Z. G stays6, original full X/Y stays held, rival is blocked,
author/body executes once and returns, merge/AfterMerge each executes once.
The sole expected failure is R07.QuarantineTimeTracksEntry. Cold means fresh DI/
aggregate over actual shared provider storage, not a separate OS process.

Baseline JSON4,354bytes/SHA256
c5f2c84e44a44550f7fbe5d7e8f9901db510498e294548d060026b31f9748157;
archive50,495bytes/SHA256
c0b04eab878bea9b10b9a74485a945e25a78e7a8901abaf860945ad5b751f0d4,
14payloads plus embedded manifest. No production timestamp/API/wire change or
later assertion is qualified by this baseline. No meter/export, physical database
commit-time, external fencing/stop or whole-R07 credit is claimed.

Concrete repair gate is separately recorded in R07-quarantine-age-repair-design.md.
All three peers separately approve its exact SHA256
f8cb2f0afd80c41995f88bcfd5b3c17fa47772777d71adcded1c5c3b5351b965.
All fourteen packaged baseline payloads and source blobs were independently
matched. Nonblocking terminology erratum: the Initialization.cs cleanup caller
is RecoverTimedOutWaitAsync (suspended wait), while failed admitted-step cleanup
is Executor.cs:1085. The proposed clock wiring applies to both as written.
Unchanged pre-member direct R05 native95 and R06 native33 passed before any new
member/comparison oracle edits, including genuine provider/process rows; raw
outputs are R07-age-pre-member-regressions. They are candidate regression runs,
not a clean current-registry/model qualification. Preserve them in the repair packet.
Continue automatically after that gate and this tests-only checkpoint; final
R07/current-pins and R08 installed/actual-final-HEAD hosted qualification remain open.
