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
- Driven by what happens, never by polling. It MAY hold a LIVE KurrentDB subscription (from the end, filtered on the
  server to the streams it reacts to, no checkpoint) behind an abstraction it owns (`IMarketEvents`), with a handler table
  keyed by event type, and MAY consume Windlet.Api's readings exchange on a queue of its own deleted with its connection
  (`IReadings`): readings and the edge's pulse are transient, never on a stream. Its process state is folded from them.
- It reads the board only to align: once its store subscription is confirmed (on start, after a drop), with what arrived
  since the confirmation folded onto it, and once more a little later in place of the first, the same folded onto it. Until aligned after that confirmation
  it decides nothing, so nothing that happened while it was down or not subscribed is lost. A readings queue that drops
  reads nothing: it breaks the trust in a node's silence instead. Every fold is a set, never a toggle.
- The clock wakes it only where a bound passes with nothing in between (`MarketTimes`: a silence, a wait, a deadline, a grace, a placed order's `storage.input_seconds`, a pending output's `storage.output_seconds`, a free node's `market.idle_node_seconds`, each read off the board's `settings`), or a command held lapses.
- A node up, holding a key and on the market, with nothing placed on it nor being placed, free for the platform setting `market.idle_node_seconds` (behavioralstate/spec#333; the board's `settings.market_idle_node_seconds`, folded from its `PlatformSettingSetV1` as a set, `MarketChange.IdleNotice`; off at 0 or none) is told idle (`mark-node-idle`, with `Since`), and one told idle (the board's `idle_since`, `NodeIdledV1`) with an order placed on it, or one market-pm saw leave it later than the stretch says (`BoardNode.OrderLeftAt`, moved only by an order ending, requeued or deleted, never by a start or a gap), is told active (`mark-node-active`), each once a stretch: the id is the node and the stretch. Since when a node is free is process state on no board (`BoardNode.FreeSince`): from when the last order left it, it came up or it was opened, as market-pm itself saw, so from the alignment that first shows it and again from a subscription confirmed after a drop (`MarketState.Watch`), never from before it watched. Closing, retiring or losing a node clears its idle stretch in the fold, as the market ends it with no event. A stretch heard told on the subscription (`NodeIdledV1`) is emailed: `send-idle-node-email` to Windlet.Accounting on the node's account's route, owed (`BoardNode.Mail`) until that component records what came of it (`IdleNodeEmailedV1` or `IdleNodeEmailRejectedV1` on `MarketEvents.IdleMailStreams` with `StillOwed` 0, `MarketChange.IdleMailSettled`) or `NodeIdleEndedV1` arrives; a command the API took is asked again after `IdleMail.Again` and no later than `IdleMail.For` from when the stretch was heard, never on the ledger's resend window. It is never set from an alignment nor by the same stretch heard twice (`BoardNode.MailDoneSince`), so a restart mails nobody twice, and who is emailed is the accounts' component's to decide, never market-pm's.
- Placement keeps a node's room for disks: its readings' `freeDiskBytes` less the disks of the orders placed on it and of the outputs not yet stored or failed (`MarketState` keeps those from `OutputsStoredV1`/`OutputFailedV1`; an order taken before disks, with no `DiskBytes`, expects no output); a node that says none is not checked.
- Placement skips a node draining to upgrade itself (its readings' `draining`, the board's `draining`; spec#134): nothing new is placed on it, and the orders it runs are left to end.
- Placement skips a node the edge holds (its readings' `held`, the board's `held`; spec#134): Windlet.Api decides the hold from the node's contract, market-pm reads the bool and never the contract. A node whose readings name no host memory gives no order with a host floor.
- Placement holds an order's image to a node's image bound: an order whose image was sized from the platform's registry (`JobQueuedV4`'s `ImageBytes`, the board's `image_bytes`) goes only to a node whose readings' `imageBoundBytes` is that size or more (`Fit.HoldsImage`, the same rule as Windlet.Api's `Placement.HoldsImage`); a node that says none, or an image not sized, is not checked.
- While the platform setting `market.own_nodes_only` holds (behavioralstate/spec#290, the private fleet; the board's
  `settings.market_own_nodes_only`), placement gives an order only to a node whose `tenant_id` is the order's, the same rule as
  Windlet.Api's `Placement.Own`. The setting comes with the board, and a `PlatformSettingSetV1` for it on the platform's settings
  stream (`MarketEvents.SettingsStream`) is folded from its own `Value` as a set (`MarketChange.OwnNodesOnly`), never by reading the
  board again: the index may not have projected it yet. An order taken by its account's own card (spec#291: it accepts the offer
  `own`, `BoardOffer.Own`, at no price) is held to the same rule whatever the setting says, so a stranger's card of the same name never
  runs it for nothing.
- Placement holds an order with node floors (behavioralstate/spec#287; `JobQueuedV10`/`V11`'s `ImageRoomFloorBytes` and `DownloadFloorBytesPerSecond`, the board's `image_room_floor_bytes` and `download_floor_bytes_per_second`) to a node that meets them: the lower of its readings' `imageBoundBytes` and `imageRoomBytes` (the board's `image_bound_bytes` and `image_room_bytes`) is the image room floor or more, met while an order is placed on the node, whose image is what fills its room (`Fit.HasImageRoom`), and its readings' `downloadBytesPerSecond` (the board's `download_bytes_per_second`) is the link floor or more (`Fit.HasLink`); a node that said none meets none, and an order with no floor is not checked. The same rule as Windlet.Api's `Placement.HasImageRoom` and `Placement.HasLink`.
- Placement holds an order that asked for a network to a node that offers one: an order with `Network` (`JobQueuedV6`, the board's `network`) goes only to a node whose readings say `jobNetwork` (the board's `job_network`), and a node that said nothing offers nothing; an order no node can take ends failed `no-node-in-time` at its wait, at no charge. The same rule as Windlet.Api's `Placement.GivesNetwork`. So is one that asked for a port (`Port`, `JobQueuedV7`, the board's `port`), to a node whose readings say `jobPort` (the board's `job_port`), as `Placement.GivesPort`, and one that asked to land its results (`Land`, `JobQueuedV8`, the board's `land`), to a node whose readings say `jobLand` (the board's `job_land`), as `Placement.GivesLand`.
- Every command's id is made from what it is for, and the component guards it on its own stream, so a second send never
  makes a second placement or stop. A send never holds the loop: commands go to the API in the background, one order's or
  node's in turn, and each answer comes back as an input. A send that fails is logged and counted, and tried again once
  the retry window passes, doubled after each failure in a row up to an hour. There is no dead-letter path. What is being
  sent is not sent again until answered, nor within the resend window once taken, and what it holds in flight (a device
  placed on) is held from the send until its event arrives.
- A decision on silence counts only while what reports the silence is current: market-pm loses no node for its silence
  unless the edge's pulse has been fresh, its readings queue live and its state aligned for the whole silence bound. A
  node up that holds no key (revoked or retired) is lost at once, whatever the telemetry: nothing can authenticate as it.
- An order is placed on the smallest free device that meets its floors, whatever the node, ties in the board's order; it
  spills onto a bigger device only when every smaller one that fits is taken. A device meets a memory floor 3% short of it
  (`Fit.MemoryTolerancePercent`, the same as Windlet.Api's `Placement`, which answers get-menu): what the driver keeps never
  takes a card off its size. A node sells every size its devices and host memory meet; an order by an offer or a filter
  takes only a device whose reported name one of its accepted offers lists (spec#253).
- Decisions live in pure classes, the clock passed in (`MarketDecisions`, `MarketState`, `MarketTimes`, `TelemetryWatch`,
  `DispatchLedger`); the loop only moves bytes between the API, the subscriptions and them.
- Its own host: a generic host with no web server, on the runtime image, one resident `BackgroundService` per process
  manager, one replica. Its packages are hosting, HTTP resilience, the KurrentDB client for the subscription and the
  RabbitMQ client for the readings. It
  refuses to start without its settings, and it ships dark (`DispatchEnabled` off) until cut over.
- No secret in any file of the repository: the platform's credential, `EVENTSTORE_LINK` and `BUS_LINK` come from the
  environment; the only links in a file are the testbed's local KurrentDB and broker in the Development settings, as in
  every Windlet component.

## Build

- The decision (a pure class and its tests, the clock passed in) → the client (a query or command against the fake wire)
  → the service → README.
- The whole loop is proven on the workspace testbed (`Windlet.Api/TESTBED.md`).
- A failing count is never reported as passing.

## Logs

- Logs leave the host twice: the console stays one readable line for people (`kubectl logs`, the testbed), and `AddShippedLogs` sends the same lines over OTLP to the log store when `OTEL_EXPORTER_OTLP_ENDPOINT` is set (the IaC sets it, with `OTEL_SERVICE_NAME` and `service.namespace=windlet`); unset, nothing ships. The store's format never touches the console. Lines outlive the pod for 14 days: read them with `get-log-summary` and `list-log-lines`.
