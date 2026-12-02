# R03 Astra 6.2 design review

Reviewed entry: 7e0c436170846ca2e69c1b79e35da94030fe38fa.
Original proposed design SHA256: 18a214f9a3c606370ce90deaffb24a0c05c4df828d582f47b4d9768e042a6bbd.
Master bc6f142b4381cf132b8584749f39727a52dd6805 freshly fetched and integrated.

Three commissioned Astra6.2 peers approved implementation. These are technical
reviews in the authoring session; they are not owner acceptance or an outside
review. No production, runtime, formal or process qualification is credited here.

- Inventory reviewer approved the twelve provider cut rows and eight real process
  controllers, with separate adoption/compensation/integrity/legacy axes. Required
  confirmation before persisted AttemptInFlight redispatch, preserving identity,
  attempt ordinal, deadline and ambiguity.
- Provider reviewer approved distinct checkpoint-fenced semantic confirmation,
  complete original tuples, and identical Null-gate protocol. Required malformed
  present metadata to fail closed, proof retirement on exact release/purge, and no
  change to review-marked/ambiguous physical retry eligibility.
- Formal reviewer approved a bounded ordering-gap experiment while preserving the
  existing thirteen profiles, and required the concurrent B4 witness: one durable
  commit, two identical receipts after the loser retries.

All three resolved legacy B3 identically: a newly won activation may cite the one
actual full governance record where it verified the complete reservation before
that workflow commit. This is a new observed activation cut, not reconstructed B2.
Already-Held legacy state omits optional historical B3. Current ownership must be
revalidated at B4 even when G changed after the preactivation observation.

These corrections are incorporated in R03-grant-confirmation-design.md. Source
freeze, implementation review, native qualification and evidence review remain open.

## Reviewed B2 implementation amendment

The provider peer approved a shared acquisition core returning the actual winning
semantic proof, so a later head change cannot fabricate or erase its direct B2.
Public and internal acquisition wrappers use this same core. Direct B2 belongs to
the originating processor, which verifies the returned complete owner.

Literal FIFO publication uses an immutable optional gate injected once into the
selected application aggregate at host construction, after the existing friend
boundary. This is not a provider storage gate and adds no friend/public edge.
Release, resize and STOP promotion publish the whole frozen winning proof batch
after the provider transaction returns and verifies its actual committed version.
A processor setter, ambient state and mutable global observer were explicitly
rejected. Separate host roots can have distinct gates over shared actual stores.
Gate-presence does not control the ownership protocol or private semantic state.

Early implementation reviews found and required corrections for recovered review
marks, sibling B3 ordering, stable integrity classification, future W anchors,
canonical scoped request binding, partial/replaced pre-journal replay, and exact
proof-owner B2 reporting. Corrections and regression rows are in progress; these
findings are not an implementation approval or frozen evidence closeout.
