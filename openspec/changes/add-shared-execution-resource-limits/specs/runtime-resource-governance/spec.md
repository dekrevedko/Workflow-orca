## ADDED Requirements

### Requirement: Ordinary concurrency bounds admitted physical attempts
A resource SHALL support a positive concurrent limit and optional positive class ceilings no greater than that limit. All applicable constraints SHALL be granted together or none. Host-local limits SHALL be independent across hosts and retained through physical return. Distributed limits SHALL count valid grants across all participating workers of one store incarnation, partition and resource.

#### Scenario: Separate host budgets and a common budget
- **WHEN** two hosts each configure four local slots and start eligible jobs
- **THEN** each can admit four independently and reset only its own state on restart
- **AND** the equivalent distributed configuration permits four valid grants in total even after worker replacement

#### Scenario: Slow traffic shares a resource
- **WHEN** a shared ceiling of four and a slow ceiling of two already admit two slow jobs
- **THEN** another slow job waits while two eligible regular jobs may enter
- **AND** separate resource keys configured at two and four instead have independent totals

#### Scenario: Timeout before physical return
- **WHEN** a body ignores cancellation and its logical result is fenced
- **THEN** its local grant remains occupied until physical return and any retry requires fresh capacity
- **AND** a returning failed body releases capacity before retry backoff without requiring a business outcome proof

### Requirement: Rolling start limits charge once per authorized entry
An ordinary policy SHALL support a positive maximum of physical dispatch authorizations over a positive rolling interval, alone or with concurrency. The total window SHALL cover all classes. Per-lane windows SHALL require a fixed concurrent ceiling with one active grant per stable logical lane. Lane and total rate scopes SHALL be mutually exclusive. Local accounting SHALL use monotonic host time and reset on restart. Distributed accounting SHALL use monotonic provider decision time and survive worker loss.

#### Scenario: Exact rolling boundary
- **WHEN** ten starts share the same timestamp under ten per minute
- **THEN** an eleventh is ineligible until the first timestamp is outside the interval open on the left and closed on the right
- **AND** eligibility at exactly sixty seconds schedules a fresh check even without a release

#### Scenario: Four independent logical lanes
- **WHEN** four lanes each allow ten starts per minute and one exhausts its allowance
- **THEN** other available lanes retain their own allowances for up to forty combined starts
- **AND** worker replacement does not change a distributed lane's history or imply affinity to a physical connection

#### Scenario: Replay, failure and uncertain entry
- **WHEN** a grant commits, its reply is lost, and recovery eventually authorizes a new physical dispatch for the same attempt
- **THEN** reading the old decision spends nothing and the two distinct authorizations spend two starts even if the first body never entered
- **AND** denied requests, capacity checks and wakes spend nothing while return, expiry and failure refund nothing

#### Scenario: Durable local dispatch reply is lost
- **WHEN** a host has reserved local capacity and a charge tentatively and the provider response is lost
- **THEN** no caller can use that reservation twice. Reconcile without holding a worker visit. A definite rejection releases the tentative reservation, a confirmed authorization retains its start charge, and a different host never inherits a local grant

### Requirement: Resource selection serves the oldest eligible occurrence
The coordinator SHALL order pending requests by stable sequence per budget and admit the oldest eligible request without bypass by a newer eligible arrival. It SHALL permit progress past a class or lane that cannot run and ensure bounded scans eventually consider every eligible waiter. A denied request SHALL hold no partial allocation.

#### Scenario: Competing branches and a hot producer
- **WHEN** two branches of one workflow and many newer instances compete for one key while the oldest slow request cannot fit
- **THEN** the oldest eligible request wins, pending branches retain distinct positions, and the slow request keeps its original priority when eligible
- **AND** continuing arrivals cannot starve an eligible older request

#### Scenario: Continued arrivals behind an ineligible prefix
- **WHEN** the oldest eligible waiter follows multiple pages of blocked requests and new requests arrive during every scan
- **THEN** tail arrivals alone cannot reset progress or bypass the prefix. Eligibility changes trigger revalidation of affected older requests before a grant. A worker lacking capability cannot consume a position

#### Scenario: Waiting for starts with spare capacity
- **WHEN** a request fits concurrency but lacks a rate allowance or is deferred by policy
- **THEN** the request holds no concurrency, path or worker slot and cannot consume a start until the complete decision succeeds
