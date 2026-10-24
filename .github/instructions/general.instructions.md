# Windlet.ProcessManagers: the rules every change is held to

Windlet.ProcessManagers holds Windlet's process managers, market-pm first: what owns WHEN, whose only output is commands.
The kinds of component are `Windlet.Api/ARCHITECTURE.md`. How a change gets from a requirement to production, for the
Windlet repositories together, is the workspace's lifecycle,
[`Windlet.Api/SDLC.md`](https://github.com/Amarcode-Studios/Windlet.Api/blob/main/SDLC.md); these are the rules of this
repository's own that it holds every change to, and what its reviewer reads with it.

## Design rules

- Commands only, through Windlet.Api: the platform's credential (`X-Api-Key`) on `/api/best/tenants/{tenant}/commands`,
  each command on the API's allow-list and `x-scope: platform`, naming who it is for (`X-On-Behalf-Of`; a step nobody
  started names the process manager, `system:<name>`). Never a queue, a store or an index directly.
- Reads only through Windlet.Api's queries. A read that fails decides nothing: never an empty market.
- It MAY hold a LIVE KurrentDB subscription (from the end, filtered on the server to the streams it reacts to, no
  checkpoint) behind an abstraction it owns (`IMarketEvents`), with a handler table keyed by event type: the event says
  WHEN to look, never what is so. Every look reads the board, each confirmed subscription makes one, and the tick makes
  one once `TickSeconds` have passed since the last one ended, so nothing that happened while it was down or not subscribed is lost.
- Every command's id is made from what it is for, and the component guards it on its own stream, so a second read never
  makes a second placement or stop. A send that fails is logged and counted; the next tick is the retry. There is no
  dead-letter path. What was sent is not sent again within the resend window, and what it holds in flight (a device
  placed on) is held until the board shows it.
- A decision on silence counts only while what reports the silence is current: market-pm loses no node unless the
  telemetry's pulse has been fresh and caught up for the whole silence bound.
- Decisions live in pure classes, the clock passed in (`MarketDecisions`, `TelemetryWatch`, `DispatchLedger`); the
  loop only moves bytes between the API, the subscription and them.
- Its own host: a generic host with no web server, on the runtime image, one resident `BackgroundService` per process
  manager, one replica. Its packages are hosting, HTTP resilience and the KurrentDB client for the subscription. It
  refuses to start without its settings, and it ships dark (`DispatchEnabled` off) until cut over.
- No secret in any file of the repository: the platform's credential and `EVENTSTORE_LINK` come from the environment;
  the one link in a file is the testbed's local KurrentDB in the Development settings, as in every Windlet component.

## Build

- The decision (a pure class and its tests, the clock passed in) → the client (a query or command against the fake wire)
  → the service → README.
- The whole loop is proven on the workspace testbed (`Windlet.Api/TESTBED.md`).
- A failing count is never reported as passing.
