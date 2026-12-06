# G04 design gate

Astra 6.2 approved `G04-design.md` on 2026-12-05, SHA-256
`929acc18153fe1a85b8dc7a9f0190b192651dabd7e72547ee98f161f8b67f34d`.
G03 prerequisite is `715774fe`; master synchronization is `2c269d77`.

Two layouts distinguish higher-ordinal receipt invalidation from unchanged-rank
same-nonce retry. Authentic competing writes and finite turn grants must preserve
the actual scheduler/front/provider phases. For the rank control, grant a fresh
turn/current V after A joins while a previously prepared B is waiting; otherwise
version/fence failure would mask the missing rank check. The ordinary scheduler
rescan separately discards B. The reuse witness must contain a genuine previous
conflict followed by a successful admission using that same receipt nonce.

Count every competitor grant in the five-grant bound and retain complete witness
traces. Amend/review bounds if needed; do not silently prune. The provider's rank
guard and V-before-fence precedence remain. Start omission before framing must
compare actual committed records with the actual outbox, not assume a provider
guard that does not exist. No temporal, physical, portable-receipt or runtime
refinement claim is approved. Model implementation/control and native evidence
review remain required.
