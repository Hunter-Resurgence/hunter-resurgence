# Sign-in, tokens and the session guard

For the operator of a server and for new contributors: how players sign in, what the game gets to act for them, what a player can see and end, and how the server notices a copied session. It is part of the [server](../server.md) docs.

## Sign-in and tokens

On a community server (`offline_mode` false) players sign in with Steam, and whatever acts for a player needs a token or the website's session cookie. Public things, such as the archives, the mirror, the launcher's own calls and the start page, need neither. With `offline_mode` true there is no sign-in.

**What the server learns.** Steam's OpenID sign-in needs no key and tells the server the player's Steam id; the player picks a handle. No e-mail or postal address is read or kept. With a Steam Web API key and the game's app id in the settings (`steam_web_api_key`, `steam_app_id`), the server also asks Steam whether the account owns the game and, at a first sign-in, for the Steam profile name, which it only offers as a handle. The server does record IP addresses: what it keeps and for how long is in [Network logs](../server.md#network-logs).

**Signing in.** The browser goes to Steam and comes back to `web_host`, so the player always finishes on your own site; the server accepts only what Steam itself confirms. A known player gets a website session. A new one first picks a handle, on one page that the website and the launcher share ([website](../website.md#sign-in)): 3 to 30 ASCII letters, digits, `-` and `_`, starting with a letter or a digit, unique whatever the case. A sign-in that is refused ends on a page that says why, and changes nothing.

If the server has an archive of profiles from before, the same page lets a new player claim the old one ([Archive claims](../server.md#archive-claims)). Nobody can take the name of an archived profile at sign-up without claiming that profile, and a claimant gets the old name only once the claim is restored.

The old launcher cannot show Steam's pages, so its start page shows a code and sends the player to the browser, where he signs in and confirms that the app showing this code may be signed in.

**The Steam ticket a game launcher sends is never checked.** Signing in is only the browser's Steam sign-in.

### The loopback sign-in

The launcher and the archived [backup tool](../backup.md) sign in the way native apps do (an RFC 8252 loopback redirect with PKCE, RFC 7636). The app opens the player's browser, the player confirms there, and the browser is sent back to `127.0.0.1` with a one-time code that only the app that started the sign-in can exchange for a session. The player has no code to compare, and a sign-in link sent to somebody else gives the sender nothing.

### Playing and tokens

A signed-in player's launcher or start page asks for a launch URL, which carries fresh tokens and the language the game starts in ([The current build](current-build.md#the-current-build)). The same request can open a hunt at a chosen place, start a tutorial, or host or join a [multiplayer](multiplayer.md#multiplayer) game. The language is the launcher's choice; the server keeps the latest one for each account and writes its in-game messages in it. Units, time zone and date and time formats are account settings: the game and the pages use the units, the pages the rest.

The game's tokens are kept hashed. Every token works at every endpoint that takes one: their lifetimes limit what a leak is worth, they are not different rights. A ban or a deleted account ends them. A refresh token ends after 24 hours without use, and all the tokens of one game start end at the latest 7 days after it. A website session ends after 30 days without use.

### What must be set right

- `web_host` must be the website's public domain, because the server picks its sign-in by the host the browser used. The game's own web host is `game_web_host`.
- `game_web_host` must not contain `dev` or `beta`: the game looks for those words in its launch URL.
- A restart forgets sign-ins that are in progress, and those players start again. Sessions, accounts and tokens are in the database.

New accounts get user ids from 2,000,000,000 up, so they never collide with ids that come from a backup. A restore onto an account that has already played keeps its id ([ADR 0009](../adr/0009-restore-a-zip-onto-an-account-that-has-played.md)).

Source: [`Auth.cs`](../../server/Server/Auth.cs) (sign-in, tokens, lifetimes), [`AuthApi.cs`](../../server/Server/AuthApi.cs) (the routes).

## Session guard

Whoever holds a website session's cookie is that player. The session guard watches for a copied one. Its rules are written so that a real browser or launcher does not trip them, using a VPN, WARP or zapret changes nothing, and a revoke ends only the one cookie session concerned, never a game token.

A session is made by the website, by an app's loopback sign-in or by the old start page. It ends 30 days after its last use. The server tells the website's own requests from everybody else's by the address they connect from (`website_peers`), never by a header, and believes what the website says about the visitor's browser only from those addresses.

| Rule | What trips it |
|---|---|
| Website session used outside | a website sign-in's session is used to read or change account data from somewhere other than the website's server. Opening a link or typing an address is refused without ending the session |
| A, ignores refusals | a session goes on reading player data after the server has many times told it to wait |
| C, browser change | the browser or the operating system of a website session changes. A browser update, another language or a phone asking for the desktop site does not count |
| D, launcher session without the launcher | the launcher's session is used by something that does not call itself the launcher |
| E, with and without its key | a session bound to a [device key](#device-key) is used both with and without it within a few minutes |

Each rule can end the session (the default), only alert, or be off; the first can also refuse the request and keep the session. Without `website_peers` the first rule, rule C and the alert for pages fetched by a script are off. Rules D and E only catch a careless copy. The settings (`web_cookie_outside` and `session_rule_*`) apply as soon as the file is saved ([Settings reload](../server.md#settings-reload)).

### What the operator watches

- Run new session rules on `alert` for a week first, read the alerts, then remove the settings so that the rules act.
- Alerts go to the review channel ([Discord alerts](../server.md#discord-alerts)) and are rate-limited; every rule that fires also writes a `session guard:` line to the log.
- When one rule fires for more than 5 different accounts within an hour, the rule is taken to be wrong and only alerts until a restart or a reset through the [admin API](../server.md#admin-api). Check `website_peers` first: after a change of the Docker network the website's own server can look like an outsider.
- Some things only alert: two game runs of one account at the same time, a signed-in page fetched the way a script would fetch it, a bound session without its key, two accounts using one device.

### What a player and the operator can do

Settings, "Signed-in devices", on the [website](../website.md#signed-in-devices) and in the [launcher](../launcher.md#signed-in-devices), lists the account's sessions and ends one, or all of them. "Sign out everywhere" ends every website and launcher session and every game token, the running game's included: the player signs in and starts again. A sign-in refresh or a launch that is under way at that moment keeps no token. The operator does the same on the server's command line:

```
admin devices <account>
admin signout <account | handle | Steam id>
```

### What is stored

For each session the server keeps what the rules need: what kind it is, a short label of the browser or launcher (such as `Firefox 133 · Windows`), the browser's family, operating system and whether it is a phone, its first language, when it was made and last used, and the device key's thumbprint and kind. No full User-Agent and nothing a script collects is kept with the session. For each account it keeps counts of the reads of the last 14 days and the thumbprints of the device keys it used.

A session's data goes with the session (a sign-out, or an hourly cleanup after 30 days without use) or with the account. Read counts go after 14 days and a device key 90 days after its last use, both at the latest with the account. While an account is [locked](../server.md#account-locks), its read counts and device keys stay. A banned key ([PC bans](../server.md#pc-bans)) stays while its ban lasts, and with it, at the latest with the account, which accounts used it.

A request to delete data reaches less than that: a session alert keeps the handle, the IP address with its country and network, and the browser in the operator's review channel, and backups keep the session data until they are replaced or deleted ([backups](../deploy.md#backups)). The alert channel's lines about an account on hold ([Operator holds](../server.md#operator-holds)) stay there too, until the operator deletes them: its sign-ins, game starts and profile lookups with the IP address, and its hunts. When a banned account, or one the operator holds to watch for abuse, is deleted, the operator also keeps an evidence archive with what is left of these rows, without the session cookie's hash, for the operator only ([What a delete keeps](restore.md#what-a-delete-keeps)). None of these goes when the player ends the session or deletes the account.

### Device key

The launcher keeps one key for each Windows user that cannot be exported (in the TPM, else in Windows' software key store, [launcher](../launcher.md#device-key)) and binds its session to it. The server keeps only the key's thumbprint, never the key or a secret of the PC. A copy of the launcher's cookie used beside the real launcher then shows up (rule E).

- A launcher that signed in without a key is bound when it first proves one. A session of the website is never bound.
- A session whose key was lost (a new PC, a reset TPM) takes a new one at most once in 30 days, with an alert; a second try in that time is refused and alerted, and that launcher goes on without proof.
- Of the rules, only rule E ends a session. `session_bind: off` switches binding off. A key the operator banned ([PC bans](../server.md#pc-bans)) is refused at the sign-in and, while binding is on, at the device proof, which ends the session that showed it.
- A launcher older than the first one with a device key never sends a proof. The server counts it for neither side of rule E, so going back to an old launcher does not end the session. The first such version is set in the source.

Source: [`SessionGuard.cs`](../../server/Server/SessionGuard.cs) (the rules), [`DeviceKeys.cs`](../../server/Server/DeviceKeys.cs), [`ServerApp.cs`](../../server/Server/ServerApp.cs) (where they run), [`Store.cs`](../../server/Server/Store.cs) (sessions and tokens).
