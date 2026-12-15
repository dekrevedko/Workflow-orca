## ADDED Requirements

### Requirement: DAG observer admission is bounded per run

Providers SHALL serialize subscription admission, renewal and expiry against the effective clock
and committed version of one run.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

A provider SHALL grant at most 64 live subscriptions per run
across host boots. A live registration with matching coordinates SHALL renew at capacity. An
expired identity SHALL compete for a new slot. A new registration at the committed head and
at capacity SHALL return CapacityExceeded without changing any existing registration or notice.
A behind-head request SHALL keep returning AlreadyChanged before capacity is evaluated.

Ordinary relational mutations SHALL exclude expired registrations from notification work and the
associated observer reads. An operation that needs to verify a specific subscription identity
MAY load that exact registration. Expiry maintenance SHALL visit a bounded page at a time,
progress past blocked candidates across successive passes, and verify expiry and ownership
transactionally before removal. Retained poison evidence and active claims SHALL keep their
existing protection. Expired registrations SHALL consume no live slots.

#### Scenario: Two recipients contend for the final slot
- **WHEN** two independent stores try to add distinct subscriptions at the same head with 63 live registrations
- **THEN** one succeeds, one reports CapacityExceeded, and an existing registration can renew without increasing the count

#### Scenario: An expired registration has retained poison
- **WHEN** a subscription expires while its protected poison record remains and another expired registration is eligible for cleanup
- **THEN** the expired rows consume no slots, ordinary append ignores them, and bounded maintenance reaches the eligible row while retaining the protected evidence

#### Scenario: A behind-head subscriber arrives at capacity
- **WHEN** a request at the limit has a cursor behind the committed run head
- **THEN** AlreadyChanged carries the authoritative head and no new subscription or notice is added
