# D02 design review

APPROVE — commissioned Astra 6.2 same-authoring-session technical review, 2026-11-28. Reviewer agent `astra_d01_review`; no outside-session or owner approval is implied.

Reviewed entry c4dee5b8 and proposed design SHA-256 d3125e03006042c846cb99cdc2eae816d729c7e54f2fd9f638b5553aac217dbe. The frozen design incorporates the reviewer clarifications: workflow failure WF-WAIT-TIMEOUT versus inbox poison target-terminal; prepared second match may lose InboxRouteChanged before stream CAS; route-free stale resume and timer-first stale match require version conflict; losing Continue IDs remain absent after recovery.

Approved two independent-owner handoff cuts (before match apply, after apply before reply), strengthened timeout intermediate Received state, actual database worker replacement, exact physical continuation identities and fairness-removal control. Product/API/persistence budget zero. Implementation, execution evidence and hosted qualification are pending.
