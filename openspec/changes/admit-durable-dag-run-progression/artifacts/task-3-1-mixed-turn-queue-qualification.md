# Shared local DAG turns under mixed-purpose pressure

Base `a0d0aa3a`. Two boot-local turn brokers use the same in-memory
provider. One broker fills its 1,024-entry queue with all four turn
purposes. Repeating an existing request preserves its local sequence,
and a distinct request at the limit fails without reaching the provider.
Abandoning a cancelled caller admits a replacement at the tail.

The other broker submits a child-join request to the provider while
the first broker owns its active turn. Its provider queue position stays
ahead of the next local request. The surviving local requests are then
granted in order. The complete run tail and operational pressure match
their values before the test.

The focused `MixedPurposeLocalQueueIsBoundedCoalescedAndRespectsProviderFifo`
case passed and is listed in the exact ordinary Hosting inventory. This
qualifies local saturation, coalescing, cancellation and two-owner FIFO
in DG-P21. Captured host-limit behavior remains a separate qualification.
