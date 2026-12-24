# Anti-cheat service

Part of the [server](../server.md) docs.

The community server can call a separate, closed **anti-cheat service** that the operator runs beside it ([deploy](../deploy.md#anti-cheat-service), [ADR 0013](../adr/0013-a-closed-anti-cheat-service-beside-the-server.md)). The service is not part of this repository, is not compiled into the server and has its own storage. The server passes it bytes and a few facts and applies the decisions that come back: a hunt is shown, shadowed or held, and a player can be limited to solo play. The server holds no rule that decides any of this, and how the service decides is not described here. Calls go only from the server to the service; the service never calls the server and publishes no port. With the mode `off`, the default, the server is complete without it.

The settings, the calls with their times, caps and signatures, what they carry about a player, the routes the service adds and their limits: [server.md](../server.md#anti-cheat-service). The three keys are also in its [settings table](../server.md#run-it). This page has the modes, what is stored, what a decision does and what the operator can do.

## Modes

| | `off` (default), or no service address | `observe` | `enforce` |
|---|---|---|---|
| Calls to the service | none; no client, queue, relay route or background loop exists | all four (`start`, `relay`, `sync`, `forget`) | all four |
| Launch reply | as without the service | may carry the service's extra fields | may carry the service's extra fields |
| Decisions from the service | none arrive | stored | stored and applied |
| Boards | unfiltered, stored decisions ignored | unfiltered, stored decisions ignored | shadowed hunts left out for others |
| Service down: launch | - | starts without the extra fields after at most 2 s | same |
| Service down: heartbeat | - | no effect | no effect |
| Service down: relayed request | - | 503 | 503 |
| Service down: stored decisions | - | - | stored ones stay, no new ones arrive; a solo-only limit still ends on time |

A launch made while the service is down is not told to it later. The routes the service adds are data routes to the [session guard](sign-in.md#session-guard).

## What is stored

The server's database holds, by keyed hashes where a player or hunt is named: each hunt's mark (shown, shadowed or held), the solo-only limits, the brought harvests, the operator-made decisions on them and the times of deleted accounts. Decisions are stored in `observe` and `enforce` and stay when the mode is `off` again. What each table holds, which of two decisions counts, how long rows stay and what an account delete leaves: [Anti-cheat decisions](../server.md#anti-cheat-decisions). A service that loses its storage sends no new decisions and the stored ones stay.

With the effects, the server also keeps the owner's own view apart from what others see (`bests_own`, `competition_entries_own`, `event_counts.own`, `accounts.shown_hunterscore`).

## Shadowed hunt

In `enforce`, others do not see a [shadowed hunt](../../GLOSSARY.md#anti-cheat). Its owner still sees it on their own views.

| Left out for others | Kept |
|---|---|
| species boards and their windows, bests, seasons, Hall of Fame | missions and minigames |
| the event board and its community total | the owner's own event prize |
| competitions and their prizes | referral rewards |
| the Discord trophy feed (a post already made is removed) | achievements and wallet |
| the HunterScore ranking; a profile's HunterScore, ranks and statistics | the hunt's pages and score sheets |
| Discord roles | |

A prize already paid stays paid, and a removed Discord post does not come back when the hunt is shown again. Setting and clearing the mark needs no restart.

A **held hunt** stays on the boards. Its trophy post waits, and the competition prize dry run names it.

## Brought harvests

In multiplayer, a harvest that one player's game brought to another is stored with who brought it ([Anti-cheat decisions](../server.md#anti-cheat-decisions) says when and how its state follows the decisions). In `enforce`, one that is left out is off the boards for others, like a shadowed hunt's; the shooter still sees it. Because an honest shooter can lose a harvest this way, the operator can list and restore them ([Operator](#operator)).

## Solo-only player

A solo-only player cannot play with others until the time the decision names: they cannot join a game, and nobody can join a game they host. They, and whoever tries to join them, get the usual "The host is not ready yet" answer. A running game is not ended.

## Operator

A deployed server has no admin listener, so these are commands (`docker compose exec -T server dotnet server.dll admin ...`); they work in every mode.

| Command | |
|---|---|
| `admin player-ref` | which account a hash the service names is ([Who is a hash](../server.md#anti-cheat-service)) |
| `admin brought-harvests <hash>` | the harvests that player's game brought to others ([Anti-cheat decisions](../server.md#anti-cheat-decisions)) |
| `admin restore-brought <hash>` | none of them is left out any more (same section) |

The first two have an [admin API](../server.md#admin-api) route too.
