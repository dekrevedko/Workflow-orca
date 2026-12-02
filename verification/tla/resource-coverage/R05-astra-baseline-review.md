# R05 native failure baseline review

Product source: 200acc78743aea8c65a21cc20166bef43e5039d3, unchanged by the
668cc68b repair-design checkpoint. Input manifest SHA-256
ad09d6d5b543634d983910612302016e945d1ec36f90377400fc6bb6c8305ff2 binds nine C#
files and three native TRXs. Both commissioned Astra6.2 inventory/provider peers
independently rehashed those inputs and approved this exact tests-only baseline.
These are same-authoring-session technical reviews, not outside or owner acceptance.

Thirteen exact rows executed: six passed and seven failed with native exit1 per
project, no skipped/empty rows and all sixteen TRX counters checked. The intentional
failures are three ChildFailureOwnsQuarantine, two RecoveredEntryAmbiguous and two
RecoveredScopeQuarantine. They are reproduced product defects, not killed mutation
controls or successful implementation qualification. Future-green suffixes after
those assertions have not executed yet.

Each failed child native W9 loses its full obligation and journals a grouped
release before merge. Both SQL stores recover timely at original coordinates but
enter under Held, then release/promote both tickets while the separate SQL job actor
still runs. Expiry has no replacement entry and original timeout, but its failed W
loses quarantine. Controller cut03 independently captures the full original ticket
set, receipt and workflow obligation before native acknowledgement. Four recovery
worker XMLs pass exactly once; killed seed processes receive no passing-row credit.
The actor is fixture-owned SQL work, not a provider-native job or database restart.

Archive: 78 payloads plus manifest; 197024 bytes; SHA-256
3bdeced9a8c9c5615c79969af156e9f049eadb3d49845ce86949a319f87a7fb0. Payload hashes and CRC were checked. Earlier development compile/configuration
errors, the stale lexical checkpoint preparation and earlier weaker assertions are
retained only under ignored R05-development; they earn no baseline credit. The
correct lexical preparation stamps actual W6 and reaches the authored-path guard.

Runtime repair remains gated on the approved bounded model and implementation
review. R01-R04 historical evidence remains at its actual source. Current source
inventory/package/guards and final area/hosted CI remain open.
