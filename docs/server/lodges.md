# Lodges and trophy visibility

For the operator of a server and for new contributors: how lodges are kept and edited, who sees them and the trophies, what a game without new content sees, and how to move old lodge ids. It is part of the [server](../server.md) docs.

## Lodges and trophy visibility

A player's lodges come from a [restore](restore.md) or from buying a lodge item in the game, the launcher or the website (or `admin item`). A community server also adds, at its start and after a restore, a lodge for each lodge item an account owns without one. A restored lodge needs no item, and the inventory shows it as owned. A new account has no lodge.

On a community server the player renames a lodge, mounts trophies and weapons, sets poses, a style and the lock, and hides trophies; only the owner can change them. The game saves a lodge when the player leaves it or opens the editor. A save that carries another lodge's contents is ignored and logged: the player gets no message, and what he changed in that visit is lost.

### Who sees what

- A player's lodges are shown to himself, his friends and the players of his multiplayer game ([Who sees whom](../server.md#who-sees-whom)). A locked lodge is shown only to him.
- A hidden trophy is left out of the trophy lists and profile that other players see. It stays in a lodge it is mounted in.
- The game closes on a value of the wrong type, so the server leaves such a value out of a lodge reply and logs it. The stored lodge is not changed.

The current build's page at the lodge door lists only the player's own lodges, so the server adds tabs for the other players of the game and for friends ([#1311](https://github.com/hunter-resurgence/hunter-resurgence/issues/1311)). The host gets them. A player who joined gets them only once his [launcher](../launcher.md) has reported that the fixes for entering another's lodge are in.

**Gun racks.** A lodge shows its weapons only while its owner has the gun rack item for that layout. Without it they stay saved and come back with the rack; such a weapon can also be sold, which takes it out of those lodges. A weapon the owner no longer has any of is not shown, and the editor's next save of a lodge with its rack empties its place.

**Big lodge notice.** The game keeps a lodge's trophies in memory after the player leaves it, and a very full lodge can close the game during the next hunt. An account with 75 or more mounted trophies in one lodge gets one inbox message about it, once ever. Nothing is limited or hidden. The message itself is the record that it was sent: rewording its text sends it again to those who got the old words, and an operator's message with the same words counts as sent.

### Animals and coats a plain game does not know

A seasonal event can bring animals and coats that only a game with the event's content knows (client-side species). The server records and judges such an animal as its base species: scores, boards, skills and statistics see no difference. The launcher reports for each start of the game whether it has the content, and only then is that game sent the variant: in the hunt, and on a mounted trophy in a lodge. Every other game sees the plain animal. The harvest keeps a record of the variant, the event and the content packages published then, so that it can be shown again.

<a id="start-report"></a>In the same report the launcher may say in `part`, as a short result, whether an optional part of the start ran. The server keeps it with that start of the account for 30 days, passes it on with the data about starts that it already passes on, and deletes it with the account.

A game without the content cannot join a multiplayer game that has it, since the host's game shows its animals to everyone.

An [add-on animal](../server.md#add-on-animals) whose mount a game cannot load is left out of that game's lodges and trophy list. The saved lodge keeps it unless the player puts something else in its place, and the website still shows it.

### Lodge ids

The game compares lodge ids between players: two lodges with one id are treated as one in multiplayer. So an id must belong to one lodge on the whole server ([#1337](https://github.com/hunter-resurgence/hunter-resurgence/issues/1337)). Restored lodges keep their original ids; lodges the server makes itself are numbered from 10,000,000 up, and a restore that brings an id that high is refused. The server never hands out a number again.

Lodges made by an older server may still have low ids. `admin renumber-lodge` moves them, once:

```
admin renumber-lodge [--account <user id or handle>] [--apply]
```

Without `--apply` it lists what would move and writes nothing. An account whose restored originals it cannot all prove is left as it was and listed as skipped, and the exit code is then 1. To run it for real:

1. Rehearse on a fresh isolated copy of the database, never the live one: list, apply, list again. The second list is empty, nothing is skipped, no lodge id is on two accounts and only the ids have changed.
2. Choose a maintenance window with none of the listed players online and no restore or claim running. A running game saves a lodge under the id it loaded, so a save made after the move is lost.
3. Take a [backup](../deploy.md#backups) into its own folder, not the daily one.
4. Compare the live list with the rehearsal's (the new ids may differ), then run it with `--apply`.
5. **Keep the output beside the backup.** It is the only map from old ids to new ones.

To go back, restore that copy and run it with the new server. **Never put the old server version on a database that holds lodges above 10,000,000**: it would hand a second account the same id.

Source: [`Lodges.cs`](../../server/Server/Lodges.cs), [`Replay.cs`](../../server/Server/Replay.cs) (the door's tabs), [`ClientSpecies.cs`](../../server/Server/ClientSpecies.cs).
