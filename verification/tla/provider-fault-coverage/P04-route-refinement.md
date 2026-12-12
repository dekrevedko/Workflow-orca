# P04 — stable native client route refinement

The original P04 design requires client A and its endpoint to survive the real
database-process crash. Development passed that schedule, but repeated controls
exposed a setup race: a Windows free TCP port can already be allocated inside
Docker's host namespace. One SQL restored flank failed at initial container
networking with `address already in use`; an initial PG readiness timeout also
received no qualification credit. These are setup failures, not intended reds.

Use Docker's random host-port allocation on an owned small TCP forwarding
container, connected to the owned database through a unique disposable Docker
network and the database's network alias. Pin the forwarder image tag to
`alpine/socat:1.8.1.3`, retain its actual image ID, and use one per-case TCP port
inside the network. Its public host/port is resolved once before constructing A.
Only the database container is SIGKILLed/restarted; the forwarding container
continues running. All control, original-client and recovery connections keep
the original forwarding endpoint. No fixed host-port preselection or retry of
an already admitted native schedule is needed.

Independently inspect both containers before the cut, while the database is
non-running with exit 137, and after restart. Require the forwarding container's
same ID/image/running state/port bindings and actual mapped public endpoint at
all three observations, and require the database's same ID/image/data mount plus
changed native boot and original database GUID/OID/marker. The database's unused
direct published port may be randomly reassigned by Docker; it is not client A's
route and must not be substituted into A. Record the network/target alias/port
and all actual joined Docker inspection/kill commands.

The stopped-engine fresh login must still fail through that same live forwarding
route, with an actual non-timeout native transport diagnostic. The original
staged writer must fail independently. The complete pre-initialization native
frame, request-time expiry, stale attempts and cold public recovery gates remain
the approved P04 oracles. This adds no packet-level COMMIT-ack, host-replacement,
network-partition or production proxy claim. Dispose original clients first,
then the forwarding/database containers, owned network and named data volume.

The fixture follows Testcontainers' documented random host-port allocation and
network-alias approach. Source: https://dotnet.testcontainers.org/api/create_docker_network/.
