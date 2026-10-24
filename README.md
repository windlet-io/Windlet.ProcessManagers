# Windlet.ProcessManagers

The process managers of **Windlet**: what owns WHEN (`Windlet.Api/ARCHITECTURE.md`, "Process manager"). Each reads the
platform only through Windlet.Api's queries and acts only through its commands, with the platform's own credential.

## market-pm (`src/MarketPm`)

The market's clock. On each look it reads `get-market-board` on the platform's tenant (every live order with its
floors, every node with its state and latest readings, the telemetry's pulse), decides, and sends the market's
platform-scope commands on each account's route, naming itself as who each is for (`X-On-Behalf-Of: system:market-pm`).

It looks on start, `SettleMilliseconds` after one of the market's events, and otherwise once `TickSeconds` have passed
since the last look ended, for what time decides (a silence, a deadline, a stop's grace). The events come on a LIVE KurrentDB subscription from the end of
`$all`, filtered on the server to `WindletMarket-*`, with no checkpoint (`MarketEvents`: a handler table keyed by event
type; `JobQueuedV1`, `JobFailedV1`, `JobStoppedV1`, `NodeFactReportedV1`, `NodeStateChangedV1`, `NodeRegisteredV1`,
`NodeKeyReplacedV1` and `NodeKeyRevokedV1` wake it, everything else is ignored). An event is only the signal of WHEN: every
look reads the whole board, so what happened while it was down or not subscribed is read on the first look after, and
each confirmed subscription (on start, after a drop) makes one. Events that arrive together, or during a look or its
settle wait, make one more look, `SettleMilliseconds` after the look before it ends; never two at once.

| Decision | Command |
| --- | --- |
| a node heard within `NodeSilenceSeconds`, holding a key and not up | `mark-node-up` |
| a node up and unheard past `NodeSilenceSeconds`, once the telemetry has been current (its pulse within `PulseFreshSeconds` and caught up) for the whole bound | `mark-node-lost` |
| a placed order whose node is not up (or is lost on this look) | `fail-job`, `node-lost` |
| a queued order, oldest first, and a free device meeting its floors (memory, compute API and version) on a node that is up and holds a key | `place-job` |
| a queued order no node took within its `DeadlineSeconds`, else `QueueWaitSeconds` | `fail-job`, `no-node-in-time` |
| a job running past its `DeadlineSeconds` | `stop-overdue-job` |
| a stop its node did not confirm within `StopGraceSeconds` | `end-unconfirmed-stop` |

The decisions are one pure function (`MarketDecisions`), the board and the clock in, the commands out. Each command's id
is made from what it is for, and the market guards each on its own stream, so a second read never makes a second
placement or stop. A command sent is not sent again within `ResendSeconds`; a placement holds its device and its order
until the board shows it (`DispatchLedger`), so no two orders land on one device while the read model catches up. A
send that fails is logged and counted, and the next tick is the retry: there is no dead-letter path.

A node's silence counts only while the telemetry is trusted (`TelemetryWatch`): an outage of Windlet.Telemetry or of
the API (a board it could not read), a queue behind, or market-pm's own start, never loses a node that was talking.

## Settings

The `ProcessManager` section, from the environment (`ProcessManager__BaasApiKey` and so on): `BaasApiUrl`, `BaasApiKey`
(the platform's credential, Windlet.Api's `PlatformApiKey`, never in a file), `PlatformTenantId` (`platform-001`),
`TickSeconds` (2), `NodeSilenceSeconds` (90), `StopGraceSeconds` (30), `QueueWaitSeconds` (900), `PulseFreshSeconds` (30),
`ResendSeconds` (30), `SettleMilliseconds` (500: the event reaches the board, the read model, a moment after the store),
`DispatchEnabled` (off: it decides and logs what it would send). The KurrentDB connection string is the flat
`EVENTSTORE_LINK` every Windlet component is given, from the environment (the testbed's local KurrentDB in
`appsettings.Development.json`, as every Windlet component has it). It refuses to start without the API, its
credential and the event store. One replica runs it.

## Build and run

```bash
bash scripts/gate.sh
dotnet run --project src/MarketPm
```

`src/Tests` covers the decisions, the telemetry watch, the ledger and the board over made-up boards, the API client and
the tick against a fake wire, and the loop against fake events (an event wakes a look, one it ignores does not, a dropped
subscription is made again and its confirmation is a look). The whole loop is proven on the workspace testbed
(`Windlet.Api/TESTBED.md`).
