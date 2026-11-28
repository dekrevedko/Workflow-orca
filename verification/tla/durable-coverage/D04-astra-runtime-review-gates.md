# D04 runtime review gates

Commissioned Astra6.2 same-authoring-session technical review, not outside-session or owner approval.

`astra_d00_review` approved the four-file election candidate after 30/30 unique cases at green-dev4 (TRX SHA256 aeabc2b5491ce96d3a6d8af46b577a612fdac6735a0aeeb4b717f5761ba740d1). Requested structured cancellation unwrapping, outside-lock timer Change/Dispose, and one initial-arm clock observation were implemented and directly challenged. This is source preaudit approval, not final qualification.

`astra_d01_review` approved adding a selectedAt ghost and independent TimelyBusinessSelection invariant plus LateBusinessElection mutation. Existing election/CAS/late-return interleavings suffice; timer/codec/CTS are runtime obligations. Four normal profiles, five witnesses, five mutations and two temporal assumption removals now make sixteen step-outcome profiles (55 total execution profiles).

The same formal reviewer requested a physical-token lifetime challenge: a still-running timed-out author must retain a usable issued cancellation token until physical return. The two late physical rows now access token.WaitHandle after retry2 terminal, with an independent exception signal. Candidate execution token-red produces exactly two named physical-token assertion failures and 28 adjacent passes, native exit1. Cancellation callback completion alone does not prove author return. The implementation gate is to transfer linked-source disposal to both physical-wrapper and outstanding cancellation-work settlement, without delaying logical timeout or timer detachment. No public API/persisted schema change is authorized.

Final runtime matrix: 28 new conformance rows plus two updated existing substantive single-election rows. Strengthened early-notification assertion is immediate after synchronous controlled Notify, so a missing rearm fails its named assertion rather than timing out. Final positive/source-control/provider/model/package evidence remains pending.


`astra_d00_review` also approved the physical-token fix: the actual execution wrapper is retained and timeout CTS disposal awaits Task.WhenAll of wrapper settlement and cancellation callbacks without delaying logical outcome. Exact30 green token-green TRX SHA256 ed2f244bd6f3700f3924ed54c3db267874c8a356952d4e49fc3cb406cf3f7db2 follows the frozen two-row token red. No remaining runtime preaudit blocker; frozen evidence review remains pending.
