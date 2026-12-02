# D01 persistence and descriptor-binding design review

Verdict: APPROVE G1 and G2 for implementation entry, including atomic positive-backoff resume consumption.
Reviewer: Astra 6.2, commissioned same-authoring-session technical peer review.
Reviewed integrated entry: f31435adca42d46e9aa6ac12f2d23145ae856fac, with the proposed files identified below. No D01 product/test source change was present.

| Input | LF-normalized SHA-256 |
|---|---|
| proposal.md | eb8f5664db6e98da1348aee77958a94ffb375cadfdfb11e4418c3e928328d015 |
| design.md | f17a1906a6f05f9814f8d1c2ce0c3b070de521675f4daabbc33a50ca7ccadd66 |
| delta | 3dc603ff71ca790181e296d425a7dbfe645eb74e82549c1234bd64116c2e77ef |
| amendment.json | 3fcfe3643b0ee3289684d856fc31d18695f18eafb996b139cdcba95c5093840d |
| D01 test design | 4307e073dc226ae6bef036c6b2225d6b8e2576e72b79bb66ff256c2107c30d6b |
| tasks.md at review | a79fe364a75c540b7db2449b6520a749f79336dda0df4998a7c6fc8a9033f94f |
| old-writer-capture.json | 3abdce12cbe485cc3d9179c59d0f3972af8f1b73d71db3934cac2af4eb21f512 |

The reviewer reconstructed all five document before/after hashes against Git and canonical/delta parity (canonical SHA-256 860b9641033e9a960428520293db45087249352bf5bd0ea4a34f0f1cef1cbc72). All 12 captured persisted documents and their index match hashes/lengths, and all four recorded old-writer assemblies match their revision and hashes. Exact wait ownership survives active and pending envelopes for both structural Wait and dynamic Step schedules.

G1 keeps original occurrence/cause separate from fact identities and uses deterministic stored-match/null legacy fallback. G2 scopes a nominal deployed-type proof, strict payloadless/unknown/legacy handling, and trusted exact structural fallback, without reverse type lookup, a descriptor catalog or a reconstructed generic descriptor promise. The public budget is six additive persisted DTO members; existing constructors remain. Real qualification must include all 16 matrix rows, four actual cold-process provider cases, and malformed/conflicting marker controls.

This approves design only. Implementation, mutation evidence, real providers, hosted CI and owner/outside-session merge approval remain separate and pending. The reviewer made no edits. Session review messages are the source of this retained verdict; no outside-session independence is claimed.
