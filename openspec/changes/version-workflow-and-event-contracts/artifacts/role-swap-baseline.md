# Role-swap baseline

At design revision 9ee9ec1d, the unchanged execution-owner binaries used by the in-memory integration suite were exercised against PostgreSQL 17 with two independent Durable hosts. The probe registered the first version, waited for terminal output, registered another definition under the same ID/version and tried to read the original state. Acceptance criteria AC-654–656, CR-080, DU-080, PR-080 and document 17 require rejection at registration.

| Change | Same plan hash | First host | Second host |
|---|---|---|---|
| State int to string, input string, output int | Yes | Conflict | Registered, then JsonException while decoding 2500 |
| Input string to int, state int, output string | Yes | Conflict | Registered |
| Input Count to Amount and state Amount to Count, both records with one integer Value | Yes | Original registered | Registered, read Count(25) from the completed Amount state |
| Added a delay | No | Conflict | Conflict |

The registration result on the second host is the regression criterion. Checking only the exception would miss the silent same-shape case. Existing local state and handle guards already rejected the primitive role swaps. Neither the old fingerprint nor an equal wire schema suffices for stored workflow roles.

## Recheck with catalog enabled

The same two-host probe on PostgreSQL 17 returned the original 2500 state and output, then rejected each alternate registration with Conflict on both hosts. The two nominal DTOs retained the same structural fingerprint. Opening the other DTO now failed with WorkflowDefinitionRegistrationConflictException before state decode. The structural-change negative control still reported a different fingerprint and Conflict. The regression runs in DefinitionContractTests.
