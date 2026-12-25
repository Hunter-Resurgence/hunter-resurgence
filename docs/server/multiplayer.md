# Multiplayer

For the operator of a server and for new contributors: what the server does for a multiplayer game, what it shows to whom, how harvests count, and what to watch. It is part of the [server](../server.md) docs.

## Multiplayer

The game plays multiplayer peer to peer: joiners connect straight to the host's PC over UDP, and animals, shots, chat and kicks run between the games. The server relays none of it. It creates the game, tells each player's game who the host is and where, and lists the open games. Every player's own game still reports to the server, so kills, scores and missions stay per player. Because the games talk directly, a joiner's game is given the host's address. Only community servers have multiplayer.

A host chooses the reserve and the start, a name, a language (a label only), friends only or anyone, a range of hunterscores, a password and 2 to 8 players. A game runs its host's seasonal event and has its host's [add-on animals](../server.md#add-on-animals), whoever joins. The list says which event a game runs and whether that differs from what you would get alone.

A game ends when its host leaves or starts something else. A host that falls silent for 2 minutes is taken off the list, and after 10 minutes the game is ended. A restart of the server keeps the open games, with all their players: they are saved in `games.json` in `data_dir`. **That file holds game passwords in clear and players' addresses, so keep the data folder private.** Session tokens are not written there, only their hashes.

### Who may join

The list and the join use one rule for who may join. A player is refused for their own game, a ban by the host, a friends-only game of somebody else, a hunterscore outside the range, a wrong or missing password, a full game, and a host that is not ready: its game has not reported yet, never reached the punch-through server, or is known only by an IPv6 address, which the game cannot use. A join can also be refused, though the list showed the game as joinable, when the joiner's game lacks the content of the host's event or add-ons, or the launcher is older than the [minimum](../server.md#the-minimum-launcher). A difference in events alone refuses nobody.

Under [anti-cheat](anti-cheat.md), in `enforce`, a player limited to solo play joins nobody and nobody joins them; it looks like a host who is not ready.

Positions of players and the host's placed items are shown in the website's and the launcher's list only to a player who may join (positions also to one already in the game). The game's own list takes no sign-in: it hides the positions of friends-only and password games and shows those of other games. A player who may join can start at one of the host's tents.

<a id="the-hosts-bans"></a>**The host's bans.** The game's Ban button bans a player from that host's games, and drops him from the running one at once. It is the host's own list, not a ban from the server, and only the host lifts it, under Settings, "Multiplayer bans", on the website or in the launcher.

<a id="how-far-a-host-is"></a>**How far a host is.** With an offline IP database (`geoip_file`) the list tells a signed-in player whether each host is at a short, medium or long distance. It is worked out from the approximate places of the two addresses; only that word leaves the server, and the lookup writes no address or place to the database, a file or the log, keeping them in memory for at most an hour. A damaged file turns the distances off until a restart, with one line in the log, and never breaks the list. A changed `geoip_file` setting is taken up at once; a file replaced under the same name needs a restart. Replace it with `mv`, never by writing into the open file ([deploy](../deploy.md#the-community-server)).

### The network

The game's own networking is IPv4 only. A punch-through server (the `natpt` container, [server/natpt](../../server/natpt/), [deploy](../deploy.md#punch-through-server)) lets a joiner reach a host behind a home router without a forwarded port. Its name is `nat_host`, else `web_host`, on UDP 10000; the name must resolve, or starting a hunt hangs. When nothing answers there, the game waits about 30 seconds and then tries directly, which needs UPnP or a forwarded UDP port 32303 at the host. There is no relay, so a strict router can still stop a join.

With `natpt_clients_file` set, the server reads which games the punch-through server knows. A host that reached the server over IPv6 then gets his IPv4 address from it and can be joined, and a host whose game never reached it is shown as not ready. A missing, old or empty file changes nothing.

To play on one LAN through your own server, host and joiner must both reach the server by its LAN address (the launcher's `server_url`), so that the server sees the host's LAN address and not loopback.

<a id="joins-that-fail"></a>**Joins that fail.** Some hosts cannot be joined at all, for example behind a VPN or a router that lets nothing in. When the joins of 3 different players have failed in the last day, and none has worked since, the list marks the game. It is only a note: the Join button stays.

<a id="join-result-lines"></a>**Join result lines.** For a join that worked or failed, the server writes a log line with no name, id, address or port. It says whether the punch-through server sees the host's game on another port than the game announced, and whether this joiner is retrying. They measure whether such a port stops joins ([#2024](https://github.com/hunter-resurgence/hunter-resurgence/issues/2024)). Count them with:

```
journalctl CONTAINER_NAME=web-server-1 --since -7d -o cat | grep '^multiplayer: join ' | sort | uniq -c
```

Compare the share of failures between `host port differs: yes` and `no`, and leave out the `retry: yes` lines. The lines count attempts, not players; a joiner who gives up counts as failed, and some joins write no line. The journal is limited in age and size ([logs](../deploy.md#logs)).

### Harvests

Any player in a game can harvest any dead animal, but **a harvest counts for the player who hit the animal last**: the kill, score, gm$, hunterscore, achievements, daily and community missions, challenges, trophy and taxidermy are theirs. The one who harvests sees the score on his screen, cannot taxidermize the animal and is paid nothing for the kill.

- **Missions.** The harvest also counts for the harvester's own mission objectives, so one player can shoot and another pick up as a mentor's help; the shooter's missions get nothing from it. Objectives that need several harvests in a row are not credited this way. A mission for single player gets no progress from anything done in a multiplayer game.
- **Trophy shot.** The harvester's game takes it. It becomes the picture of the shooter's kill, and the harvester's gallery links to it.
- An animal that nobody in the game hit, or that the harvester hit last, is the harvester's. A second harvest of the same animal counts for nobody. One animal stays one harvest when the two games draw different coats: a coat of `content_coats` is not compared.

The server only knows the hits the games reported. Harvests from before this rule can be moved to the shooter with a one-time command. Without `--apply` it only lists; run it with the server stopped, after a [backup](../deploy.md#backups), with your `mission_areas.json` in place. It moves no gm$. A moved trophy is taken off the harvester's lodge wall, mission objectives that only that harvest had finished for him open again, and the shooter's missions and challenges are checked again and may pay their rewards. The command matches by events and times, so check its list.

```
admin mp-harvests [--apply]
```

Source: [`Multiplayer.cs`](../../server/Server/Multiplayer.cs) (games and joining), [`NatClients.cs`](../../server/Server/NatClients.cs), [`HostDistance.cs`](../../server/Server/HostDistance.cs), [`MpHarvests.cs`](../../server/Server/MpHarvests.cs).
