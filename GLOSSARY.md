# Hunter Resurgence

A community replacement for the game's online services after the official servers closed: profile backups, a server, a launcher and a website.

## Servers

**Official servers**:
The game publisher's servers, which closed on 2026-11-11.
_Avoid_: live servers, old servers

**Local server**:
A server a player runs on their own PC or local network to play offline.
_Avoid_: offline server

**Community server**:
The shared server run by this project's maintainer; anyone can run the same code.
_Avoid_: restore server

**Operator**:
The person who runs the community server and checks backups and large claims by hand.

**Planned downtime**:
A restart the operator announces once with its time, so that players out hunting are told in the game and every page shows a banner.

**Picture store**:
Where the community server keeps the players' pictures: the data volume's `photos/` folder or, when the operator has set it up, a private bucket the server alone reads and writes; players see no difference.

## Backup

**Backup tool**:
The Windows app that copied a profile from the official servers to the player's PC; it no longer works since they closed.
_Avoid_: the app, backup app

**Profile**:
The data of one game account: statistics, inventory, trophies, hunt history and more.
_Avoid_: account data

**Server playtime**:
The time a player hunted on this community server, from the hunts it recorded since the opening day; the profile's hunt time is this plus the restored playtime (the original's).
_Avoid_: playtime here

**Hunting statistics**:
Server-wide figures from the hunts, harvests and gm$ rewards: playtime, gm$ per hour and harvests per hour per reserve and per species; never per player for players, and a figure of fewer than 5 players is not shown.

**Backup**:
One copy of a profile at one moment, kept as a backup folder and a backup zip.

**Backup folder**:
The folder a backup writes, named after the account id; a later backup of the same profile adds the date and time.

**Backup zip**:
The zip of a backup folder; the file a player keeps private and later restores.
_Avoid_: zip (alone), archive

**Release zip**:
The download that held the backup tool and its `settings.json`; releases no longer carry it. Not a backup zip.
_Avoid_: the zip

**My account**:
The mode that backs up the player's own profile through the running game.
_Avoid_: own, me

**Public profile**:
The mode that backs up any profile by handle or id, without the game.
_Avoid_: public account

**Group**:
A part of a profile the player ticks to save.
_Avoid_: section, category

**Claim key**:
A per-PC secret saved in every backup zip; a hint that the backup belongs to the player.

**Format**:
The version number of a backup zip's layout, separate from the backup tool's version.

## Restore

**Restore**:
Bringing a profile back on a server from a backup zip, or from the operator's archive by a claim.

**Claim**:
A signed-in player taking the archived profile of their old in-game name onto their account; one per account. It is restored at once below hunterscore 10,000, and waits for the operator at 10,000 or more or when another account claimed the same profile.

**Revoke**:
The operator's undoing of a wrong restore (`admin revoke`): the account starts over with the starting profile and the archived profile is free again, or the account is deleted.

**Refused**:
Said of a whole backup zip that a restore does not read.

**Rejected**:
Said of a single entry a restore skips while reading the rest.

## Profile pages

**Profile page**:
The website's or the game's view of one profile on the community server: its header and its areas. Not the backup tool's Public profile mode.
_Avoid_: public profile

**Owner-only**:
Said of a profile area that only its player sees; every other area of a profile page is shown to anyone.

**Server hunt**:
A hunt played on the community server; its statistics are stored when it closes.

**Restored hunt**:
A hunt that came from a backup zip (the docs also say saved hunt); it is shown in the hunt history only and never counted again.

**Base statistics**:
The restored statistics of a profile, which play never changes; the statistics shown are these plus the closed server hunts.

**Header picture**:
The picture at the top of a profile page, chosen by its player among the ones their achievements unlocked.

## Launcher

**Launcher**:
This project's Windows app that signs in, picks a server and starts the game.
Translations keep the English word "launcher" (French: "le launcher", never "lanceur").
_Avoid_: new launcher

**Old launcher**:
The game's original launcher.

**Start page**:
The page the community server shows in the old launcher: sign in with Steam, then Play.

**Launch URL**:
The address the launcher gives the game to connect: the game web host and the player's session, access and refresh tokens.

**Game folder**:
The folder where the game is installed.
_Avoid_: install folder

**Game settings**:
The game's graphics file, which the launcher edits (the options file is only read into problem reports).

**Settings copy**:
The copy of a game settings file the launcher makes before its first write.
_Avoid_: backup

**Player kit**:
What older launchers used to send the game to the community server: a hosts file block, a local certificate authority and the forwarder. The launcher no longer has it and removes what it left (the old connection setup).
_Avoid_: remote play tool, helper

**Forwarder**:
The part of the player kit of older launchers that answered the game on the player's PC and relayed each request to the community server; the server still accepts its requests.

**Direct connection**:
How the launcher starts the game: it points the game, in memory while it starts, at the community server's public name, so the PC needs no setup; the server's switch turns it on or off for everyone, and while it is off the game does not start.
_Avoid_: new connection, kitless mode

**Old connection setup**:
The player kit as the launcher's texts name it to players: what older launchers left on a PC, which the launcher removes by itself, once, after a hunt that connected.
_Avoid_: legacy setup, kit (in player-facing text)

**hr_core**:
The launcher's DLL (`hr_core.dll`, built from `native/`) that the game loads from the launcher's folder while it starts: it applies the game's fixes and the host patch in the game's own process, and may host a payload.
_Avoid_: patcher, core DLL

**Launch block**:
What the launcher writes into the starting game for hr_core: what the start asks for (the fixes, the names of a direct start, the server's seed, launch id and payload) and where hr_core answers (its status and report).

**Entry stub**:
The few instructions the launcher writes into the starting game, in a page that cannot be written afterwards, and points the exe's entry at: they load hr_core through the game's own imports, call it with the launch block, then go on to the game's entry. When the load fails they wait up to 120 seconds for the launcher to end the game, then end it themselves.

**Payload**:
Optional code the server may name in a launch, which hr_core runs after the fixes only when it is signed with the key built into the release; a fork or a local build has no key and accepts none, and the launcher never fetches one for it.
_Avoid_: plugin, module

**Heartbeat tag**:
A few bytes a game's heartbeat may carry to show the server that it runs with the payload. Only a payload makes one: without a payload there is no tag.

**Game check**:
The launcher's read-only checks of the game's install (the code calls it the install check), shown on the Hunt now pages as one line with a button that fixes the first problem; a red one stops **Start Game**.

**Problem report**:
The zip the launcher builds when the game fails: the game's logs (cleaned of passwords and tokens), its settings and a few facts about the PC. The player saves it or sends it to the community server, which gives a reference to quote; Settings also builds one at any time.

**Website**:
This project's website: profiles, trophies, leaderboards and account pages.

**Mock**:
A website or launcher run with no server address (`SERVER_URL`, `server_url`): the website's services return fixed, fictional data. The launcher keeps its real ones (the game, its settings and folders, the update, the cleanup, Steam's Play option, the player kit, the Discord news) and mocks the rest.

**Hunterscore**:
A player's score over the rank rows of the facts file: per row its ethical kills or pickups, at most 1000, summed. Its display name, on the website, in the launcher and in player docs, is "HunterScore" (one word, capital H and capital S): a brand name like gm$ and em$, never translated. Code and internals docs write `hunterscore`.
_Avoid_: Hunter Score, hunter score (in player-facing text), trophy score

**Hunterscore board**:
The players of the community server in hunterscore order; a player's rank is their place on it.
_Avoid_: ladder, leaderboard (the website's boards of the other kinds)

**Rank row**:
One line of a profile's ranks tab: a species, a weapon or a kind of collectable, with the player's ethical kills or pickups of it. Not the player's rank on the hunterscore board.

**Linked Roles**:
Discord's feature that lets a Discord server give roles from data an application holds about a member. Here a player links their Discord account to their account on the community server once, and the server tells Discord their hunterscore (the role data and the profile box); "Verified hunter" and "Veteran" are normal roles that the **role bot** gives, and "Linked" is the one Linked Role, which the player claims once so that Discord shows the profile box. The first link of an account and of a Discord account also pays 5000 gm$ and 250 em$, once ever. Not the Discord invite (`link_discord`), which only shows the community's Discord server.

**Reward ledger**:
The server's record of the Discord accounts paid the Linked Roles reward: one keyed hash of the Discord id each, tied to no account once that is deleted. The one part of a Discord link that outlives a deleted account.

**Role bot**:
A second Discord application's bot that the community server uses to give and take away the Discord server's normal roles "Verified hunter" (linked) and "Veteran" (hunterscore of `discord_veteran_at` or more, the server setting, default 20000) for linked players, and to post the [bug bounty](docs/server.md#bug-bounty) reward messages in the bug forum and set the Rewarded tag on the post (the forum permissions as well as Manage Roles). Discord's managed Linked Roles cannot be given by a bot. Not the project application's own bot.

## Hunting

**Reserve**:
One of the game's hunting areas, with its own map, species and lodges.

**Hunt**:
One outing on a reserve, from its start to its end; the game calls it an expedition.

**Lodge**:
A house on a reserve's map where a hunt can start and the player reaches their lodge inventory. The docs and the code also say lodge for a trophy lodge.

**Tent**:
A shelter the player places on a reserve; like a lodge, a hunt can start there and the lodge inventory is in reach.

**Spot**:
To study an animal through binoculars or a scope, which records it as spotted.

**Harvest**:
An animal the player killed and then confirmed at its body, which records it; the game also says confirmed kill.

**Score**:
The measure of a harvest by its species' method (from its antlers, horns, skull, weight and the like), shown on its score sheet; some harvests, such as a doe, have none.

**Score sheet**:
The page of a harvest's measurements and the score they add up to.

**Harvest value**:
A harvest's percentage from how quickly the animal died and how little the trophy was damaged; higher is better.

**Cross-species score**:
A harvest's score put on one scale for every species, so that species compare; the harvest pays it in gm$, rounded, when it is above 0. Shortened to CSS.

**Permitted ammunition**:
The ammunition the game allows on an animal: its species' list for a normal animal, the seasonal event's silver ammunition for a possessed animal or an event creature.

**Disqualified**:
Said of a harvest of which a hit used ammunition not permitted on its animal: it has no score, no trophy shot, no leaderboard place and no taxidermy, and pays nothing.

**Ethical kill**:
A harvest that is not disqualified; only these count in the rank rows.

**Collectable**:
An object on a reserve that the player finds and picks up, such as a shed antler.

**Pickup**:
One collectable picked up; pickups count in the rank rows of their kind.

**Trophy shot**:
The photo a player takes of their harvest at its body.

**Harvest card**:
The card of facts about a kill (species, score, weapon, distance, organs hit, shooter, reserve, date, weight) that the picture viewer draws over a trophy shot on request, with the look the player chose; the stored picture is never changed.

**Local trophy shot**:
The picture of a trophy shot the game saved on the player's own PC; sent back from the restore page, it waits for an operator, who approves it as the picture of one of the player's own kills that has none, or puts it in the player's gallery with no kill and no score (an imported picture).

**Taxidermy**:
Turning a harvest into a trophy, full body or skull, for em$ or gm$ during its offer window, normally 72 hours after the harvest.

**Trophy**:
A taxidermized or skull-mounted harvest, or one restored from the original; the player can mount it in a trophy lodge.

**Trophy lodge**:
A building a player owns where they mount their trophies and weapons for other players to visit; the profile area "Lodges" lists them (the docs and the code often say lodge alone).

## Weapons

**Weapon family**:
The weapon items that are one weapon type: the same name whatever the finish, items whose definitions derive from the same base, and items whose description names the weapon whose skill they share. Every weapon item is in exactly one; a weapon with none of these is its own family (docs/server.md, "Weapon families").
_Avoid_: weapon group, weapon class

**Weapon type**:
What a player means by one weapon: a weapon family, with all its finishes. It has one shooting skill; achievements stay per variant.
_Avoid_: weapon model

**Finish**:
A variant of a weapon type that differs in its look (skin, engraving, event or creator variant), whether or not it has a name of its own. A finish shares the weapon type's shooting skill.
_Avoid_: skin (alone), texture

**Representative**:
The weapon item that stands for its weapon family: the lowest id among the members whose definition has no parent, or among every member when none qualifies. The family's one shooting skill is stored under it and the Skills tab names the weapon type by it.

## Inventory and wallet

**Loadout**:
What the player carries on a hunt; a saved loadout is a named set the player can pick at launch.

**Lodge inventory**:
The items the player owns that are neither carried nor placed on a reserve; in reach at a lodge or a tent.

**Start kit**:
What a new account starts with, the items and wallet of the facts file's `start`; at every hunt start the free ammunition and the free water bottle are refilled, and an older account is given any item the kit has added since. Not the **Player kit**.

**Capacity**:
How much a loadout can hold; a backpack (the Increased Capacity item) adds to it.

**gm$**:
The game's currency earned by playing: harvests, missions and daily missions pay it, and the store sells for it.

**em$**:
The game's other currency, which the original sold for money; the store prices most items in it, and some missions pay it.

**Wallet**:
A player's em$ and gm$ balances and the history of their changes.

**Membership**:
The kind of account a player had on the original: a free guest, or a membership of some months the original sold; shown in a profile's header.

**License**:
The right to hunt a species or on a reserve, which the original sold; on the community server every player holds all of them unless the operator turns that off.

## Multiplayer and events

**Multiplayer game**:
A hunt one player hosts and others join from the launcher's games list. The games connect to each other; the community server creates the game and lists it.

**Punch-through server**:
The small UDP server that introduces a joiner to a host behind a home router, so no port needs forwarding.

**Host ban**:
A multiplayer host's own ban of a player from the host's games (the Ban button of the in-game players page); never a ban from the server, and only that host lifts it.

**Hold** (held profile, held account):
The operator's reversible mark that delays and watches without banning. A held archived profile sends every claim of it to the operator; a held account (kept by Steam id, like a ban) has its claims and renames wait and posts an alert for each sign-in, start, claim lookup and hunt. The player sees nothing different. `admin hold-profile`, `hold-account`, `unhold-…`, `hold --list`, `hold-note`, `hold --report`; listed by `review list`.

**Locked account** (lock):
An account the operator froze, for a dispute, a legal request or a takeover: its owner cannot sign in, start the game or play (the website and the launcher say "This account is locked"), every other player finds it as a handle that does not exist, and none of its data changes; an unlock gives everything back (the player signs in again). Kept by Steam id, like a ban; not a ban, which ends the account's access for good (its reason is the operator's, never shown to the player). `admin lock-account`, `unlock-account`, `lock --list`; listed by `review list`.

**Add-on**:
An animal beyond the original game's that a player can switch off for his hunts; not tied to an event.

**Seasonal event**:
A themed event the operator switches on for a window of time on some reserves, with its own creatures and missions. Each player can turn it off ("Play seasonal events"), unless the operator locked that event.

**Event creature**:
A creature that lives only on the reserves of a seasonal event while it runs, such as the werewolf or the wendigo.

**Possessed animal**:
The seasonal event's version of an ordinary species on its reserves: the event's coat, much more health, and only the event's silver ammunition permitted on it. Players who turn the event off get the normal animals. The coyote and the blacktail deer in their event coat are possessed like the others.

**Event animals**:
The event creatures and the possessed animals together: the animals judged by the event's permitted ammunition (the store's second "Permitted for" table); a normal animal is judged by its species' own list.

**Campaign**:
A seasonal event's count of one animal (for Halloween 2026 the possessed feral hog) over all its players; each tier the community reaches pays its em$, and the highest tier's trophy, given by the operator after the event ends to every player who plays seasonal events and counted at least the event's minimum.

**Season**:
A leaderboard period of the community server: 0 is all time, 1 the harvests restored from the original (up to 2026-11-11), 2 and later the server's own, each started by the operator. A harvest belongs to the season its kill time falls in; an ended season has a Hall of Fame.
_Avoid_: seasonal event (a themed event of creatures and missions, not a leaderboard period)

## Anti-cheat

**Anti-cheat service**:
A closed program, not part of this repository, that the operator may run beside the community server; the server passes it bytes and facts and applies its decisions ([docs/server/anti-cheat.md](docs/server/anti-cheat.md)).

**Shadowed hunt**:
A hunt the anti-cheat service marked to be left out of the boards, rankings, galleries and statistics others see; its owner still sees it there.
_Avoid_: deleted or banned hunt

**Held hunt**:
A hunt the anti-cheat service marked held: it stays on the boards, but its trophy post waits and the prize dry run names it. Not a **Hold**, which the operator puts on a profile or account.

**Solo-only player**:
A player the anti-cheat service limited, until a given time, to playing alone: they cannot join a multiplayer game, and nobody can join theirs.

**Brought harvest**:
A harvest that one player's game brought to another player in a multiplayer game, stored with who brought it, so that it can be left off the boards for others.

## Missions

**Mission**:
A task a player activates and finishes in hunts for a reward; it has one or more objectives and is finished when all of them are.

**Mission pack**:
A group of missions about one species, weapon or theme; some missions need earlier ones of their pack first.
_Avoid_: mission group, chain

**Daily mission**:
The mission on a player's daily calendar, picked by the date and the difficulty of the player's streak day (a calendar frozen after a broken streak keeps the one it showed); finishing it continues that streak.
_Avoid_: daily challenge

**Giver**:
The character who gives a daily mission, shown with their portrait.

**Streak**:
The days in a row a player finished their daily mission, numbered Day 1, 2, 3 and on (not again from 1 every 7 days); a missed day breaks it, unless it is protected, and the player then resumes it or starts again at day 1; a streak that was never broken starts by itself.

**Streak protection**:
One free protected day in any 14 days: a single missed day goes by unpaid and uncounted, and the streak goes on.

**Resume Streak**:
The store card that continues a broken streak at the day after its last one, however long ago it broke.

**Difficulty**:
Easy, Medium or Hard: the level of a day's daily mission, set by the day of the streak; a harder one pays more.

**Objective**:
One line of a mission, such as "Harvest a Whitetail Deer buck with at least 8 typical points"; met by what the player does after the mission is active.

**Not understood**:
Said of an objective the community server can't judge yet: it can't be newly met, and an earlier finish of it stays.
_Avoid_: unsupported

**Overridden rule**:
The rule of one objective that the operator states in `mission_rules.json`, in the words `coverage --rules` prints, instead of the server's reading of its title; it is judged like any other rule.

**Mission area**:
A place the game names that a mission asks the player to be in ("east of the lodge"). The game tells when the player enters most of them; for the others the operator's `mission_areas.json` gives the shape, and the player's position at the killing hit decides.

**Named animal**:
An animal a mission objective names ("Old Mossback" at a place), which the game does not mark. With `spawn_named_animals` the community server places it with the hunt's start (in a multiplayer hunt for the host's objectives only, and not an animal with a coat) and only that animal meets the objective; without the setting, any animal of its species near the place does.

**Clue**:
What an animal leaves that the player identifies: footprints, droppings, a call, a blood trail, bedding, rooting or water bubbles. No title names the last two, so only an objective that follows one animal's trail counts them.

**Track**:
Footprints, as in "ID tracks from a Grey Wolf" or "ID 3 tracks from a Moose", and wherever a title names tracks beside another kind of clue ("tracks or droppings", "tracks, droppings or calls"). Following one animal's trail, two or more tracks to locate or find ("Locate 3 Elk tracks") or two or more from the same animal ("3 tracks from the same animal"), counts clues of any kind from that animal in one hunt.
_Avoid_: clue (when footprints are meant)

**Footprints**:
The clue of an animal's feet on the ground, walking or fleeing; titles also say footprint or footsteps.

**Typical points**:
The antler points of an animal's typical antler shape, both antlers added: 5 on each side is 10. Not the abnormal points.
_Avoid_: points (alone), tines

**Abnormal points**:
The antler points outside the typical shape, counted apart on the score sheet.

**Reopen**:
To set a finished objective back to not met because no harvest or clue recorded on the community server since the mission was activated meets it (for a single-hunt mission, only the one hunt that meets most of its finished objectives counts); the player keeps the reward already paid, and the mission pays again when finished again.
_Avoid_: revert, reset

## Daily links

**Daily links**:
The operator's own links (setting `daily_links`, table `daily_link_claims`) listed in the Rewards page's "Daily rewards" section. Opening one from the page pays its reward once per account, link and UTC day, as the wallet row "Daily reward". It needs no play, so it is not the daily mission's reward ("Reward for Daily Mission").
_Avoid_: daily bonus, login reward

## Referrals

**Referral code**:
The 8-character code (letters A-Z and digits 2-9, no look-alikes) every account has, with its `/join/<code>` invitation link. A player enters one friend's code once, at sign-up or within 72 hours after registering (31 days from the feature's release for an account made before it); never his own. Two players may recruit each other.
_Avoid_: invite code, promo code

**Recruit**:
A player who entered another player's referral code. He gets the recruit reward at once; once he qualifies he is counted toward the recruiter's reward levels, unless the weekly cap or a hold keeps him uncounted for now, or he shared the recruiter's device when he qualified (then never).
_Avoid_: referral (for the player), invitee

**Recruiter**:
The player whose referral code a recruit entered; rewarded step by step as his recruits are counted.
_Avoid_: referrer, inviter

**Qualification**:
What a recruit has to do for the recruiter to count him: play at least 2 hours on this server and gain at least 10 hunterscore, both counted from the moment the code was entered (a restored profile's old hours and score do not count). Both numbers are server settings. A recruit whose account or Steam id is banned never qualifies.
_Avoid_: validation, activation

**Reward level**:
A step of the recruiter's ladder: reaching its number of counted recruits (1, 3, 5, 10, 20 by default) pays its reward once. A reward is gm$, em$ and items, set by the operator; with none set the level is reached and the pages say the reward is to be announced. At most 5 recruits a week are counted (the weekly cap), and rewards are never taken back.
_Avoid_: tier (in the pages), rank

**Discord milestone**:
A reward level of the same system counted on the recruits that are counted and also linked their Discord account (**Linked Roles**); its reward is a setting too.

## Bug bounty

**Bug bounty**:
The reward the server pays by itself, once, to the player whose Discord bug report led to a GitHub issue, when that issue is closed as completed: gm$, em$ and items by the issue's priority label, all set by the operator. A report that comes after its issue, a thread already paid, a reporter without linked Discord and an issue closed as not planned are paid nothing; a private report of an exploit is paid by command only.
_Avoid_: reward for bugs, bug payout

**Report thread**:
The Discord forum post (in #bug-reports) a bug report is made in. The issue that came from it starts with `Discord report: <thread link>`; the thread's owner is the reporter, and its age against the issue's decides whether the report came first.
_Avoid_: ticket, bug post
