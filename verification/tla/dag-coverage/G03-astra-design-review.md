# G03 design gate

Astra 6.2 approved the two-schedule tests-first design on 2026-12-05.
`G03-design.md` SHA-256:
`fa369054fc10227c3c47f7860885b13d62f5764c51c5f0a42c604ae2a61e852f`.
Prerequisite G02 checkpoint: `9a21b99f3d1d60030825b227bb2c668b7c2fe9e7`.

The review distinguishes local captured-bridge rejection from a genuine backend
stale-fence refusal. Hold a valid unused F1 batch outside the backend, retire F1,
grant F2 without a DAG journal write, then forward the stale batch and require the
closed result as well as the actual native refusal. Attempted start intent alone
does not prove durable publication. The fresh owner must commit the same original
host-local receipt once and persist both input and child-start work. No portable
receipt, extra friend, simultaneous database transaction, new model or product
repair is preapproved. Reproduction, controls and implementation/evidence review
remain case gates.
