# R05 repair design review

All three commissioned Astra6.2 peers approved the exact repair amendment SHA-256
62659cb73d4f47f8470f38c332f5679d5773482e2a45f5387f3672edda79d4f4 while the
product remained at 200acc78743aea8c65a21cc20166bef43e5039d3. These are same-session
technical reviews, not outside/owner/merge/release acceptance.

Inventory review approved atomic terminal-owner quarantine and precise holder
preservation, plus clean ordinary retry admissions, exact pending-handle ownership,
version-directed conditional retirement and active local claims across D.
Provider review approved exclusive equal-W pending ownership, deferred local
readers before/after native commit, original acknowledgement/abort as sole owner,
and conservative independent-root recovery. Formal review approved the bounded
LeaseDispatch design with delayed acknowledgement, stale reader, competing result
and ambiguity CAS orders, locally observed cleanup, actual entry and stop oracles.

The original draft 038e5ff0 was not approved. Its successor f3b1cd39 still needed
explicit equal-W pending ownership and committed-before-ack reader deferral; the
final exact amendment resolves those findings. No runtime repair is yet approved
as implemented. Bounded model implementation/normal/mutation/witness evidence is
required before production edits. All native implementation, compatibility,
source-control, package, current-guard and final area/hosted gates remain open.
