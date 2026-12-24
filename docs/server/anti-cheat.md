# Anti-cheat service

Part of the [server](../server.md) docs.

The community server can call a separate, closed **anti-cheat service** that the operator runs beside it ([deploy](../deploy.md#anti-cheat-service), [ADR 0013](../adr/0013-a-closed-anti-cheat-service-beside-the-server.md)). The service is not part of this repository, is not compiled into the server and has its own storage. The server passes it bytes and a few facts and applies the decisions that come back: a hunt is shown, shadowed or held, and a player can be limited to solo play. The server holds no rule that decides any of this, and how the service decides is not described here. Calls go only from the server to the service; the service never calls the server and publishes no port. With the mode `off`, the default, the server is complete without it.

The settings, the calls with their times, caps and signatures, what they carry about a player, the routes the service adds and their limits: [server.md](../server.md#anti-cheat-service). Its four keys (`attestation`, `attestation_service`, `attestation_service_secret_file` and `attestation_keep_days`, how long after an account's deletion the decisions still name it by its hashes) are in the [settings table](../server.md#run-it). This page has the modes, what is stored, what a decision does and what the operator can do.

## Modes

| | `off` (default), or no service address | `observe` | `enforce` |
|---|---|---|---|
| Calls to the service | none; no client, queue, relay route or background loop exists | all four (`start`, `relay`, `sync`, `forget`) | all four |
| Launch reply | as without the service | may carry the service's extra fields | may carry the service's extra fields |
| Decisions from the service | none arrive | stored | stored and applied |
| Boards | unfiltered, stored decisions ignored | unfiltered, stored decisions ignored | shadowed hunts and left-out brought harvests left out for others |
| Service down: launch | - | starts without the extra fields after at most 2 s | same |
| Service down: heartbeat | - | no effect | no effect |
| Service down: relayed request | - | 503 | 503 |
| Service down: stored decisions | - | - | stored ones stay, no new ones arrive; a solo-only limit still ends on time |

A launch made while the service is down is not told to it later. The routes the service adds are data routes to the [session guard](sign-in.md#session-guard).

## What is stored

The server's database holds each hunt's mark (shown, shadowed or held) on the hunt's own row, which names the account. The solo-only limits (`solo_players`), the decisions on brought harvests (`brought_decisions`) and the times of deleted accounts (`decision_deletions`) name a player by keyed hash only. A brought harvest (`brought_harvests`) names the player who brought it, and that player's hunt, by hash, and the shooter by account id, with the kill and the shooter's hunt. Decisions are stored in `observe` and `enforce` and stay when the mode is `off` again. What each table holds, which of two decisions counts, how long rows stay and what an account delete leaves: [Anti-cheat decisions](../server.md#anti-cheat-decisions). The stored decisions stay, whatever happens to the service's own storage.

## What a decision does

Only in `enforce`. What a [shadowed hunt](../../GLOSSARY.md#anti-cheat), a held hunt, a left-out brought harvest and a solo-only limit change, for others and for the player, and what they leave as it is: [What a decision changes](../server.md#what-a-decision-changes).

- A solo-only player is known by the hash of the Steam id, so deleting the account and signing in again does not end the limit. Who tries to play with them gets the answer for a host who is not ready ([Multiplayer](multiplayer.md)).
- A brought harvest is one that a player's game brought to another player in multiplayer. Because an honest shooter can lose a harvest this way, the operator can list and restore them.

A server started in another mode than before fills the boards again before it serves ([downtime](../deploy.md#anti-cheat-service)).

## Operator

A deployed server has no admin listener, so these are commands (`docker compose exec -T server dotnet server.dll admin ...`); they work in every mode.

| Command | |
|---|---|
| `admin player-ref` | which account a hash the service names is ([Who is a hash](../server.md#anti-cheat-service)) |
| `admin brought-harvests <hash>` | the harvests that player's game brought to others ([Anti-cheat decisions](../server.md#anti-cheat-decisions)) |
| `admin restore-brought <hash>` | none of them is left out any more (same section) |

The first two have an [admin API](../server.md#admin-api) route too.
