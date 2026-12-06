# G06 package, note and current-pin integration review

Astra 6.2 inventory peer approved the exact integration checkpoint on 2026-12-05.
Same-authoring-session technical review. Installed clean-source qualification
and final-head hosted closeout remain separate.

Only Engine.Durable changes relative to the prior approved package fixture.
Independent canonical hashing over its ninety inputs yields
`58a0e718d1680994d712a0bc97db12a9c21c7ccb307d3b01e400dc81075ca193`.
All other eleven package records remain identical. The twelve actual packages
identify `a2706d6f1d8edc304b74f01826e687230d481dab`, with exact version and lib
bytes matching current Release output. Fixture SHA-256:
`82427d71be64874635a431db32c750061379d690d786508e9fde13e753123acb`.

Release notes prepend exactly 754 characters to untouched `a2706d6f` history:
`404b9d216a2f61838816763c56199f9f10a93897c02d10a471d8af87236245aa`
becomes `e6a5e5cea20851a8a38ad2834a58e265556bea62539e064d0205f7223edc4f36`.
The exact-prefix manifest hash is
`950ebf70d5fb2ee61ac4bb31271e01150d46e432b48c555c068a51d4d75359e0`.
The live guard requires the new raw hash and exact prefix/base before historical
checks; historical views remain conditional. Helper SHA `129e1c3d` and strict
current callsite SHA `20b8f2f0` were independently reviewed. The first integration
attempt missed the direct historical callsite and earns no qualification.

All eighteen corpus guards plus the exact package guard pass: nineteen distinct
names, sixteen clean counters, native zero. TRX SHA-256:
`3ef8be65f956ef22bd706267c4b21b654a5c0449a060316ab36b6467f156c981`.
An actual single-canonical-guard rollback to the old notes gives native one and
the named required-prefix failure (expected e6a5, observed 404b). Restoring exact
e6a5 bytes gives native zero on the same identity. This is an input rejection
control; it is not a runtime mutation or an additional coverage identity.

The ten digest-only successor files reconcile the package fixture/new notes
through the R05/R06/R07 current inventories and Python consumers. Manifest SHA:
`ce3a2c53327797e53a74751e7c871c1fc677afd0fe05b3f75a2d5fc0a64784ac`.
All 477 current source/bookkeeping pins match. Historical artifacts are unchanged.
The previous 22-file current-pin maintenance remains separately attributed to
`60131082`; these ten successors do not rerun historical resource evidence.
