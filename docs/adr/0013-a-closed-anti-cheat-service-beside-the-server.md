# A closed anti-cheat service beside the server

Status: accepted

Spec: [#2251](https://github.com/hunter-resurgence/hunter-resurgence/issues/2251)

The community server can call a **separate, closed anti-cheat service** that the operator runs beside it. The service is its own program with its own storage ([ADR 0001](0001-sqlite-for-profiles.md): only the community server opens its database), is not compiled into the server, and its code is not open source. The server stays AGPL-3.0 and is complete with the service off, which is the default. It passes the service bytes and a few facts, with players as keyed hashes, and applies the decisions that come back; it holds no rule of its own that makes them ([the service](../server/anti-cheat.md)). Calls go only from the server to the service, over a signed interface.

## Considered options

- **Put the rules in the server.** Rejected: the server's code is public, and a published check is easy to get around.
- **A closed library loaded into the server.** Rejected: the public server would no longer be complete by itself, and closed code would run inside an AGPL program with the whole database in reach.
- **Let the service call the server or read its database.** Rejected: it would need a way in, and the database has one writer.

## Consequences

- Anyone can run their own server from this repository; they get no anti-cheat service.
- A change to the interface between the two needs a matching change in the service, which this repository does not hold.
- An unreachable service must never stop a player's start or heartbeat.
