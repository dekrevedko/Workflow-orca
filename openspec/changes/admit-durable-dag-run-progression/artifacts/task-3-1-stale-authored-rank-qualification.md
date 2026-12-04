# A lower ready ordinal supersedes an in-flight DAG mapping

Base `be1b4db3`. Node 0 holds a child slot and node 2 begins mapping while its
independent lane is eligible. The test releases node 0's child and waits for
its committed join. The provider snapshot shows node 1 ready while node 2
is still blocked in its mapper.

The mapper for node 2 then returns 41. The same coordinator evaluates node 1
before reevaluating node 2, whose second result is 42. The calls occur in the
order 0, 2, 1, 2 with no overlap. The durable tail admits 0, 1, 2 in order,
and both the node 2 admission fact and final checkpoint contain 42.

The Release build passed with warnings as errors. The stale-rank case passed
in memory, and the three authored-order cases passed on each relational
provider. Strict OpenSpec validation passed. This covers the shipped
coordinator's stale-rank path. It complements the existing lower-rank
deferral check at the durable admission boundary.
