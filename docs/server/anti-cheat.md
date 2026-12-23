# Anti-cheat service

Part of the [server](../server.md) docs.

The community server can call a separate, closed **anti-cheat service** that the operator runs beside it ([deploy](../deploy.md#anti-cheat-service), [ADR 0013](../adr/0013-a-closed-anti-cheat-service-beside-the-server.md)). The service is not part of this repository, is not compiled into the server and has its own storage. The server passes it bytes and a few facts and applies the decisions that come back: a hunt is shown, shadowed or held, and a player can be limited to solo play. The server holds no rule that decides any of this, and how the service decides is not described here. Calls go only from the server to the service; the service never calls the server and publishes no port. With the mode `off`, the default, the server is complete without it.

## Settings

All three are read at start only: a [reread](../server.md#settings-reload) keeps the old values and says so.

| Key | |
|---|---|
| `attestation` | `off` (default), `observe` or `enforce` ([Modes](#modes)). `enforce` needs `write_limits.heartbeat.minute` above 0 |
| `attestation_service` | The service's base address. It must be `https` unless the host is loopback, a local-network address or a single-label name, and it has no path, query or user part; anything else refuses the start |
| `attestation_service_secret_file` | A file with the secret the two share: one line, or two (the current one, then the previous one), each at least 32 random bytes in base64. The server signs with the first. With a mode other than `off` and an address set, a missing, unreadable or short file refuses the start |

With `observe` or `enforce` and no address, the server starts, writes one log line and behaves as `off`.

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

A server log line is written at start and then every hour, in every mode: `seam: configured <mode>, effective <mode>, address set|unset, client yes|none, calls N, failed N, busy N`.

## The calls

The service learns a player, a launch and a hunt only as keyed hashes, never as a Steam id, account id or handle. The key comes from the server's key file `state.db.jwtkey`. Cookies, sign-in tokens and `X-Hun-Session` are never sent. Requests and replies are signed with the shared secret, which itself never travels. The server follows no redirect; a redirect, a timeout, a transport error, a wrong signature or a reply too large is a failed call.

| Call | When | What it does |
|---|---|---|
| `start` | after a successful launch, before its reply is sent | The server tells the service about the launch: the hashes, the kind of launch and the launcher's version. The reply may give the launch reply extra fields ([hr_core](../hr-core.md#what-a-server-implements)) and name `/auth/` paths the game may ask for. The launch waits at most 2 s, with no retry; after 3 failures in a row the call is skipped for 10 s |
| `relay` | for a `GET` or `POST` under an `/auth/` prefix the service named, when no route of the server matches | The server passes the request (method, path, the game's `X-Hun-*` headers except the session, body, the player's hash and a hash of the client's address) and returns the answer, bytes unread. Calls are limited in number and time; a refused or failed one answers 429 or 503, and a failed one is never a 4xx. Until the first prefixes are stored, every unmatched path under `/auth/` answers 503 with `Retry-After` |
| `sync` | a background loop | The server sends facts of accepted heartbeats (the hashes, the `X-Hun-*` headers except the session, a hash of the body and the event numbers in it, never the body itself) and receives decisions, the relay prefixes and files. A heartbeat's reply never waits for it. Facts are queued in memory and kept after a failed call, within a limit |
| `forget` | once an hour | The server tells the service which of its hashed players no longer have an account |

The service may hand the server files. The server keeps the last 4 in its data folder and serves them to a signed-in player at `GET /auth/payload/<sha256>`.

## What is stored

In the server's database, and only with `observe` or `enforce`:

- per hunt: whether it is shown, shadowed or held, and when that was decided (`expeditions.shadowed`, `shadowed_at`);
- per player hash: until when the player may only play solo (`solo_players`). A row goes 90 days after both the limit and its decision;
- per brought harvest: the shooter's account and kill, and the hashes of the player and hunt that brought it, with its state (`brought_harvests`);
- what keeps the owner's own view apart from what others see (`bests_own`, `competition_entries_own`, `event_counts.own`, `accounts.shown_hunterscore`).

The relay prefixes and the held files are in the data folder. A decision is applied only if it is newer than the stored one, so a repeated or old one changes nothing; one dated more than 5 minutes ahead, or a solo limit more than 90 days ahead, is refused and logged. A service that loses its storage sends no new decisions and the stored ones stay.

**Account deletion.** A brought harvest's row goes with the shooter's kill. When the player who brought it deletes the account, the hashes on the row are cleared once it is 7 days old, unless it is marked or left out: those rows keep them.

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

A harvest that one player's game brought to another player in multiplayer is stored with who brought it. When that player's hunt is shadowed, the server leaves the harvests it brought off the boards for others, also those that arrive later; showing or holding the hunt brings them back. The service can hide or show them on an operator's command. The shooter still sees their own. Because an honest shooter can lose a harvest this way, the operator can list and restore them ([Operator](#operator)).

## Solo-only player

A solo-only player cannot play with others until the time the decision names: they cannot join a game, and nobody can join a game they host. They, and whoever tries to join them, get the usual "The host is not ready yet" answer. A running game is not ended.

## Operator

Both reads are in the [admin API](../server.md#admin-api) and work in every mode, as does the command.

- `GET /admin/player-ref` with exactly one of `hash=`, `account=`, `handle=` or `hunt=` answers `{ref, account, handle}` or 404, so that a hash the service names can be matched to an account; `hunt=<id>` also names that hunt's hash.
- `GET /admin/brought-harvests?player=<hash>` lists the harvests that player brought, with shooter, kill and state.
- `admin restore-brought <hash>` puts all of them back on the boards, e.g. `cd ~/web && docker compose exec -T server dotnet server.dll admin restore-brought <hash>`. An older decision that arrives afterwards does not hide them again; a newer one applies.
