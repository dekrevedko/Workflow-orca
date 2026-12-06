# G07 prospective design review

Astra 6.2 approved exact corrected design SHA-256
`ba03c5e7b69bb45987dc3139901c8ac30f95a2147ec1fb3bc24896dab6e50194`
on 2026-12-05. Same-authoring-session technical review.

The exact 47 profiles are nine normals, nineteen mutations and nineteen witnesses.
Only DagChildStartCancellation retains CheckLivenessAtEnd; DagChildJoin retains
default liveness scheduling for Settles and G04 is safety-only. The earlier
uncommitted draft misstated the first two as using the same CLI switch and was
corrected before approval. No open design finding remains. Native registry freeze
follows G06; implementation, qualification and actual hosted closeout are separate
gates. Historical input subsets do not become a complete final-source capsule.
