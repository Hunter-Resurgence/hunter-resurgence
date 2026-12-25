# The current game build

For the operator of a server and for new contributors: how the server serves the current game build, where the in-game pages come from, and why the server changes them. It is part of the [server](../server.md) docs.

## The current build

The current game client sends all its traffic to `game_web_host`, with lower-case paths and JSON bodies. Before routing such a request, the server turns it into the shape its handlers already know, so there is one set of handlers ([`NewBuild.cs`](../../server/Server/NewBuild.cs)). The server's own start page and connect reply hand out only the current build's addresses.

The launch URL carries signed tokens ([Playing and tokens](sign-in.md#playing-and-tokens)), and the game renews them while it runs, always with the same refresh token. The tokens are also kept in the database, so a ban or a deleted account ends them. The key that signs them is a file the server makes beside the database (`state.db.jwtkey`). The server never sends an expired token, because the game crashes on one.

The current build needs `web_host`, `game_web_host` and `crash_host` in the settings. The player's kit redirects `game_web_host` and `crash_host` only; `web_host` is yours and is never redirected. The old launcher reaches the server through `game_web_host`, where its start page signs the player in by a code in the player's own browser, on `web_host`: only your domain has a certificate the browser trusts. That page also offers to open or download the new launcher.

<a id="the-tool-is-refused"></a>**The archived backup tool is refused.** Every release of the [backup tool](../backup.md) identifies itself with one fixed `User-Agent`, and a request with exactly that value to a `/v1/` path, on any host, gets a 403. The game never sends it. A rebuilt tool that identifies itself otherwise is not stopped.

### The in-game pages

The pages, pictures and other files the game asks for come from the mirror (`mirror_dir`) and from the game install (`install_dir`); a few, such as the fonts, are the server's own.

The pages were made for the original's servers, and parts of them fail here or in the current build. As it serves them, the server edits the text of the page, its scripts and its style sheets; no copy of a page is kept in the repository. An edit whose text is not found is skipped. Many log a warning, so watch the log after you change the mirror or the install. Others log nothing, among them the analytics ids, the token on mission and equipment saves, the lodge editor's pictures and dragging, the style-sheet picture addresses and the faster first load: try those by hand. The edits make the pages fit the window and scroll, send the player's token where a button lost it, let key bindings be changed, keep the equipment saved when a tab is changed, make the round timer and the lodge editor work, add tabs for other players' lodges and notes on the confirm-kill page, and draw less on a weak PC. Most are in [`Replay.cs`](../../server/Server/Replay.cs).

<a id="fonts"></a>**The in-game pages load Roboto from this server.** The pages loaded their font from Google, which told Google when a player was playing ([#1132](https://github.com/hunter-resurgence/hunter-resurgence/issues/1132)). The server takes those links out and serves the font, with its licence, itself.

<a id="leaflet"></a>**The lodge editor's map style comes from this server too**, not from a public CDN.

The old site's analytics ids are also emptied and its error reporting is never started. When a page's text no longer matches one of these edits, the page keeps the third party's link or script; a warning is logged for all but the analytics ids.

<a id="style-sheet-pictures"></a>**Pictures named in the style sheets are asked for under `/content/img/`.** The current build takes any picture whose address contains `static/img` from a folder of the game install, which does not hold these, so the server rewrites the addresses. A CDN in front of the server may keep style sheets and scripts for hours whatever the server says, so the page asks for them by an address that changes with their content.

<a id="first-load"></a>**The page's first load is made short.** At the start of a hunt the game opens the in-game page twice in quick succession, and if the second load cuts off the first, the game shows its error page ([#476](https://github.com/hunter-resurgence/hunter-resurgence/issues/476)). On the loading screen the server therefore has the page's style sheets and scripts load after the page itself; every other page waits for them as before.

<a id="previous-page"></a>**Without a page in the mirror, `/client` is the install's previous page.** The install's archives hold the in-game page of an earlier client build. The server builds `/client` from it in memory and says at its start which page it serves. The lodge selection and lodge editor are not in that page: there the server uses pages of its own (`client_pages`), with the install's editor inside. If a file is missing from the archives or an edit does not match, the previous page is not served at all, one line is logged and `/client` is not found.

These differences from a mirror's page are expected, not faults: a menu page can show dark for a moment, reserves added after the previous build have no loading picture or description, the lodge selection is plain, and some decoration is missing.

<a id="install-fallback"></a>**What the mirror lacks, the install answers.** On the game's web host, pictures, map tiles, page fonts and translation scripts that the mirror does not have are read from the install's archives. The page program itself is not: without one in the mirror you get the [previous page](#previous-page).

- The in-game pages' award, mission and avatar pictures are in no game install. Only a mirror has them.
- A style-sheet picture that the mirror holds only under another static host's folder is not looked for there. Copy it by hand into the folder of the game web host or of the static host.

Source: [`ClientPages.cs`](../../server/Server/ClientPages.cs) (which page is served), [`PreviousPage.cs`](../../server/Server/PreviousPage.cs), [`FirstLoad.cs`](../../server/Server/FirstLoad.cs) (the first load), [`GameAssets.cs`](../../server/Server/GameAssets.cs) and [`fonts/`](../../server/Server/fonts/).
