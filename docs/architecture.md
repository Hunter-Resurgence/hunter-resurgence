# Architecture

For new contributors: which programs there are, how they work together and where to start reading. What a player or an operator does is in the [player guide](guide.md) and the [server](server.md) docs.

## The programs

- **Launcher**: the Windows app a player runs. It signs him in, gets the game ready, starts it and shows the website's pages in its own window.
- **Native parts**: Rust code, 32-bit like the game. A DLL that the game loads as it starts applies the game's fixes and points it at the community server; a small second program records what a frozen game was doing.
- **Server**: the program that answers the game, the launcher and the website in place of the official servers. It judges hunts and holds the accounts. A separate small punch-through server helps multiplayer games reach each other.
- **Website**: profiles, leaderboards, the store, restore and account pages. Its pages are shared with the launcher. It asks the server for everything about a player, and without a server it shows made-up data.
- **Anti-cheat service**: a closed program, not in this repository, that an operator may run beside the server. It is off by default.
- **Tools**: the archived backup tool, and helpers for the repository itself.

```mermaid
flowchart LR
    subgraph pc["Player's PC"]
        L[Launcher]
        G["Game with the native DLL"]
    end
    subgraph host["Operator's host"]
        S[Server]
        W[Website]
        D[("Database and pictures")]
        A["Anti-cheat service (closed, optional)"]
        P[Punch-through server]
    end
    L -->|sign in, start of a hunt| S
    L -->|starts| G
    G -->|the hunt| S
    W --> S
    S --> D
    S -->|calls, never the reverse| A
    G <-->|multiplayer| G2[Other players' games]
    G -.->|introduction| P
    S -.->|reads who is connected| P
```

## How a hunt goes

1. The player signs in with Steam in his browser, and the launcher keeps the session.
2. When he presses start, the launcher brings the content the operator has published and signed up to date, then asks the server for the start of a hunt.
3. The launcher starts the game paused, has it load the native DLL, checks the DLL's report and only then lets it run.
4. The game talks to the server itself, over HTTPS. The server records the hunt, scores the harvests and pays rewards. In multiplayer the games connect to each other, and the server lists them.
5. The results are then on the player's profile, in the game, the launcher and the website.

## Where data lives

- **Server**: its own databases, on the host's data volume ([why SQLite](adr/0001-sqlite-for-profiles.md)). Players' pictures are there too, or in a private storage bucket.
- **Operator**: settings and the files read from a game install stay on his host, never in the repository. The key that signs content stays on his own PC, not on the host.
- **Player's PC**: the launcher's own files and the game's settings files ([the list](launcher.md#files-on-the-pc)).
- **Website**: no database of its own.

## Boundaries

- **The files of the game's install are never changed**: fixes are applied in memory, so Steam's file check stays clean. What the launcher does add or move in the game folder is listed in [what it promises](launcher.md#what-it-promises).
- **No game files or game data in the repository**, and the game is named only where the [rules](../CONTRIBUTING.md#rules) allow it.
- **The website, the launcher and the anti-cheat service never open the database.** The website and the launcher ask the server, which decides what a player may see or change; the service gets only what the server sends it.
- **The server is complete without the anti-cheat service.** The calls go only from the server to the service, and an unreachable service never stops a player's start or heartbeat ([why](adr/0013-a-closed-anti-cheat-service-beside-the-server.md)).
- **Content packages and payloads are used only when signed**: the launcher takes a content package only with the operator's signature, made offline, and the native DLL runs a payload only with a signature that matches the key built into the release.

## Where to start reading

| Part | Folder | Docs |
|---|---|---|
| Launcher | [`src/Launcher`](../src/Launcher) | [launcher](launcher.md) |
| Native parts | [`native`](../native) | [hr_core](hr-core.md) |
| Server | [`server/Server`](../server/Server) | [server](server.md) |
| Punch-through server | [`server/natpt`](../server/natpt) | [multiplayer](server/multiplayer.md) |
| Website | [`src/Web`](../src/Web) | [website](website.md) |
| Pages shared by website and launcher | [`src/Ui`](../src/Ui), [`src/Services`](../src/Services) | [website](website.md) |
| Reading backup zips | [`src/Restore`](../src/Restore) | [restore](restore.md) |
| Deployment | [`deploy`](../deploy) | [deploy](deploy.md) |
| Tools | [`tools`](../tools) | [backup](backup.md) |
| Tests | [`tests`](../tests), [`server/Server.Tests`](../server/Server.Tests) | [contributing](../CONTRIBUTING.md#build-and-test) |

The decisions behind these choices are in [adr/](adr/).
