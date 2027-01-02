# Anti-cheat service

For the operator of a server and for new contributors: what the server does with the anti-cheat service, its modes and the operator's commands. It is part of the [server](../server.md) docs.

The community server can call a separate, closed **anti-cheat service** that the operator runs beside it ([deploy](../deploy.md#anti-cheat-service), [ADR 0013](../adr/0013-a-closed-anti-cheat-service-beside-the-server.md)). The service is not part of this repository, is not compiled into the server and has its own storage. The server passes it bytes and a few facts and applies the decisions that come back: a hunt is shown, shadowed or held, and a player can be limited to solo play. The server holds no rule that decides any of this, and how the service decides is not described here. Calls go only from the server to the service; the service never calls the server and publishes no port. With the mode `off`, the default, the server is complete without it.

The settings, what the calls carry about a player and their limits are in [server.md](../server.md#anti-cheat-service).

## Modes

| | `off` (default), or no service address | `observe` | `enforce` |
|---|---|---|---|
| Calls to the service | none | yes | yes |
| Decisions | none arrive; stored ones change nothing for players | stored | stored and applied |
| Boards | unfiltered | unfiltered | shadowed hunts and left-out brought harvests are hidden from others |
| Service down | - | a launch waits at most 2 s and then starts without the service's additions, heartbeats are unaffected, requests passed to the service fail | the same; stored decisions stay, no new ones arrive, and a solo-only limit still ends on time |

The website's `/your-data` page tells players what is sent and what is kept of a deleted account (keyed hashes for up to 180 days, and a running solo-only limit). Before a mode is on for players, that text must be live; before a longer `attestation_keep_days`, or a longer keep time in the service itself (the page says up to 90 days), change it.

A launch made while the service is down is not told to it later. The routes the service adds count as data routes to the [session guard](sign-in.md#session-guard).

## What is stored

A hunt's mark (shown, shadowed or held) is on the hunt's own record, which names the account. Solo-only limits, decisions on brought harvests and the times of deleted accounts name a player by keyed hash only. A brought harvest names the player who brought it, and that player's hunt, by hash, and the shooter by account id, with the kill and the shooter's hunt. The hashes are made with `state.db.jwtkey`: keep that file, without it the server may refuse to start ([deploy](../deploy.md#anti-cheat-service)). Decisions are stored in `observe` and `enforce` and stay when the mode is `off` again, whatever happens to the service's own storage. How long records stay and what deleting an account leaves: [Anti-cheat decisions](../server.md#anti-cheat-decisions).

## What a decision does

Only in `enforce`. What a [shadowed hunt](../../GLOSSARY.md#anti-cheat), a held hunt, a left-out brought harvest and a solo-only limit change, for others and for the player, is in [What a decision changes](../server.md#what-a-decision-changes).

- A solo-only player is known by the hash of the Steam id, so deleting the account and signing in again does not end the limit. Who tries to play with them gets the answer for a host who is not ready ([Multiplayer](multiplayer.md#multiplayer)).
- A brought harvest is one that a player's game brought to another player in multiplayer. An honest shooter can lose a harvest this way, so the operator can list and restore them.

A server started in another mode than before fills the boards again before it serves ([downtime](../deploy.md#anti-cheat-service)).

## Operator

On a deployed server these are commands (`docker compose exec -T server dotnet server.dll admin ...`); they work in every mode.

| Command | |
|---|---|
| `admin player-ref` | which account a hash the service names is ([Who is a hash](../server.md#anti-cheat-service)) |
| `admin brought-harvests <hash>` | the harvests that player's game brought to others ([Anti-cheat decisions](../server.md#anti-cheat-decisions)) |
| `admin restore-brought <hash>` | none of them is left out any more (same section) |

The first two have an [admin API](../server.md#admin-api) route too.
