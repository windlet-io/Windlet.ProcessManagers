# Windlet.ProcessManagers

The process managers of **Windlet**: what owns WHEN (`Windlet.Api/ARCHITECTURE.md`, "Process manager"). Each reads the
platform only through Windlet.Api's queries and acts only through its commands, with the platform's own credential.

## market-pm (`src/MarketPm`)

The market's clock, driven by what happens: it does not poll. It decides on its own process state (`MarketState`), every
live order with its floors and every node with its state, key and latest readings, and sends the market's platform-scope
commands on each account's route, naming itself as who each is for (`X-On-Behalf-Of: system:market-pm`). Its inputs:

- **The market's events**, on a LIVE KurrentDB subscription from the end of `$all`, filtered on the server to
  `WindletMarket-*` (and, for what came of an idle stretch's email alone, `WindletAccounting-Collaborating-*` and `WindletAccounting-ManagingAccount-*`), with no checkpoint (`MarketEvents`: a handler table keyed by event type, each read into what it
  changes: `JobQueuedV1`, `JobQueuedV2` (which adds the size's host memory floor) and `JobQueuedV3` (which adds the disk), `JobQueuedV4` (which adds the image's size, `ImageBytes`, as the platform's registry holds it), `JobQueuedV6` (which adds the network it asked for, `Network`), `JobQueuedV7` (which adds the port it asked for, `Port`), `JobQueuedV8` (which adds that it lands its results, `Land`), `JobQueuedV9` (an order by what it accepts, Windlet.Ui#141, an own card since Windlet.Ui#171, with the floors of what it asked for as the others carry them, and its `Accepted` offers, each with the device names its cards are matched by), `JobHeldToNodeV1` (the one node of its account the order runs on, the node whose own disk is its account's store, Windlet.Ui#288; the board's `held_to` after a restart), `JobQueuedV10` and `JobQueuedV11` (the eighth and ninth with node floors, Windlet.Ui#167, which place nothing since Windlet.Ui#234), `JobPlacedV1`, `JobPlacedV2` and `JobPlacedV3` (when and with what disk; the third places an order by an offer or a filter as one of its offers, Windlet.Ui#142), `OutputsStoredV1`, `OutputsStoredV2` (the same, with its archive's name and where each file begins, Windlet.Ui#247), `OutputsStoredV3` (the same, written by the node to the account's own store, with the store and its hash, Windlet.Ui#288) and `OutputFailedV1` (an output settled), `JobStoppingV1`, `JobRequeuedV1` (its node failed it before it started: queued again as the next attempt, the node never given it again), `JobFailedV1`, `JobStoppedV1`, the `NodeFactReportedV1` facts
  `JobStarted`, `JobFinished`, `JobFailed` and `JobStopped`, `NodeRegisteredV1`, `NodeStateChangedV1`, `NodeKeyReplacedV1`,
  `NodeKeyRevokedV1`, a fleet node's `NodeOnboardingStartedV1`, `NodeOnboardedV1`, `NodeOpenedV1`, `NodeClosedV1` and
  `NodeRetiredV1`, a node's `NodeIdledV1` (its idle stretch, by its `Since`) and `NodeIdleEndedV1` (Windlet.Ui#204), and a deleted stream; everything else is ignored). The same subscription takes the platform's settings stream,
  `WindletAccounting-ConfiguringPlatform-<PlatformTenantId>`: a `PlatformSettingSetV1` for `market.idle_node_seconds` is folded from its
  `Value`'s digits (Windlet.Ui#204), as a set, like every other event since the subscription was confirmed, never by reading the board again;
  every other setting is ignored.
- **The nodes' readings and the edge's pulse**, on a queue of its own on Windlet.Api's `windlet-readings` fan-out exchange
  (`RabbitMqReadings`: server-named, exclusive, deleted with the connection). A reading is when a node was last heard, its
  devices, the host memory its jobs share, its free disk (`freeDiskBytes`) and the most an order's image may take on it (`imageBoundBytes`), whether it offers an order a network (`jobNetwork`), a port (`jobPort`) and landing its results (`jobLand`), whether it is draining to upgrade itself (`draining`) and whether the edge holds it for its build's contract (`held`, Windlet.Ui#34); the pulse (`EdgePulse`, every `EdgePulseSeconds` of Windlet.Api's) says the edge is up and takes readings.
- **The clock**, only where a bound passes with nothing in between (`MarketTimes`: a silence, a queued order's wait, a
  job's deadline, a stop's grace, a placed order's `storage.input_seconds`, a pending output's `storage.output_seconds`, a free node's `market.idle_node_seconds`), and when a command held lapses.

`get-market-board` on the platform's tenant is read only to align: `AlignSettleSeconds` after the store subscription is confirmed
(on start, and after a drop, so what happened while it was not subscribed is on the board), with every event and reading
that arrived since the confirmation folded onto it, and once more `AlignAgainSeconds` later, in place of the first, with
the same folded onto it, for what the read model had not caught up with on the first read (an order queued or ended while
market-pm was not subscribed). Every fold is a set, so an event the board already showed changes nothing; what ended stays
gone though a late board still shows it, and a node keeps readings newer than the board's. Until it is aligned after a
confirmation it decides nothing. A dropped readings queue reads no board: it breaks the trust in a node's silence.
After every input it decides; between inputs it sleeps until the first moment the clock alone could change a decision.

| Decision | Command |
| --- | --- |
| a node heard within `NodeSilenceSeconds`, holding a key and not up | `mark-node-up` |
| a node up that holds no key (retired, or its key revoked): at once, whatever the readings, since nothing it sends is heard any more | `mark-node-lost` |
| a node up and unheard past `NodeSilenceSeconds`, once the readings have been trusted (the edge's pulse within `PulseFreshSeconds`, the readings queue live, the state aligned) for the whole bound | `mark-node-lost` |
| a placed order whose node is not up (or is lost on this look) | `fail-job`, `node-lost` |
| a queued order, oldest first, and the smallest free device meeting its floors, on a node of the order's own account (the board's `tenant_id`, Windlet.Ui#171: a team's orders run on its own cards, and another account's card of the same name never takes one), on the one node it is held to when it is held (`JobHeldToNodeV1`, the board's `held_to`, Windlet.Ui#288: its account's store is on that node's own disk), that never failed it (the board's `tried_nodes`); only a device whose reported `name` one of its accepted device names is (ignoring case and the spaces around it; from JobQueuedV9, or get-market-board's `accepted` after a restart), sent as `place-job` with that `Offer`, so an order that accepts none (by size, taken before Windlet.Ui#234) takes no device and ends `no-node-in-time`, and a requeued order is placed again by the same rule (memory, 3% short of the floor at most, which the driver keeps; compute API and version; a MIG instance before a whole card, the closest card before a bigger one, which it spills onto only once every smaller one that fits is taken) on a node that is up, holds a key, is on the market (a node of the fleet once opened, a node registered on an account until an administrator closes it; the board's `status`), and, when the order's size has a host memory floor, said in its readings how much host memory its jobs share, and that, less the floors of its live orders, its placements in flight and those decided before on the same read, still holds the order's; a node whose readings say none gives none (a build from before it said, which the edge holds anyway); never on a node draining to upgrade itself or one the edge holds for its build's contract (the board's and the readings' `draining` and `held`, Windlet.Ui#34) | `place-job` |
| a queued order with a disk (the board's `disk_bytes`) on a node whose readings say a free disk (`freeDiskBytes`): placed only where that, less the disks of the orders placed on it, those decided before on the same read and the outputs not yet stored or failed (the device is freed at the end, the upload still holds the disk), holds the order's; a node that says none is not checked | `place-job` |
| a queued order that asked for a network (the board's `network`, `JobQueuedV6`'s `Network`, Windlet.Ui#104) and a node whose readings do not say it offers one (`jobNetwork`, the board's `job_network`) | nothing on that node; an order no node can take ends unplaced once `market.queue_wait_seconds` has passed, at no charge |
| a queued order that asked for a port (the board's `port`, `JobQueuedV7`'s `Port`, Windlet.Ui#104) and a node whose readings do not say it offers ports (`jobPort`, the board's `job_port`: it says so while it holds its tunnel to the gateway) | nothing on that node; an order no node can take ends unplaced once `market.queue_wait_seconds` has passed, at no charge |
| a queued order that asked to land its results (the board's `land`, `JobQueuedV8`, Windlet.Ui#108) and a node whose readings do not say it offers that (`jobLand`, the board's `job_land`) | no `place-job` on that node; the order waits for one that does, or ends as any order nothing could take |
| a queued order and a node draining to upgrade itself (its readings' `draining`, the board's `draining`, Windlet.Ui#34) | nothing on that node: no order is placed on it while it drains, the ones it runs run to their end |
| a queued order and a node the edge holds for a build below the contracts the platform serves (its readings' `held`, the board's `held`, Windlet.Ui#34) | nothing on that node until its readings say it is served: the edge decides the hold from the contract, market-pm only reads it |
| a queued order whose image was sized from the platform's registry (the board's `image_bytes`, `JobQueuedV4`'s `ImageBytes`) on a node whose readings say an image bound (`imageBoundBytes`, the board's `image_bound_bytes`): placed only where the bound is the image's size or more, never pulled minutes into a bound it cannot pass (Windlet.Ui#62); a node that says none, or an image elsewhere, is not checked | `place-job` |
| a placed order not started past the platform setting `storage.input_seconds` (the board's `settings.storage_input_seconds`, 3600 when it names none), counted from `placed_at` | `fail-job` (`inputs-not-fetched`) |
| an output pending (an order that told `JobStarted` and ended `JobFinished`, `JobStopped` or a `JobFailed` saying `output_follows`, the board's `outputs`) past `storage.output_seconds` (7200 when the board names none) | `fail-job-output` (the API aborts the upload) |
| a queued order no node took within the platform's `market.queue_wait_seconds` (the board's `settings.market_queue_wait_seconds`, a day unless set; its `DeadlineSeconds` bounds the run only, Windlet.Ui#278), counted from when it was queued, or queued again after a node failed it (`requeued_at`) | `fail-job`, `no-node-in-time` (the market's reason then says no other node could take it) |
| a job running past its `DeadlineSeconds` | `stop-overdue-job` |
| a stop its node did not confirm within `StopGraceSeconds` | `end-unconfirmed-stop` |
| a node up (and not lost on this look), holding a key and on the market (the board's `status` open or none), with no order placed on it, no placement in flight to it and none decided on this look, free so for the platform setting `market.idle_node_seconds` or more (Windlet.Ui#204; the board's `settings.market_idle_node_seconds`, off at 0 or when it names none) and not told idle yet (the board's `idle_since`, `NodeIdledV1`) | `mark-node-idle`, with `Since`, since when it was free; once a stretch |
| a node up and told idle (`idle_since`) with an order placed on it, or one market-pm saw leave it later than the stretch says (it came and went between two reads) | `mark-node-active`; once a stretch. Never from free-since alone, which a start or a gap in the subscription moves with no order |
| a node whose idle stretch market-pm heard the market tell (`NodeIdledV1` on the subscription; `BoardNode.Mail`), whatever became of the node since, until Windlet.Accounting records what came of its email (`IdleNodeEmailedV1`, `IdleNodeEmailRejectedV1`) | `send-idle-node-email`, with `Since`, on the node's account's route, to Windlet.Accounting, which emails the account's people; again ten minutes after the API took it while nothing is recorded, for two hours |

Since when a node is free is market-pm's own process state, on no board (`BoardNode.FreeSince`, kept by `MarketState`): the moment the last order
placed on it ended, was requeued off it or was deleted, or the node came up, or it was opened, whichever is latest. Market-pm does not know how
long a node was free before it watched, so a node first seen at an alignment counts from that alignment, and every node counts again from a
store subscription confirmed after a drop, since an order placed and ended meanwhile was seen by nobody; a restart or a drop so delays a notice by
`market.idle_node_seconds` at most and never tells a node idle for longer than market-pm saw. A stretch told is the board's `idle_since`, set by
`NodeIdledV1` and cleared by `NodeIdleEndedV1`, and by the node closed, retired or no longer up, which the market ends with no event of its
own. Each of the two commands goes once a stretch: `mark-node-idle`'s id is the node and the `Since`, `mark-node-active`'s the node and the idle
stretch it ends, so a second send before its event is folded is the same command, and once folded nothing more is decided. The email of a stretch (`send-idle-node-email`) is asked when market-pm hears
`NodeIdledV1` on its subscription, and it stays owed until Windlet.Accounting records what came of it: market-pm reads `IdleNodeEmailedV1` and
`IdleNodeEmailRejectedV1` off the accounts' and the workspaces' streams (`MarketEvents.IdleMailStreams`), the only events of theirs it folds,
one a person, and the one that says nobody still waits (`StillOwed` 0) settles the stretch. A mail provider that decided nothing records nothing, so a command the API took is sent again
`IdleMail.Again` later (ten minutes), with the same id, and Windlet.Accounting emails nobody twice for a stretch; after `IdleMail.For` (two
hours from when the stretch was heard) it is asked no more, which is where an account with nobody to email ends, and a workspace whose last person owed left or lost the admin role between two asks (no record then reads 0; the asks in between email nobody). `NodeIdleEndedV1` drops what
is owed, and the same stretch heard again (an alignment folds it twice) owes nothing new. A stretch an alignment shows already told is not
mailed, so a restart mails nobody twice, and one told while market-pm was down, or still owed when it stopped, is mailed to nobody: what is
owed is process state, on no board.

The decisions are one pure function (`MarketDecisions`), the board and the clock in, the commands out. Each command's id
is made from what it is for (and the order's attempt past the first), and the market guards each on its own stream, so a second read never makes a second
placement or stop. Sends never hold the loop: a decision's commands go to the API in the background, one order's or node's
in turn and the others side by side, and each answer comes back to the loop as an input, so one the API is slow to answer
(it waits on the market for an event that never comes) delays no other decision. One call takes at most `CallSeconds`, a read's
retries included, above the API's own `SettleSeconds` (20) for a command it confirms in the store, so the API's answer is
read rather than cut off; a command goes once per call, and one the API did not take is the loop's to send again (Windlet.Ui#187). A command being sent is not sent again until
answered, nor within `ResendSeconds` once taken; a placement holds its device and its order from its send until its event
arrives (`DispatchLedger`), so no two orders land on one device. A send that fails is logged and counted, and tried again once
`RetrySeconds` pass, twice as long after each failure in a row, an hour at most: there is no dead-letter path.

A node's silence counts only while the readings are trusted (`TelemetryWatch`): the edge's pulse within
`PulseFreshSeconds`, market-pm's readings queue live and its state aligned, for the whole silence bound. An outage of the edge (its pulse
goes stale), a dropped queue (a reading sent meanwhile is gone) or market-pm's own start never loses a node that was talking.

## invitation-pm (`src/MarketPm/InvitationProcessManager.cs`, in market-pm's host)

Every invitation to a workspace is emailed. Its loop is market-pm's: `MemberInvitedV1` and what settles an invitation on a live
subscription filtered to `WindletAccounting-Collaborating-*`, and `list-unsent-invitations` on the platform's tenant when that
subscription is confirmed and once more a little later (`AlignSettleSeconds`, `AlignAgainSeconds`), for what was invited while it was
down. An invitation waits until its email is recorded as sent or refused, it is joined, declined or cancelled, its workspace closes or
it expires. Its only output is `send-invitation-email`, sent in the background and naming itself (`X-On-Behalf-Of:
system:invitation-pm`); Accounting owns the provider and records what came of it. A command taken with nothing recorded is sent again
after ten minutes, since a provider that decided nothing records nothing, and one the API did not take after `RetrySeconds`, doubled
on each failure in a row up to an hour. At most `InvitationEmailsPerDay` different invitations go out a day, counted by this process,
so a restart starts the count again; the rest wait for the next day. It reads and sends nothing until `InvitationEmailsEnabled`, which
goes on once the platform has its sending domain and key.

## support-email-pm (`src/MarketPm/SupportEmailProcessManager.cs`, in market-pm's host)

Every answer to a person is emailed, through the same loop (`DueProcessManager`, `DueQueue`). `SupportReplyPostedV3` and what settles it
on a live subscription filtered to `WindletAccounting-ManagingAccount-*`, and `list-unsent-support-replies` on the platform's tenant when that
subscription is confirmed and once more a little later. An answer waits until its email is recorded as sent or refused, its account closes or
a week has passed since it was posted. Its only output is `send-support-reply-email`, naming itself (`X-On-Behalf-Of: system:support-email-pm`),
with an id made from the answer; at most `SupportEmailsPerDay` different answers go out a day. It goes on and off with invitation-pm, on
`InvitationEmailsEnabled`, since what that says is whether the platform has its sending domain.

## expiry-pm (`src/MarketPm/ExpiryProcessManager.cs`, in market-pm's host)

What is stored is deleted once it was kept as long as its own value, its account's or the platform's `storage.keep_days` says (Windlet.Ui#248),
through the same loop. It aligns on `list-expiring-storage` on the platform's tenant, the first to expire first, and sleeps until the first
is due (`IDue.DueAt`), never on an interval. Its only output is `expire-storage` (`Key` or `Order`, naming itself, `X-On-Behalf-Of:
system:expiry-pm`), its id the item and the moment it expires; the edge reads the expiry again and refuses one not due (`NOT_DUE`).
An item waits until its deletion is recorded: `ObjectDeletedV1` on `WindletAccounting-ManagingAccount-*`, `OutputForgottenV1` or
`OutputExpiredV1` on `WindletMarket-Ordering-*`. What may move an expiry, an object or an output stored or its value set, or
`storage.keep_days` set for an account or the platform (`WindletAccounting-ConfiguringPlatform-*`), has the list read again
`AlignAgainSeconds` later, one read for every change before it, with what arrives meanwhile folded onto it. At most `ExpiriesPerDay`
different items expire a day. It reads and sends nothing until `ExpiryEnabled`.

## Settings

The `ProcessManager` section, from the environment (`ProcessManager__BaasApiKey` and so on): `BaasApiUrl`, `BaasApiKey`
(the platform's credential, Windlet.Api's `PlatformApiKey`, never in a file), `PlatformTenantId` (`platform-001`),
`ReadingsExchange` (`windlet-readings`), `AlignSettleSeconds` (2: what happened just before the confirmation reaches the
board, the read model, a moment late), `AlignAgainSeconds` (15), `NodeSilenceSeconds` (90), `StopGraceSeconds` (30),
`PulseFreshSeconds` (30), `ResendSeconds` (30), `RetrySeconds` (5), `CallSeconds` (25), `DispatchEnabled` (off: it
decides and logs what it would send), `InvitationEmailsEnabled` (off), `InvitationEmailsPerDay` (200), `SupportEmailsPerDay` (200), `FundingDrawsEnabled` (off), `FundingDrawsPerDay` (10000), `ExpiryEnabled` (off), `ExpiriesPerDay` (10000). The KurrentDB and RabbitMQ connection strings are the flat `EVENTSTORE_LINK` and
`BUS_LINK` every Windlet component is given, from the environment (the testbed's local ones in
`appsettings.Development.json`, as every Windlet component has them). It refuses to start without the API, its
credential, the event store and the broker. One replica runs it.

## Build and run

```bash
bash scripts/gate.sh
dotnet run --project src/MarketPm
```

`src/Tests` covers the decisions, the due times, the trust, the ledger, the idle nodes and the board over made-up boards, the events and
readings read from the payloads the Market and Windlet.Api send, the state's folds, the API client against a fake wire,
and the whole loop on a fake clock against fake subscriptions (the board read only on a confirmation and once after, an
event decided on with no read, the retry, a node lost only after a whole bound of trusted readings, a stale pulse or a
dropped queue breaking the trust, a dropped subscription deciding nothing until aligned again). The whole loop is proven on the workspace testbed
(`Windlet.Api/TESTBED.md`).
