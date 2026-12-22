# Public and owner-only profile areas

Status: accepted, amended by [ADR 0010](0010-players-data-for-signed-in-players-only.md): "public" below means public to signed-in players, and the website's reads need the session cookie; and by [ADR 0011](0011-friends-are-owner-only-and-nobody-lists-the-players.md): friends are owner-only, and reads by user id answer only for players the caller may see.

Spec: [#244](https://github.com/hunter-resurgence/hunter-resurgence/issues/244)

Every area of a profile page is **public** except six that are **owner-only**. Anyone sees the header (hunterscore, rank, membership, avatar), ranks, achievements, skills, statistics, trophies, lodges, hunts and score sheets, dogs, gallery, personal bests and friends. Only the player sees their inventory, loadouts, map setups, wallet and its history, messages and missions ([GLOSSARY.md](../../GLOSSARY.md)).

Each public area has one read in the server, built once and served two ways: as the game's own reply shape for any user id of an account on this server, and as `GET /hunters/<handle>/<area>` JSON for the website's server, which is public and needs no cookie, like `GET /hunters/<handle>` ([Public reads](../server.md#public-reads)). Both find the account the way [ADR 0004](0004-profile-pages-only-for-accounts-on-this-server.md) says. An owner-only area keeps its token check: it answers only when the token's own user id is the one asked for (`State.IsOwn`).

## Considered options

- **Header only, everything else owner-only.** The least shown. Rejected: the spec's goal is that a player sees their progress, and any other player's, on the profile page in the game and on the website; a page with no content shows nothing.
- **A setting per area that each player chooses.** Rejected for now: it needs a settings page and a default for every area, and the spec fixes the split. A setting takes a new ADR.
- **Separate code for the game and for the website.** Rejected: two reads of one area would drift, and the game and the website would show different numbers for the same player. One read per area has two outputs.
- **Public only to signed-in players.** Rejected at first: the website's server showed a profile to a visitor who is signed in nowhere. (Some of the game's public reads still take a player's token, but only to know who asks.) Taken later by [ADR 0010](0010-players-data-for-signed-in-players-only.md), so that no one can collect every player's data without an account.

## Consequences

- A public area is a new read with both outputs and a test that an unknown, banned or recorded player's user id gets the answer for "no such profile" (the empty reply of the area's shape, or 404 where the area has one); an owner-only area is a new read with a token check. A new area is placed in this split by amending this ADR before it is built, or by a new ADR if it moves an area between the two.
- A player's own trophy visibility and lodge edits still apply inside a public area ([Lodges and trophy visibility](../server/lodges.md#lodges-and-trophy-visibility)): the hidden trophies are left out of the website's list. The lodges are the exception since [#1340](https://github.com/hunter-resurgence/hunter-resurgence/issues/1340): their reads by user id answer the owner, his friends and the players of his game only, not whoever a board shows the caller.
- The website's server reads the public areas over `SERVER_URL`, and the launcher on the public domain: the reverse proxy routes `/hunters` to the server.
