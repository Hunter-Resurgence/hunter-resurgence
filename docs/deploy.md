# Deploy the website and the community server

## What this is

The [website](website.md) (`src/Web/`) and the community server ([server.md](server.md), `server/Server/`) in containers on one Ubuntu 24.04 VPS, behind Caddy and Cloudflare. Without `SERVER_URL` the website is the **mock** website: its pages show fixed, fictional data. With it (as in `compose.yml`) the sign-in, the store and buying, the profiles, the hunterscore and minigame boards, the wallet, the missions, the friends, the messages and the restore page are the community server's, the news are the server's own posts ([server.md](server.md#news)), and the pages without a source are hidden ([website.md](website.md#sign-in), [Known limits](#known-limits)). A banner at the bottom of every page (`Wip.Banner` in `src/Ui/Strings*.resx`) says that some features of the original are still missing; remove it when that is no longer so.

| File | Purpose |
|---|---|
| `src/Web/Dockerfile` | the image (build context: the repository root). It listens on port 8080 as a non-root user. Its SDK tag is the version of `global.json` and its `aspnet` tag the runtime that SDK ships: a new SDK means `global.json`, both tags and every `packages.lock.json` (`dotnet restore hunter-resurgence.slnx --force-evaluate` with that SDK) in one change, or the locked restore fails with NU1004 |
| `deploy/compose.yml` | production stack: `caddy` (ports 80 and 443) in front of `web` and `server`, plus `server-backup` ([Backups](#backups)) and `natpt` (UDP 10000 straight on the host, [Punch-through server](#punch-through-server)). `web` and `server` are on `internal` only, `server-backup` on no network. The named volume `dataprotection` keeps the website's cookie-signing keys (`/home/app/.aspnet/DataProtection-Keys`) across deploys, so cookies stay valid; the Dockerfile gives that folder to the app user, and a new named volume takes its owner. `serverdata` holds the server's databases at `/data`, `serverbackups` the copies. The Caddy image is pinned to a minor tag (`caddy:2.11`); Dependabot's `docker-compose` entry for `/deploy` updates it weekly |
| `deploy/Caddyfile` | the site `{$SITE_DOMAIN}` with the Cloudflare origin certificate: game requests and the server's own paths (`/auth/*`, `/account/*`, `/discord/*`, `/hooks/github`, `/hunters`, `/hunters/*`, `/catalog/*`, `/photos/*`, `/stats/*`, `/news`, `/news/*`, `/maintenance`, the minigame boards under `/leaderboards/*`) to `server`, the rest to `web` ([routing](#the-community-server)); the game's direct host `play.{$SITE_DOMAIN}`, all of it to `server` ([The game's direct host](#the-games-direct-host)); then `import sites/*.caddy` |
| `deploy/.env.example` | the values of `.env` |
| `server/Server/Dockerfile` | the community server's image, like the website's (same SDK and runtime tags, bumped together; build context: the repository root): non-root, listens on plain HTTP on port 8080 (the proxy's side), `SERVER_SETTINGS=/srv/settings.json`, and creates `/data` and `/backups` owned by the app user, because an empty named volume takes the owner of the folder it is mounted over |
| `server/natpt/` | the punch-through server's image: `ptserver.cpp` (RakNet's NAT plugin and the clients file, about 70 lines) and a Dockerfile that clones RakNet at commit `44ec8ec`, changes one line of its message numbers and builds only what the server needs ([Punch-through server](#punch-through-server)). Build context: `server/natpt` |
| `deploy/firewall.sh` | ports 80 and 443 for Cloudflare only |
| `deploy/rollout.sh` | the deploy's roll-out on the VPS: new tags, health check, the old tags back only when the server fails and the previous server image opens the database ([Deploys](#deploys)) |
| `deploy/compose.dev.yml`, `deploy/Caddyfile.dev` | local test on `https://localhost` |
| `.github/workflows/ci.yml` | the `build` job runs the launcher's publish step without a tag: for `src\Launcher\publish.cmd` it installs `vpk`, checks that the publish folder holds the exe, `settings.json`, `wwwroot` and `dxvk` (DXVK's `d3d9.dll` and its licence, which the publish downloads and checks by SHA-256, [launcher.md](launcher.md#vulkan-renderer-dxvk)) and that the release folder holds the Setup, the full package and `releases.win.json`, then runs the Setup silently and checks the installed exe and the link scheme, and uninstalls it and checks that the link scheme is gone |
| `.github/workflows/ci.yml` | the `server-ubuntu` job runs the server's tests on Ubuntu ([server.md](server.md#tests)), the only run of them; the `changes` job skips `build`, `server-ubuntu`, `scripts` and the `docker*` jobs (not `checks`) for a pull request that changes only `docs/` and `.md` files |
| `.github/workflows/ci.yml` | the `checks` job (pull requests only, never skipped by `changes`) runs the scripts of `tools/checks/` on the pull request's title and changed files: title, big files, translations, JSON and YAML, formatting of `.cs` files ([CONTRIBUTING.md](../CONTRIBUTING.md#commits)); with `build` and `server-ubuntu` it is a required check of the `main: reviewed changes` ruleset |
| `.github/workflows/ci.yml` | the `docker-natpt` job builds `server/natpt` and checks that the server starts, logs that it listens on UDP 10000 and stops within 3 s on `docker stop` (run with `--init`, as compose does) |
| `.github/workflows/ci.yml` | the `docker-server` job builds the server's image, starts it with an empty install and checks that it answers, that the app user can write `/data`, that `server backup` runs, and that the backup loop of `compose.yml` stops within 3 s on `docker stop` (with `--init`) |
| `.github/workflows/ci.yml` | the `docker` job builds the image, starts it and checks that `/feed` shows the banner and names the fingerprinted `shell.<hash>.js` (the import map, see [website.md](website.md#build-and-run)), that `/robots.txt` is served ([website.md](website.md#build-and-run)), and that `/feed` and a 404 carry the security headers ([website.md](website.md#security-headers)) |
| `.github/workflows/ci.yml` | the `scripts` job runs actionlint on the workflows, `docker compose config` on `deploy/compose.yml` with `deploy/.env.example` (and that `natpt` and `server-backup` have `init: true`), shellcheck on `deploy/firewall.sh`, `deploy/rollout.sh` and the git hooks of `tools/hooks/`, the roll-out script against stub `docker`, `curl`, `date` and `sleep` (sleep moves the stub clock: no real waiting) (healthy, also a server that answers after 150 s: the new tags stay, also with a punch-through tag of its own (second argument) that lands in `NATPT_TAG`; a restarting server whose previous image opens the database: the old tags are back; a healthy server beside a 502 or a game's direct host that does not answer: the server is never stopped and the new tags stay; a previous image that refuses the migrated database, a check that errors, or a script stopped during the check: the new tags stay, the new images are started again and the run says whether the release is in place; the stub fails the test on a check that is not the expected command, tag or order, and the test checks that `start_period` matches the script's bound), and the firewall script against stub `iptables` and `curl` (no ranges: it fails and adds no rule; two ranges: the `RETURN`, `DROP` and `DOCKER-USER` rules), and runs the tests of `.github/scripts` (`node --test .github/scripts/*.test.mjs`: the VirusTotal parsing, [VirusTotal scan](#virustotal-scan); the Discord threads script, [Discord threads at release](#discord-threads-at-release); the website's head script that stores the browser's time zone); then it puts the real `Caddyfile` in front of two stub backends and checks which one each path reaches ([routing](#the-community-server)), that the game's direct host reaches the server with its own Host and without a visitor's `X-Game-Host` ([The game's direct host](#the-games-direct-host)), and that a request sent while the backends are gone is answered once they are back ([Deploys](#deploys)). The `docker` job also checks that the app user can write `/home/app/.aspnet/DataProtection-Keys` |
| `.github/workflows/deploy.yml` | build, push and roll out on a `server-X.Y.Z` tag of a commit of `main` whose `ci` passed |
| `.github/workflows/dependabot-locks.yml` | adds the regenerated `packages.lock.json` files to a Dependabot SDK or NuGet pull request |
| `.github/workflows/virustotal.yml`, `.github/scripts/virustotal-notes.mjs` | after a release is published, scans the Setup and the update stub and launcher exe on VirusTotal and appends the result to the release notes ([VirusTotal scan](#virustotal-scan)) |
| `.github/workflows/discord-release-threads.yml`, `.github/scripts/discord-release-threads.mjs` | after a launcher release is published or a server deploy succeeds, tells the Discord forum threads linked in the pull requests it ships, and the issues they close, that the fix is out, and resolves them ([Discord threads at release](#discord-threads-at-release)) |
| `.github/workflows/ghcr-retention.yml` | every Monday (and by hand, a dry run unless told otherwise), deletes the old versions of the three image packages: it keeps the newest 20 tagged versions of each, `latest` and `buildcache`, and removes the rest and the untagged ones older than a week ([Rollback](#rollback)) |
| `.github/workflows/codeql-caches.yml` | every 6 hours (and by hand), deletes the Actions caches `codeql-overlay-base-database-*` that CodeQL's default setup saves for every push to `main` (about 1 GB a day), except the newest per language, the only one CodeQL reads |
| `.github/actions/setup-sdk/action.yml` | installs exactly the SDK of `global.json` for `ci`, `release` and `dependabot-locks`: it reads `sdk.version`, turns `rollForward` off in the runner's copy of `global.json` (never committed), runs `setup-dotnet` with that version and the NuGet package cache (keyed by every `packages.lock.json`) and prints `dotnet --version` |
| `.github/actions/build-image/action.yml` | `docker buildx build` for the `docker*` jobs of `ci`, with the layer cache in the `buildcache` tag of the image's GHCR package (`ghcr.io/<owner>/<repo>-web:buildcache`, `-server`, `-natpt`): read by every run, written (all stages, `mode=max`) by a push to `main` only; a cache that cannot be read or written never fails the build |

**SDK and NuGet updates.** Dependabot opens one weekly pull request, the `dotnet-sdk` multi-ecosystem group in `.github/dependabot.yml`, when a new SDK patch or feature band is out. It is meant to move `global.json` and the `dotnet/sdk` and `dotnet/aspnet` tags of both Dockerfiles together, but it may bump only the Dockerfile tags (#386: `global.json` stayed on 10.0.403, so the lock files were not regenerated and `docker` failed with NU1004): then push a commit that sets `global.json` to the Dockerfile's SDK and start `dependabot-locks` on the branch. A new .NET major is ignored, because it is a migration. A NuGet pull request (the `nuget` entry of `.github/dependabot.yml`) changes the bumped project's `.csproj` and `packages.lock.json`, but not the lock files of the projects that reference it (`server/Server.Tests` references `server/Server`; `tests/Resurgence.Tests` references most of `src` and `tools`). `dependabot-locks.yml` runs on every Dependabot pull request that changes `global.json`, a Dockerfile above, a `.csproj` or a `packages.lock.json`; it skips pull requests by anyone else. It restores with exactly the SDK of `global.json` (`dotnet restore hunter-resurgence.slnx --force-evaluate`; the action turns `rollForward` off for the rest of the job, or the newest 10.0 SDK on the runner would write the lock files) and commits any changed lock files to the pull request's branch as "build: regenerate lock files". The `pull_request` runs on that commit by `github-actions[bot]` are held for approval ("action required"), so the ruleset `main: reviewed changes` sees no required check `build` and the pull request stays blocked (#124 and #117: the ruleset's records of those merges show only `required_status_checks` failing, "Required status check "build" is expected."). The maintainer approves the held `ci` run (Actions, the run, Approve and run; or `gh api -X POST repos/{owner}/{repo}/actions/runs/<id>/approve`; `gh run list --commit <sha> --workflow ci.yml` gives the id). Its checks then count for the pull request, and once they pass it merges with `gh pr merge <n> --squash --delete-branch`, without `--admin` (#386). The held `dependabot-locks` run needs no approval: it would skip the bot's commit. For an SDK update, check that the `aspnet` tag is the runtime that the new SDK ships: Dependabot bumps each tag to its own latest version. If the lock-file job fails, or `build` or `docker` fails with NU1004: start the job again with Actions, `dependabot-locks`, Run workflow, on the pull request's branch, or run the restore with that SDK yourself and push the lock files. After the bot's lock-file commit Dependabot no longer updates the pull request (no rebase, no newer version): comment `@dependabot recreate` to start over from `main`, and the job runs again on the new commit.

**Locked restore.** The `build` and `server-ubuntu` jobs of `ci.yml` and the job of `release.yml` set `RestoreLockedMode: "true"` (an environment variable, which MSBuild reads as the property), so every restore in the job, including the implicit ones of `dotnet build`, `dotnet test` and `publish.cmd`, uses the committed `packages.lock.json` files as they are and fails with NU1004 when one does not match its project. All three build with exactly the SDK of `global.json` (the action above), so the SDK of a release is the one that was reviewed. `global.json` keeps `rollForward: latestFeature` for local builds, which restore unlocked. A pull request that changes a `PackageReference` (or the SDK) without its lock files therefore fails `build` and `server-ubuntu`; regenerate them with `dotnet restore hunter-resurgence.slnx --force-evaluate` using exactly the SDK of `global.json` (a newer local SDK writes its own version of the packages the SDK adds itself, such as `Microsoft.NET.ILLink.Tasks`, so do not commit lock files it rewrote). On a Dependabot SDK or NuGet pull request `build` and `server-ubuntu` fail until `dependabot-locks.yml` has pushed the lock files and a maintainer has approved the held `ci` run on that commit.

## VPS prerequisites

- Ubuntu 24.04, Docker Engine and the Compose plugin from [Docker's apt repository](https://docs.docker.com/engine/install/ubuntu/).
- A non-root user for deploys (`deploy` below) in the `docker` group, with the public half of the deploy key in `~/.ssh/authorized_keys`. Never root.
- That user in `systemd-journal`, once, as root, so it can read the [Logs](#logs) without sudo: `sudo usermod -aG systemd-journal deploy` (applies from its next login).
- The shared network, once: `docker network create edge`.
- The journal's retention, once, as root ([Logs](#logs)):

```
sudo mkdir -p /etc/systemd/journald.conf.d
printf '[Journal]\nStorage=persistent\nMaxRetentionSec=30day\nSystemMaxUse=5G\n' | sudo tee /etc/systemd/journald.conf.d/retention.conf
sudo systemctl restart systemd-journald
```

- `~/web/` of that user holding:

```
compose.yml               copied by every deploy
Caddyfile                 copied by every deploy
rollout.sh                copied by every deploy
.env                      from deploy/.env.example, real values
certs/origin.pem          Cloudflare origin certificate
certs/origin.key          its key (chmod 600)
sites/                    other projects' site files, may be empty
compose.override.yml      optional, host-only additions (below)
```

## The .env

```
SITE_DOMAIN=<domain>
WEB_IMAGE=ghcr.io/<owner>/<repo>-web
WEB_TAG=latest
SERVER_IMAGE=ghcr.io/<owner>/<repo>-server
SERVER_TAG=latest
NATPT_IMAGE=ghcr.io/<owner>/<repo>-natpt
NATPT_TAG=latest
SERVER_DIR=/home/deploy/server
```

`WEB_IMAGE`, `SERVER_IMAGE` and `NATPT_IMAGE` are in lower case. Every deploy rewrites the `WEB_TAG`, `SERVER_TAG` and `NATPT_TAG` lines with the commit sha it rolled out, so the lines have to exist. Every deploy also replaces the `LINK_DISCORD=<url>` and `LINK_SOURCE=<url>` lines with the repository secrets of the same names, the ones the release uses too (no line for an unset secret; `LINK_SOURCE` defaults to the repository the deploy runs from); compose passes them to `web`, and `LINK_DISCORD` to `server` too. The same replacement writes `SETUP_RELEASE=<tag>` from the repository variable of that name when it is set ([The pinned Setup](#the-pinned-setup); unset: no line).

The website's other settings are environment variables of the `web` service: `FORWARDED_TRUSTED`, `IMAGES_DIR`, `LINK_DISCORD`, `LINK_SOURCE`, `SERVER_URL` and `SETUP_RELEASE`. `IMAGES_DIR` is `/images`, where compose mounts `SERVER_DIR/images` read-only: the slot pictures ([images.md](images.md)). `SERVER_URL` is the community server's address on the `internal` network (for example `http://server:8080`). With it the website signs players in through the server (see [website.md](website.md#sign-in)); without it the website keeps its mock session. The server's `web_host` setting must be the website's domain, and Caddy has to send the server's paths (`/auth/*` first, the others in [the routing table](#the-community-server)) to the server for the sign-in links and the launcher to work.

`settings.json` (the other links, see [launcher.md](launcher.md#settingsjson)) is optional. The links come from the `LINK_DISCORD` and `LINK_SOURCE` variables, which win over `link_discord` and `link_source` of the file. To use one, put it in `~/web/` and mount it in `compose.override.yml`, which Compose reads next to `compose.yml` and deploys never overwrite:

```yaml
services:
  web:
    volumes: ["./settings.json:/app/settings.json:ro"]
```

## Cloudflare

- DNS: a proxied (orange cloud) `A` record for `<domain>` pointing at the VPS. For `www`: a proxied record with any placeholder target (for example `AAAA 100::`) and a Redirect Rule from `www.<domain>` to `https://<domain>`, keeping the path and the query string, 301. The VPS serves `<domain>` and the game's direct host `play.<domain>` ([The game's direct host](#the-games-direct-host)).
- SSL/TLS mode **Full (strict)**; Always Use HTTPS on; minimum TLS version 1.2; WebSockets on (the default, Blazor needs them).
- An **Origin Certificate** for `<domain>` and `*.<domain>` (the game's direct host `play.<domain>` and other sites share it), saved on the VPS as `certs/origin.pem` and `certs/origin.key` (`chmod 600`). With these files Caddy requests no certificate of its own.
- The app sends HSTS (`max-age=31536000`, this host only) and the other security headers itself ([website.md](website.md#security-headers)); do not add them in the Caddyfile or Cloudflare too.
- Cloudflare's browser cache time (4 hours) treats a reply by its path (measured on the live site, 2026-12-05). A **dynamic** reply (a path with no file extension or a data one: the server's JSON, `/news/<id>/picture`, `/images.json`, the pages; `cf-cache-status: DYNAMIC`) keeps the `Cache-Control` we send (`/news` `public, max-age=60`, `/stats/online` `public, max-age=30`, `/images-missing.json` `public, max-age=300`). A **file with a static extension** (`.css`, `.js`, `.png`, `.jpg`, `.ico`, `.txt`, ...) is cached at the edge and keeps ours only when it says `no-store` or a `max-age` of 4 hours or more (`/images/<file>` and the `_framework` files: `public, max-age=31536000, immutable`); any shorter `max-age` and `no-cache` come back as Cloudflare's `max-age=14400` (`/robots.txt`, `/favicon.ico`). `/photos/<id>/avatar.jpg` has a static extension: it is sent with `max-age=14400` (the 4 hours it gets anyway), and the gallery's pictures with `no-store`. The game's browser keeps its disk cache between starts, so a game that fetched such a file keeps using it for up to 4 hours after a server change. The in-game page's `client.js`, `client.css` and `libs.css` are linked under a `?t=` token that is changed with them ([server.md](server.md#style-sheet-pictures)); any other file of the page (locale scripts, other scripts) can be up to 4 hours stale after a server change.

Caddy passes Cloudflare's `CF-Connecting-IP` to the apps as `X-Forwarded-For`. The website accepts forwarded headers from Caddy's address only (`FORWARDED_TRUSTED`): `caddy` has a fixed address on `internal` (`172.30.10.2`, in a pinned subnet `172.30.10.0/24`, both in `deploy/compose.yml`), and `FORWARDED_TRUSTED` and the server's `trusted_proxies` repeat it: change them together. The website has a fixed address too (`172.30.10.3`), and the server's `trusted_proxies` lists it as well: the website passes its visitor's address (the one it got from Caddy) to the server in `X-Forwarded-For` on every call it makes for him, so that the server can keep the addresses of the signed-in accounts ([server.md](server.md#network-logs)); without that entry the server ignores the header, the website's calls come from a private address and nothing is recorded for them. The entry is added **alongside** Caddy's, and `FORWARDED_TRUSTED` of the website stays Caddy's address only. Put it in `settings.json` and restart the server **before** the release that records addresses is rolled out (it is harmless earlier): a sign-in already records the browser, because Caddy sends `/auth/*` straight to the server, but a page of the website is recorded only through this entry. The header is trustworthy only because the firewall lets nothing but Cloudflare reach ports 80 and 443.

### The network number header

The server keeps the autonomous system number of the network each hunt connected from ([server.md](server.md#network-logs), `expeditions.asn`). Cloudflare gives it to the origin only through a rule, and **the rule must exist before this release is deployed**: Caddy passes `X-Client-ASN` on and the server believes it from Caddy, so without the rule (which overwrites whatever a visitor sends) a player could write any number into the `asn` of his own hunts. The server before this release ignores the header, so the rule is safe to create now. It works on the free plan (Transform Rules are available to every plan, 10 active rules on Free).

1. In the Cloudflare dashboard, the zone, **Rules** > **Overview** > **Create rule** > **Request Header Transform Rule**.
2. **Rule name** `Network number`; **When incoming requests match**: *All incoming requests*. The rule must cover every request: it overwrites a header a visitor sends himself, which the server would believe from Caddy.
3. **Modify request header**: *Set dynamic*, **Header name** `X-Client-ASN`, **Value** `to_string(ip.src.asnum)`. **Deploy**.

The name is `X-Client-ASN` and not `CF-Connecting-ASN` because Cloudflare does not let a rule set or modify a header whose name starts with `cf-` or `x-cf-`. `ip.src.asnum` is the AS number of the client address, a whole number (`to_string` makes it text, as a header value must be). Caddy passes the header on; the server believes it from `trusted_proxies` only, and only as a whole number from 1 to 4294967295. Check after the rule is in: a hunt started after it has `asn` in `review diagnostics <account>` (the networks of the last 14 days).

Cloudflare's pages: [Request Header Transform Rules](https://developers.cloudflare.com/rules/transform/request-header-modification/) (the `cf-` rule, the empty value removing the header), [create one in the dashboard](https://developers.cloudflare.com/rules/transform/request-header-modification/create-dashboard/) (*Set dynamic*), [its parameters](https://developers.cloudflare.com/rules/transform/request-header-modification/reference/parameters/) (`to_string()` for a non-text value), [the field `ip.src.asnum`](https://developers.cloudflare.com/ruleset-engine/rules-language/fields/reference/ip.src.asnum/) and [availability by plan](https://developers.cloudflare.com/rules/transform/#availability).

### Cloudflare IP Access rules

The server mirrors its bans of IP addresses and ranges ([server.md](server.md#ip-bans)) as Cloudflare **IP Access Rules** (action *Block*) of the zone, so that Cloudflare refuses the visitor before the request reaches the VPS. It needs an API token and the zone's id in `settings.json`; without them a ban still holds in the server and nothing is sent to Cloudflare. The operator's steps, once:

1. In the Cloudflare dashboard: **My Profile** > **API Tokens** > **Create Token** > **Create Custom Token**. Permissions: **Zone** > **Firewall Services** > **Edit** (the scope the rules need, and nothing else). Zone Resources: **Include** > **Specific zone** > `<domain>`. Create it and copy the token (it is shown once).
2. The zone's id is on the zone's **Overview** page, in the right-hand column (**API** > **Zone ID**): 32 hex digits.
3. In `SERVER_DIR/settings.json` on the VPS, and nowhere else (never in the repository, a workflow, an issue or `.env`): `"cloudflare_api_token": "<token>"` and `"cloudflare_zone_id": "<zone id>"`, both or neither (the server refuses to start with one of them). Then restart the server (`docker compose restart server`): it reads the file at start, and `docker compose up -d` leaves a running container as it is when only the bind-mounted file changed (so for these settings and for `trusted_proxies` use `restart`, not `up -d`).
4. Check: `docker compose exec server dotnet server.dll admin ban-ip 203.0.113.9 test` prints `banned 203.0.113.9/32 (Cloudflare: pending, the running server mirrors it)` (the command line only writes the ban: the **running** server makes the rule, within about 5 seconds), `admin ban-ip --list` then says `mirrored at Cloudflare`, the rule is in the dashboard under **Security** > **WAF** > **Tools** > **IP Access Rules**, and `docker compose exec server dotnet server.dll admin unban-ip 203.0.113.9` makes the server remove it again. Only the running server calls Cloudflare, so a rule that appears shows that it was restarted with the settings; if `--list` keeps saying `pending` or `failed (...)`, the server has no settings or Cloudflare refuses them (`docker compose logs server`). After the restart, check the website's own path, not the sign-in: with a session that already exists, open a page of the website (not `/auth/*`) from an address the account has not used yet (a phone on mobile data), and `docker compose exec server dotnet server.dll review diagnostics <your account>` must list that address among the account's addresses within a minute. If only the addresses of your sign-ins are there, the website's address is missing from `trusted_proxies` or the server was not restarted.

The token is never logged and never in an admin reply. A ban Cloudflare refused (a wrong token or zone, a timeout) is logged by the server and listed as `Cloudflare: failed (...)` by `admin ban-ip --list`; the server tries again within a minute, and `admin ban-ip --sync` makes it reconcile the whole zone at its next pass. Cloudflare's own page for the rules: [IP Access rules](https://developers.cloudflare.com/waf/tools/ip-access-rules/) (the API: [Create an IP Access rule](https://developers.cloudflare.com/api/resources/firewall/subresources/access_rules/methods/create)).

## Firewall

- `ufw`: default deny incoming; allow SSH from your own address or range only (`ufw allow from <your-range> to any port 22 proto tcp`).
- **Pitfall:** Docker publishes container ports through its own iptables rules, before `ufw`'s, so `ufw` rules do **not** protect ports 80 and 443. The rules for them go in Docker's `DOCKER-USER` chain. `deploy/firewall.sh` reads Cloudflare's [IPv4](https://www.cloudflare.com/ips-v4) and [IPv6](https://www.cloudflare.com/ips-v6) ranges, rebuilds a `CLOUDFLARE` chain with them (anything else is dropped) and jumps to it from `DOCKER-USER` for ports 80 and 443 on the public interface. Running it again replaces the old ranges. If Cloudflare sends no ranges, it stops with an error and changes nothing (the `scripts` job checks this against stub `iptables` and `curl`).
- **Cloudflare's "Pseudo IPv4"** stays off (the default): with "Overwrite headers" it would replace an IPv6 client address by a made-up IPv4 one, and the server could no longer see that a host is on IPv6 (the `network` reason of [server.md](server.md#multiplayer)).

```
sudo install -m 755 firewall.sh /usr/local/sbin/cloudflare-only
sudo cloudflare-only eth0          # the public interface: ip -br addr
```

iptables rules are lost on reboot, and Cloudflare changes its ranges now and then: run the script after Docker starts and once a week, with `/etc/systemd/system/cloudflare-only.service`:

```ini
[Unit]
After=docker.service network-online.target
Wants=network-online.target
[Service]
Type=oneshot
ExecStart=/usr/local/sbin/cloudflare-only eth0
[Install]
WantedBy=multi-user.target
```

and `/etc/systemd/system/cloudflare-only.timer`:

```ini
[Timer]
OnCalendar=weekly
Persistent=true
[Install]
WantedBy=timers.target
```

then `sudo systemctl daemon-reload && sudo systemctl enable --now cloudflare-only.service cloudflare-only.timer`.

Test from a host that is not Cloudflare: `curl -m 5 --resolve <domain>:443:<vps-ip> https://<domain>/` must time out, while `https://<domain>/` through Cloudflare works.

## First start

1. Copy `deploy/compose.yml` and `deploy/Caddyfile` to `~/web/`, create `.env`, `certs/` and `sites/` (above), and the server's folder with its `images/` subfolder, as `deploy` ([The community server](#the-community-server)); a folder that compose has to create belongs to root and `deploy` cannot copy pictures into it.
2. Make the images public once they exist (after the first deploy run): GitHub, the packages `<repo>-web`, `<repo>-server` and `<repo>-natpt` of `<owner>`, Package settings, Change visibility, Public. The repository is public and the images hold no secrets, so the VPS pulls without a login. (If they must stay private: `docker login ghcr.io` on the VPS with a token that has `read:packages` only.)
3. `cd ~/web && docker compose up -d`, then `docker compose ps`: `web` and `server` healthy, `caddy`, `natpt` and `server-backup` running.
4. Open `https://<domain>/` through Cloudflare.

## Deploys

`.github/workflows/deploy.yml` runs when a tag `server-MAJOR.MINOR.PATCH` is pushed. The website and the community server have this version of their own, separate from the launcher's `vX.Y.Z` (`release.yml`): a merge to `main` deploys nothing, a launcher release deploys nothing, and a server tag releases no launcher. Patch: fixes only; minor: anything new; major: a change that needs the operator (a new setting, a file on the host). The first is `server-1.0.0`.

```
git checkout main && git pull
git tag -a server-1.1.0 -m "What changed, one line per change"
git push origin server-1.1.0
```

`git log server-1.0.0..main --oneline` lists what the next deploy takes. The run first checks, and fails without rolling anything out, that the tag has that form, that its commit is on `main` (a commit of an unmerged branch is refused), and that the `ci` run of that commit's push to `main` succeeded; a tag pushed while that `ci` still runs waits for it, up to 30 minutes. Deploys run one at a time, in the order the tags were pushed: push one tag at a time. Forks get no secrets. Then the deploy:

1. builds the website and server images from that commit and pushes `ghcr.io/<owner>/<repo>-web:<sha>` and `-server:<sha>`, each also as `:latest`; the layers come from the `buildcache` tag that the `ci` run of the same commit on `main` wrote, so the log shows them `CACHED` and nothing is compiled again. The punch-through image is `-natpt:<natpt sha>`, where `<natpt sha>` is the last commit up to the tag that changed `server/natpt` (its whole build context): when GHCR has that tag already, nothing is built or pushed for it, so the image the host runs is the same image id and `docker compose up -d` leaves the `natpt` container running ([Punch-through server](#punch-through-server));
2. copies `compose.yml`, `Caddyfile` and `rollout.sh` to `~/web/` over SSH, writes `LINK_DISCORD`, `LINK_SOURCE` and, when the variable is set, `SETUP_RELEASE` into `.env`, then runs `rollout.sh <sha> <natpt sha>`: it notes the `WEB_TAG`, `SERVER_TAG` and `NATPT_TAG` that run now, writes `<sha>` into the first two and `<natpt sha>` into `NATPT_TAG` (the second argument defaults to `<sha>`), runs `docker compose pull` and `docker compose up -d`, reloads Caddy (also when `up -d` failed, so new images that answer late never run with the old `Caddyfile`), checks the health (below) and removes dangling images. Compose stops the old `server` before it starts the new one, so two never write the database at once.

The server takes about 10 s from its start to answering on the live data (it loads the data files and the state; the hunterscore recount and the missions check run after it listens, and not at all while nothing they read changed, [server.md](server.md#the-start-passes)), more on the first start after a schema change. 80 to 100 s was the time before the passes moved out of the start (#1308), and the bound below stays for a schema step. The deploy allows it 300 s (`bound` in `rollout.sh`): the server's health check in `compose.yml` has `start_period: 300s`, the same number (the `scripts` job of `ci` checks that they match), and checks every 5 s during it (`start_interval`, Docker Engine 25 or newer), so `up -d`, which waits for that health check, returns a few seconds after the server answers; then the checks poll every 5 s until 300 s after the start of `up -d`. A server that needs more than 300 s, even once after a schema change, fails both starts below: raise both numbers together before such a release. The checks: every container of the stack is running (not restarting or exited, and neither `starting` nor `unhealthy` by its own health check), and Caddy, called from the VPS with the site's `SITE_DOMAIN` as Host, answers `/` (the website) and `/stats/game` (the server), and with `play.<SITE_DOMAIN>` as Host answers `/` (the game's direct host, [below](#the-games-direct-host)), each with anything but 502, 503 or 504. A failed `pull` changes nothing: the noted tags go back into `.env` and the run fails.

If the checks fail, or `up -d` or the Caddy reload does, the script prints what failed (the containers and the addresses) and the last 30 log lines of the failed containers, and fails the `deploy` run in one of these ways:

- **The server is healthy** and something beside it fails (Caddy, `web`, `natpt`, an address through Caddy): nothing is rolled back and the server is not stopped, since it may already have migrated the database. The `::error::` names what fails and the commands to look and to start again.
- **The server fails**: the script stops it and starts the previous server image once, alone, on the database (`dotnet server.dll admin news list` in a one-off `server-backup` container named `rollout-probe`, at most 120 s; the previous `SERVER_TAG` only in that command's environment, `.env` keeps the new tags meanwhile). On a database that is not migrated this runs the previous server's start-up passes, which change nothing its own next start would not. Then:
  - it exits 0: the database is not migrated. The script writes the tags it noted back into `.env` and runs `docker compose up -d` again: the previous images run again (the log names the containers). It puts back images only, not the `Caddyfile` or `compose.yml`.
  - it prints `the database is from a newer server`: the new server already migrated the database and the previous one could only restart in a loop.
  - anything else (a timeout, a container that cannot start, a locked database, a settings error): the script cannot tell, so it does not roll back either and prints what the check printed.

  In the last two cases the script keeps the new tags, starts the new images again with the same 300 s and fails the run either way, with an `::error::` that says which: "in place and healthy after a second start" (the release runs; the first start's logs say why it was slow or failed), or "NOT in place" with what still fails and the commands of [Rollback](#rollback) for a failed roll-out after a schema change. A script that stops while the server is stopped for the check (an error, a cancelled run, a dropped SSH session) removes `rollout-probe` and starts that server again on its way out.

Timed, a roll-out ends within about 7 minutes after `pull` (360 s for `up -d`, 60 s for the Caddy reload, one last check), and at worst within about 18 (the same twice, plus 60 s to stop the server and 120 s for the check). The `Roll out` step of `deploy.yml` stops after 25 minutes (`timeout-minutes`), `pull` included. `rollout.sh` is tested with stubs in the `scripts` job of `ci`; the real path runs only on a `server-*` tag.

**Downtime of a deploy.** Compose stops the old `server`, recreates every container whose image or configuration changed, and only then starts the new `server`; the game and the website are unanswered from the stop of the old `server` until the new one is healthy. `natpt` and `server-backup` run with `init: true` (docker's init is PID 1 and passes SIGTERM on): as PID 1 a program with no signal handler, like `ptserver`, or a shell loop ignores SIGTERM, and each stop then waited the 10 s of `stop_grace_period` before the kill, 10 s of every deploy during which the new `server` was not yet started. Now both stop within a second. A backup in progress when `server-backup` stops is cut off, which is safe: it is written as `<name>-<yyyymmdd>.db.part` and renamed when whole ([Backups](#backups)). The `natpt` container is recreated only when `server/natpt` or its entry in `compose.yml` changed (above), so a deploy no longer drops the punch-through server's clients. While `server` or `web` is recreated (the new `server` takes about 10 s before it answers, `web` a few seconds), Caddy holds a request and dials again every 500 ms for up to 50 s (`lb_try_duration` in the Caddyfile's `upstream` snippet), so a player who is hunting or browsing sees a slow reply, not a 502. 50 s is below the game's own 60 s receive timeout, which ends the request in the game; it is no health check or other route's setting, and it only bounds the retries Caddy makes anyway: a failed dial, and for a `GET` also a round trip that failed after connecting (an in-flight `GET` when the old server stops waits for the new one too). Only a failed dial is retried for a request other than `GET`: a heartbeat, an inventory move or a purchase that reached the old container is never sent twice. A restart longer than 50 s still gives 502. The `scripts` job of `ci` checks the waiting: it removes the stub backends, sends a `POST` and a `GET`, and starts the backends again 5 s later; its `docker-natpt` and `docker-server` jobs check that `natpt` and the backup loop stop within 3 s. **Next deploy:** `journalctl -u docker -g 'failed to exit within 10s'` on the VPS, since the deploy started, finds no line for `web-natpt-1` and `web-server-backup-1` (the 2026-12-03 deploy logged both); `docker compose up -d` in the deploy log says `Running` for `natpt` unless `server/natpt` changed.

**Warn the players first.** A deploy cuts the hunts that are running, and a player who is out hunting does not read Discord. Some minutes before the old `server` stops, announce the time on the VPS (UTC, `HH:mm` for today or an ISO time):

```
docker compose exec server dotnet server.dll admin maintenance --at 11:05 --minutes 5 --note "New release"
docker compose exec server dotnet server.dll admin maintenance --cancel
```

Every player in a hunt then gets an in-game notice 30, 10, 5 and 1 minute before, and the website and the launcher show a banner ([Planned downtime](server.md#planned-downtime)). It needs no restart and no schema step. `--cancel` stops it, and so does the time passing: the restart ends it.

Repository secrets, separate from the release secrets in [CONTRIBUTING.md](../CONTRIBUTING.md#releases):

| Secret | Value |
|---|---|
| `DEPLOY_HOST` | the VPS address |
| `DEPLOY_USER` | the deploy user |
| `DEPLOY_KEY` | the private half of that user's SSH key (no passphrase) |

Without them (a fork, or no VPS yet) the run ends with a notice and deploys nothing. The host key is taken with `ssh-keyscan` at every run (trust on first use); the stricter option is a fourth secret with the pinned `known_hosts` line.

Repository secrets (Settings, Secrets and variables, Actions, Secrets), the same ones the launcher release reads ([launcher.md](launcher.md#settingsjson)):

| Secret | Value | Unset |
|---|---|---|
| `LINK_DISCORD` | the operator's Discord invite (`https://`): the website's feed widget, footer icon and support tab line, and the "Join the Discord" line on the launcher's start page when signed in (the server's `environment`; the website's sign-in pages read the website's own); the launcher release reads the same secret | `link_discord` of the website's and the server's `settings.json`, else none |
| `LINK_SOURCE` | the project's repository, linked by the feed's posts whose link is `link:source`; the download page's launcher button and player guide link are built from it | the repository the deploy runs from (`https://github.com/<owner>/<repo>`) |

An unset secret removes its line; spaces and line breaks around a value are trimmed. The launcher release trims `PLAY_SERVER_URL` and `STEAM_APP_ID` the same way: an unset or blank one, a `PLAY_SERVER_URL` that is not an `https://` address (no spaces) or a `STEAM_APP_ID` that is not digits only fails the release. A `LINK_DISCORD` or `LINK_SOURCE` that is not a plain `https://` URL (no spaces, `'`, `$` or `#`) fails the deploy before the rollout, after the image is pushed. The deploy also ends `.env` with a newline before it appends the lines.

## Rollback

Tag an older commit of `main` with the next version and push it: `git tag -a server-1.1.1 <older sha> -m "Roll back to server-1.0.0"`. The deploy rolls that commit out like any other (its image is rebuilt from the commit). A tag is never moved or reused.

**Rolling back to an image from before the bug bounty (#1560)** once the webhook is in use: the older server does not know `POST /hooks/github`, so it answers 404 (the Caddyfile is separate and still sends the path to it) and GitHub does not send a failed delivery again by itself. Every issue closed while the older image runs is unpaid until someone resends its delivery by hand from the webhook's "Recent Deliveries" (kept 3 days) after the roll-forward, or pays it with `admin bounty pay`. Payments already made stay (wallets, items), and the ledger (`bug_bounty`) and the record of paid issues (`bug_bounty_paid`) stay in the database for the roll-forward; the older server ignores both tables, and since `bug_bounty` has no foreign key a restore that changes an account's id still works on it. To avoid losing track, disable the webhook in the repository's settings before the rollback and note the issues closed meanwhile.

**Rolling back to an image from before the bundle shares (#1729):** the older server ignores `bundle_shares` and `bundle_share_payments` (the schema number is unchanged) and its sale of a copy works as before; the copies the back-fill gave a row sell back on it too. `bundle_share_payments` has no foreign key on purpose, so the older server's restore can give an account another id: the ledger rows stay under the old id, and the new server drops them at its next start (a payment the back-fill handled is then read again: its copies have rows, so it finds no run and ties nothing; only a copy sold meanwhile, plus a run of the same items, could be tied once more, which the preview shows). A bundle bought while the older server ran has no row for its copies, as before; the new server's back-fill cannot read it (only payments before `bundle_shares.since` are read), so it stays unsellable.

**Rolling back to an image from before the referral payouts (#1558, #1561, #1568):** (a) once `extra_recruit_reward` or `extra_discord_reward` is in the `referral` block of `settings.json`, the older server does not know the keys and **stops at start** (the whole block is checked at start; the container restarts in a loop): remove both keys from `settings.json` before the rollback, and replace every `"bundles"` entry of a reward (in the `referral` block, in a `bug_bounty` level or in a `daily_links` entry) by its items, or remove it: the older server does not know that key either and stops at start the same way. (b) The schema number is the same, so the older server runs on this database without complaint, but it pays the welcome reward at the entry and leaves `referrals.welcome_ts` empty: after the roll-forward the next `pay-welcome --apply` would pay those recruits a second time. Before any `pay-welcome --apply`, mark the entries the older image paid: `docker compose exec -T server dotnet server.dll admin referral mark-welcome --since <ISO time the older image started, UTC>` lists each entry it would mark (account, handle, entry time) and the count, then the same with `--apply` (it writes one line to the log with the count). It marks only an entry that has no mark and whose recruit has a "Referral reward" wallet row written at the entry (the older server writes that row in the entry's own transaction, so its time is the entry's second or up to 5 seconds after it); an entry with no such row stays unmarked and is paid by `pay-welcome`, as intended. Then check that the `admin referral pay-welcome` dry run lists none of the entries that were paid. Better still: do not set `recruit_reward` until the deploy that brings the marker is settled ([server.md](server.md#referrals)).

**Rolling back to an image from before #1494** (the server that read HAR recordings): that server ignores the data files and reads `recordings_dir`, so keep `~/server/recordings/` until no such rollback is wanted. Before the rollback put back what it reads: `recordings_dir` (`"recordings"`) in `settings.json`, the three HAR files in `~/server/recordings/` (they are still there), and the current `mission_rules.json` copied from `~/server/data-files/` into `~/server/recordings/` (the old one in that folder is older if the rules changed since). Then the old server starts as it did.

**Rolling back to an image from before the public photo links (#1573):** the older server ignores `photo_counter` and the plain display links (it answers them 401 signed out, as before), and nothing is lost. One narrow case: if a photo was deleted while the new server ran (the newest id of all), a photo is uploaded on the older server (it reuses that id and so that name) and the new server is deployed again, the deleted photo's old public link opens the new photo; the new server never hands the id out again, so this needs the rollback in between.

**Rolling back to an image from before the network logs (#1613):** the older server does not know the `country`, `ip`, `asn` and `max_gap` columns of `expeditions` and ignores them (the schema number is unchanged), but it never clears `ip`: while it runs, the 14-day promise of the privacy page lapses and the addresses already stored stay. Once, at the rollback, clear them all (the older server writes none, so nothing newer is lost). Stop the two services that open the database, run the `UPDATE` in a throwaway container with the data volume (`web_serverdata`: the project name `web` and the compose volume `serverdata`), run it as the server's own user (`--user 1654`, the `APP_UID` of the `aspnet` base image that `server/Dockerfile` uses and that owns `/data`) so that no file the server cannot write is left behind, close the connection (`c.close()`: SQLite then replays and removes the `-wal` and `-shm` files itself; never delete them), and start again:

```
cd ~/web && docker compose stop server server-backup
docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; c = sqlite3.connect('/data/state.db'); print(c.execute('UPDATE expeditions SET ip = NULL WHERE ip IS NOT NULL').rowcount, 'addresses cleared'); c.commit(); c.close()"
docker compose up -d
```

The daily copies in `/backups` made while the newer server ran still hold addresses ([Backups](#backups)). Or roll forward again, which clears them by the 13-day rule; the older server also does not read `X-Client-ASN`.

**Rolling back to an image from before the IP bans (#1758):** the older server ignores the tables `account_ips` and `banned_ips` (the schema number is unchanged), but it never purges `account_ips`, deletes an account's rows, enforces a ban or removes a Cloudflare rule. While it runs, the addresses of every account pile up past 14 days, and the bans are not enforced in the server; the Cloudflare rules stay live. A deploy that rolls itself back ([Deploys](#deploys)) does the same: after it, run the clean-up below (the older server is running; stop it first). Before a rollback that is meant to last, clear the addresses (`docker compose stop server server-backup`, then `DELETE FROM account_ips` in `/data/state.db` with the one-line `docker run` above, `account_ips` in place of the `expeditions` update; the bans in `banned_ips` stay for the roll forward) and decide about the rules: `admin ban-ip --list` (run on the newer image) says which bans have one, the Cloudflare dashboard's IP Access Rules (notes `server ban`) lists them, and an unwanted rule is deleted there or by `admin unban-ip` while the newer server still runs (it removes the rule within seconds; `admin ban-ip --list` shows when it is gone) before the rollback. After rolling forward again, `admin ban-ip --sync` makes the running server reconcile the rules with the bans at its next pass (the first pass after a start does it anyway): it makes a rule again that was deleted by hand (the row's stored id is not trusted, the rules are read from Cloudflare by their range) and deletes the rules of ours that no ban names. A backup copy or a restored database holds the rows it had when it was made, the addresses of every deleted account kept for a ban among them: the first purge of the newer server clears what is over 14 days. **Before the server starts on a restored database, compare the dashboard's IP Access Rules (notes `server ban`) with the restored bans** (`admin ban-ip --list`): the server's first pass after a start, and every `admin ban-ip --sync`, makes Cloudflare match the database, so they delete the rules of ours that the restored `banned_ips` does not name, among them the bans made after the copy was taken. Ban those again first, with the server stopped (`admin ban-ip <range>`, from the dashboard's list: the row is written and the server's first pass finds the rule and keeps it). A ban in the database whose rule is missing is made again by the pass.

A deploy whose containers are not healthy rolls itself back, unless the new server already migrated the database (below; [Deploys](#deploys)). For a rollback that cannot wait for a run, the running versions are the `WEB_TAG`, `SERVER_TAG` and `NATPT_TAG` lines of `~/web/.env`, and the newest 20 pushed shas of each package stay in GHCR ([below](#rollback), `ghcr-retention`); find an older one in the list of `deploy` runs on GitHub, on the package page, or with `docker images` on the VPS. Then:

```
ssh deploy@<vps> "cd web && sed -i -e 's/^WEB_TAG=.*/WEB_TAG=<older sha>/' -e 's/^SERVER_TAG=.*/SERVER_TAG=<older sha>/' -e 's/^NATPT_TAG=.*/NATPT_TAG=<natpt sha>/' .env && docker compose up -d"
```

`<natpt sha>` is `git log -1 --format=%H <older sha> -- server/natpt` (the punch-through image's tag is that commit, [Deploys](#deploys)). That tag exists only if a deploy after this scheme pushed it: when `docker compose pull` cannot find it (a commit deployed before it), keep the old tag, `NATPT_TAG=<older sha>`, which every earlier deploy pushed; or leave `NATPT_TAG` alone when `server/natpt` did not change in between. The next deploy sets the tags again.

After running a server image from before #1308 on the data (a rollback past it), delete the start passes' marker before the next deploy: `docker compose exec -T server rm -f /data/passes.stamp` (the server must be up; or `docker compose run --rm --no-deps --entrypoint rm server /data/passes.stamp`). That image runs its own passes and never writes the marker, so it would still name the build that ran before the rollback, and the same build rolled out again would skip passes it needs ([server.md](server.md#the-start-passes)). A rollback between two images from after #1308 needs nothing: their builds differ, so each runs the passes.

Only the newest 20 deploy images of each package stay in GHCR (`ghcr-retention`, weekly, plus `latest` and `buildcache`): a rollback past that is rebuilt by tagging the old commit as above.

A deploy that changes the database schema migrates it at the server's first start, and the older server refuses a newer schema: before such a deploy, take the pre-deploy copy ([Backups](#backups)), since rolling back then means restoring that copy. The first start of the server that brings the ownership limits (schema 38) also removes, from the inventories, the copies of an item over its limit and records them (the pass at start, once, [server.md](server.md#the-pass-at-start)): neither the server nor the deploy script takes a backup, so the pre-deploy copy is a manual step of the operator, and that copy is the one to restore from.

**A failed roll-out after a schema change.** The deploy never puts the previous images back on a database the new server migrated (its `::error::` says "NOT in place"): the new tags stay in `.env`. On the VPS, in `~/web`, find why the new server does not start, start it again once that is fixed, and reload Caddy:

```
docker compose ps && docker compose logs --tail 100 server
docker compose up -d && docker compose exec -T caddy caddy reload --config /etc/caddy/Caddyfile
```

Going back to the previous images instead means putting the previous tags back in `.env` first (the `sed` command of [Rollback](#rollback) without its `&& docker compose up -d`), then restoring the pre-deploy copy ([Backups](#backups), "The copy before a deploy"), whose last step starts the stack on those tags; never the previous tags alone, which leave the old server restarting in a loop.

## The community server

**Routing** (`deploy/Caddyfile`, one domain `<domain>`, in this order):

| Request | Goes to |
|---|---|
| carries the header `X-Game-Host` (every request of a player's local forwarder, for every game host name, the signup host included) | `server:8080`, header kept |
| path `/auth/*`, `/account/*`, `/discord/*`, `/hooks/github`, `/hunters`, `/hunters/*`, `/catalog/*`, `/photos/*`, `/stats/*`, `/news`, `/news/*` or `/maintenance` (the `@server_paths` matcher, the one place to change the server's website-facing paths): sign-in, the two addresses of [Discord Linked Roles](#discord-linked-roles), the repository's `issues` webhook of the [bug bounty](server.md#bug-bounty) (`/hooks/github`, signed), the player's own data (cookie and `X-Requested-With` or a same-origin `Origin` on every write), the public profiles and board, the store's catalogue, the gallery's pictures, the online counts, the news feed and its pictures, the announced downtime. The website's server reaches them over `SERVER_URL`, the launcher and the backup tool on the public domain | `server:8080`, `X-Game-Host` removed |
| path `/leaderboards/*` whose `Accept` does not name `text/html` (the `@server_boards` matcher): the minigame boards and the species boards by season, which the launcher reads. A browser's page load of the same path (`/leaderboards/lanebandit` is also a page of the website) carries `Accept: text/html` and stays the website's, as does `/leaderboards` itself | `server:8080`, `X-Game-Host` removed |
| anything else | `web:8080`, `X-Game-Host` removed |

The game's direct host `play.<domain>` is a second site ([The game's direct host](#the-games-direct-host)): every request goes to `server:8080` with its own `Host`, `X-Game-Host` removed, and without `encode` (Cloudflare already compresses a reply for a client that asks; a compressed reply comes without `Content-Length`, and the game reads a reply to its end without needing it).

The server believes `X-Game-Host` only from `trusted_proxies`, so a client cannot choose a game host except through Caddy, and only Caddy's and the website's addresses are listed (the website sends no such header). The server builds its sign-in links as `https://` plus the request's `Host`, which Caddy passes on unchanged, and the website forwards the browser's `Host` in its server-side calls (`SERVER_URL=http://server:8080`, set in compose).

**What the operator puts on the VPS**, in `SERVER_DIR` (default `~/server/`, in `.env`; mounted read-only at `/srv`), never committed:

```
settings.json     from server/Server/settings.example.json, with the real values (below)
install/          the operator's own copy of the game's install folder
recordings/       the old HAR recordings: no longer read; the source of the one-off conversion below, then deleted
mirror/           the saved static pages (server.md)
variants.json     optional
images/           the slot pictures (images.md), mounted read-only in `web`; the game's avatars `avatar-<id>.png` too (server.md#avatars), and the stock copies `avatars/256/<id>.png`
avatar-uploads/   optional: the saved thumbnails of the players' uploaded avatars, `242/<uid>.jpg` (server.md, `avatar_uploads_dir`); `/srv` already holds it, no mount to add
```

`images/` may be empty: every picture is then its labelled box, and the game's avatars are a miss (a broken picture in the game). The game's avatars are the files `avatar-<id>.png` of the avatar list (the same ones the website draws): the server reads them from `images/` (and, for an id with no such file, the stock copy `images/avatars/256/<id>.png`; the `images_dir` setting, default `images`, next to `settings.json`) at each request, with no restart; `web` reads the folder at start, so restart it after a change. Create it as `deploy` before the first deploy that mounts it, else compose creates it as root and the copy below fails. The pictures are copied from the operator's PC:

```
ssh deploy@<vps> "mkdir -p '<server dir>/images' && find '<server dir>/images' -mindepth 1 -maxdepth 1 -type f -delete"
tar -C <pictures folder> -cf - . | ssh deploy@<vps> "tar -C '<server dir>/images' -xf -"
ssh deploy@<vps> "cd ~/web && docker compose restart web"
```

`settings.json` for this stack, relative paths being relative to the file:

- `web_host`: the website's public domain, `<domain>` (`SITE_DOMAIN`). The server and the website share it: the website forwards the browser's `Host`, and the server's cookies and Steam return links are made for it.
- the other host keys: `game_web_host` (required) and the rest, the game's real host names; a key left out is a placeholder ([server.md](server.md#run-it)).
- `install_dir`: `install`; `data_dir`: `/data` (the volume, which also holds the [data files](#data-files-of-the-community-server)); `mirror_dir`, `images_dir`, `variants_file` as in the folder above. A `recordings_dir` left in the file is ignored by the current server; keep it, and the `recordings/` folder, until no rollback to an older image is wanted ([Rollback](#rollback)).
- `listeners`: `[{ "address": "0.0.0.0", "port": 8080 }]`: plain HTTP, no `cert`, no `admin` (the admin API is for a person at the machine and is never behind the proxy).
  The admin commands that matter on the VPS are therefore command-line ones, run in the running container, e.g. `cd ~/web && docker compose exec -T server dotnet server.dll admin rescore --account <id> --kill <kill id>` (a dry run; `--apply` writes: take a [backup](#backups) first; [server.md](server.md#admin-api)).
  <a id="admin-commands-on-the-vps"></a>**Which admin commands are safe on the running server** (#1199): an admin command opens the database with the schema step only and none of the start's writing passes, and a dry run reads in a deferred transaction, so none of these holds the write lock a player's request waits for ([server.md](server.md#admin-commands-lock)).
  - Safe in the running container (`docker compose exec -T server dotnet server.dll admin ...`): every dry run (without `--apply`) of `missions-rollback`, `missions-recheck`, `mp-harvests`, `event-prizes`, `mission-rewards`, `backfill-lodges`, `ammo-fit`, `restore-repair`, `backfill-bundle-shares`, `weapon-skills`, `mark-restored`, `rescore`, `ethics`, `body-fix`, `faces`, `backfill-rewards`, `referral pay-qualified`, `referral pay-welcome`, `referral mark-welcome` and `bounty pay` (the dry run is the command without `--apply`); `missions-audit`, `missions-stuck`, `ethics list`, `referral list` and `bounty list` (they only read); the dry runs of `restore-stats`, `restore-skills`, `renumber-lodge` and `shot-names` (they open the existing database read-only: no write lock, nothing created or migrated); `admin mission-weapons` and `admin weapon-families`, which work in a scratch folder and never touch the live database; the top-level `coverage` (not an `admin` command), which opens only scratch databases; and the writes of one account or one row (`item`, `em`, `gm`, `ban`, `unban`, `message`, `maintenance`, `mark-restored --account <id> --from <guid> --to <guid> --apply`, `rescore --account <id> --apply`, a `news` post), after a [backup](#backups) when they change player data.
  - <a id="backfill-bundle-shares-runbook"></a>`backfill-bundle-shares` (#1729, [server.md](server.md#backfill-bundle-shares); once, after the release that brings the rule), in this order: (1) deploy the server version and wait for its start (it makes `bundle_shares.since`; a dry run before it is refused); (2) dry run in the running container, `docker compose exec -T server dotnet server.dll admin backfill-bundle-shares > dry.txt`: nothing is written, and every payment it leaves has a `skipped` line with its reason; (3) compare its total line with the rehearsal in the release's pull request (`payments`, `copies`, the `em` and `gm` shares and `doubtful` about the same: play since the copy adds a few payments) and check that for every payment the shares add up to at most `paid`; **abort** (do not stop the server; read the lines) when `doubtful` or the shares differ from the rehearsal by more than the play since can explain; **accepted residual risk (maintainer's decision, #1729):** a free grant or reward of the same items that left no wallet row can be the only complete run when the paid copy of an item was used up; the command then ties the free copy (sellable for 40 % of its share) and the paid one stays unsellable. The preview cannot tell these apart, so read every tied payment (account, guids, items) and note each account whose history shows a grant of those items; (4) stop the server, `docker compose stop server`, and take the backup **after** that, into a folder the daily copy never writes: `docker compose exec -T server-backup dotnet server.dll backup /backups/pre-1729 1` (it prints `backup: /backups/pre-1729/state-<yyyymmdd>.db`; keep it until the result is accepted); (5) preview again in a one-off container, `docker compose run --rm --no-deps -T server admin backfill-bundle-shares --exclude <account> ... > plan.txt` (one `--exclude` per account noted in step 3; none if none) and compare `plan.txt` with `dry.txt` line by line (payment, guids, shares; the excluded accounts' lines are the only ones that go): **the final comparison is here, before any write**; a line that appeared, went or changed otherwise is read and explained, else `docker compose start server` and stop; (6) only then, still stopped, the same command with `--apply` added, `> applied.txt`, and check that `applied.txt` equals `plan.txt` apart from the total line's `applied` flag (`diff <(sed 's/"applied":[a-z]*//' plan.txt) <(sed 's/"applied":[a-z]*//' applied.txt)` prints nothing); a payment left as `neighbour` or `window` whose account the operator has read (a player who reported it) is written in the same stop, one payment at a time, the payment's wallet number being the `payment` of its `skipped` line: first `docker compose run --rm --no-deps -T server admin backfill-bundle-shares --account <id> --force-run --payment <wallet id>` (no `--apply`; it judges that payment alone) and read its lines, then the same command with `--apply` appended, `>> applied.txt`; then `docker compose start server`; (7) after the start, the second dry run, **with the same `--exclude` flags (every one of step 5) and without `--force-run`**, must list no payment (`payments` 0, `done` counting the ones written; an excluded account's payments are not counted) and the log hold no exception; (8) comment the aggregates (accounts, payments, copies, shares) on #1729, then **delete `dry.txt`, `plan.txt` and `applied.txt`** (they list player accounts) and the copies of the rehearsal. **To undo `--apply`**: `docker compose stop server`, then restore `/backups/pre-1729/state-<yyyymmdd>.db` ("Restore for real" below; the file has the same schema as the running server), which also loses what was played since the backup: so undo only at once, before players are back. **Undo after the restart** without losing play: stop the server, then delete exactly the rows `applied.txt` lists (a copy sold since has no row to delete, and a guid a later purchase took again keeps its own row: each `DELETE` names the item, currency, share and the payment's time), the server stopped and `applied.txt` on the host:

```
python3 - <<'PY' | docker run --rm -i --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3,sys; c = sqlite3.connect('/data/state.db'); c.executescript(sys.stdin.read()); c.commit(); print('undone')"
import json
for line in open('applied.txt'):
    r = json.loads(line)
    if isinstance(r.get('copies'), list):
        for c in r['copies']:  # the row as the back-fill wrote it (it has the payment's time): a guid sold and taken again by a later purchase has other values
            print(f"DELETE FROM purchases WHERE account_id = {r['account']} AND guid = {c['guid']} AND item_id = {c['item']} AND currency = '{r['currency']}' AND paid = {c['share']} AND ts = {r['ts']} AND restored = 0;")
        print(f"DELETE FROM bundle_share_payments WHERE account_id = {r['account']} AND payment = {r['payment']};")
PY
```

  - `shot-names` (#1564, [server.md](server.md#local-trophy-shots)) is also safe with `--apply` on the running server: each row is one statement that holds only while the row is as listed (a row that a player's request or the review command changed meanwhile is a `skipped` line and exit 1: run it again). Order: deploy the version, then check the start log says `species names: 19 locale scripts, …` (a lower number or `no folder` means a wrong `mirror_dir`; the command also prints what it loaded on stderr and warns when it loaded no species or no reserve); take a [backup](#backups); run the dry run, save its output and compare it with the counts of the rehearsal in the release's pull request (small differences from play since are expected); `--apply`, keeping its output as the record for a manual undo (a line holds the old and the new value of each changed field; an added species has no old value); then a dry run again, which must list 0.
  - With the server stopped, after a [backup](#backups) (one-time steps that rewrite many accounts, each documented in server.md): `missions-rollback --apply`, `mp-harvests --apply`, `ethics --apply`, `ammo-fit --apply`, `backfill-bundle-shares --apply`, `restore-repair --apply` (its dry run only after `serve` of the version that brings it has started: it repairs the restores made before that first start, [server.md](server.md#restore-repair)), `event-prizes --apply`, `mission-rewards --apply`, `body-fix --apply`, `faces --apply`, `backfill-rewards --apply`, `weapon-skills --apply`, `restore-stats --apply`, `restore-skills --apply` (after `restore-stats`) and `renumber-lodge --apply` (once, with nobody in a lodge).
  - The start of `serve` itself is covered only in part: before it listens it backfills the lodges account by account (0.4 s on the 2026-12-03 backup); the hunterscore recount and the missions check run after it listens, each account in short transactions ([server.md](server.md#the-start-passes)).
  - Never on the live database: `admin boards-check` takes a copy of `state.db` as its argument and migrates and writes that file ([server.md](server.md#leaderboards-and-seasons)); run it on a copy, outside `/data`.
  Not every `--apply` runs in the live container: `admin missions-rollback --apply` ([server.md](server.md#missions)) and `admin mp-harvests --apply` ([server.md](server.md#multiplayer)) must run with the server stopped, after a [backup](#backups): `cd ~/web && docker compose stop server && docker compose run --rm --no-deps server admin missions-rollback --apply; docker compose start server` (the image's entry point is `dotnet server.dll`, so `run` takes the command after it; the server is started again even if the rollback fails). Its dry run, `docker compose exec -T server dotnet server.dll admin missions-rollback`, writes nothing and is fine on the live server. The same for `admin mp-harvests`: first its dry run, `docker compose exec -T server dotnet server.dll admin mp-harvests` (it lists each harvest that would move and each mission objective it would reopen; read it), then, after a backup, `cd ~/web && docker compose stop server && docker compose run --rm --no-deps server admin mp-harvests --apply; docker compose start server`.
- `trusted_proxies`: `["172.30.10.2", "172.30.10.3"]`, Caddy's address and the website's (it passes its visitor's address on, [Cloudflare](#cloudflare)); `host_header`: `X-Game-Host`.
- `game_direct_host`: `play.<domain>`, once its DNS record is in place; `game_direct`: `false` until the checks of [The game's direct host](#the-games-direct-host) pass.
- `natpt_clients_file`: optional, `/natpt/clients`: the punch-through server's list of connected clients, so that a host whose game reaches the server over IPv6 is joinable, and a host that never registered with the punch-through server (its network id is not in a current list that has clients) is not (`punch`) ([Punch-through server](#punch-through-server), [server.md](server.md#multiplayer)); the server reads it again whenever the file changes (the setting itself at start).
- `geoip_file`: optional, `geoip.mmdb`: the offline city-level IP database behind the multiplayer list's distance dots ([server.md](server.md#how-far-a-host-is)). The operator's step, each month: download the free **IP to City Lite** file in MMDB format from DB-IP (`https://download.db-ip.com/free/dbip-city-lite-<yyyy>-<mm>.mmdb.gz`, page `https://db-ip.com/db/download/ip-to-city-lite`; about 60 MB packed, 120 MB unpacked; CC BY 4.0, whose credit the Servers page shows), unpack it, copy it into `SERVER_DIR` (`~/server/`, which the server already reads at `/srv`) under a new name and `mv` it over `geoip.mmdb`, then `cd ~/web && docker compose restart server` (or wait for the next deploy: the server reads the file at its start, the old one keeps working until then; replace the file with `mv`, never by writing into it while the server runs). Check that the server picked it up: `cd ~/web && docker compose logs server | grep "distance dots"` prints `distance dots: from geoip.mmdb (built <date>)` when the file is in use (the date is the file's own build date: after the monthly update it is the new month's), or `distance dots: off (<reason>)` when it is not (no `geoip_file`, a missing or wrong file); a file that turns out damaged later prints the same `off` line once and the dots go off until the next restart. The file is not in the repository and the deploy does not fetch it. Without the setting or the file every game simply has no dot; nothing else depends on it.
- `mission_texts_dir`: optional, default `<data_dir>/mission-texts`, so `/data/mission-texts` on the volume: the missions' texts per language ([server.md](server.md#mission-texts)), game text that is not in the repository. The operator's step, whenever the texts change: `tar -C <folder> -cf - . | ssh deploy@<vps> "cd ~/web && docker compose exec -T server sh -c 'mkdir -p /data/mission-texts && tar -C /data/mission-texts -xf -'"`, then `docker compose restart server` (the server reads the folder at its start). Without the folder the missions stay English. Only the `<lang>.original.json` and `<lang>.mt.json` files are read; `en.json`, `todo/` and `names/` are for the tool and can stay on the operator's PC.
- `item_texts_dir`: optional, default `<data_dir>/item-texts`, so `/data/item-texts` on the volume: the items' and bundles' names, variants and descriptions per language ([server.md](server.md#item-texts)), game text that is not in the repository. Uploaded and read like the mission texts (the same `tar` command with `/data/item-texts`, then `docker compose restart server`); without the folder the items stay English. Only the `<lang>.original.json` and `<lang>.mt.json` files are read.
- `page_texts_dir`: optional, default `<data_dir>/page-texts`, so `/data/page-texts` on the volume: the in-game pages' words where the original left English ([server.md](server.md#page-texts)), game text that is not in the repository. The operator's step, whenever the texts change: `tar -C <folder> -cf - . | ssh deploy@<vps> "cd ~/web && docker compose exec -T server sh -c 'mkdir -p /data/page-texts && tar -C /data/page-texts -xf -'"`, then `docker compose restart server` (the server reads the folder at its start). Without the folder the pages keep the original's words. Only `en.json` and the `<lang>.mt.json` files are read; `<lang>.original.json`, `todo/` and `names/` are for the tool and can stay on the operator's PC.
- `discord_client_id`, `discord_client_secret`: optional, both or neither, the Discord application's id and client secret ([Discord Linked Roles](#discord-linked-roles)). The secret belongs in this file on the VPS and nowhere else: never in the repository, a workflow, an issue or `.env`.
- `discord_role_bot_token`, `discord_guild_id`, `discord_role_verified`, `discord_role_veteran`, `discord_veteran_at`: optional, the role bot that gives the Discord roles ([Discord Linked Roles](#discord-linked-roles)); off unless the first four are set. The token belongs in this file on the VPS and nowhere else, like the client secret.
- `donate_min_hours` (default 12, `0` hides the page for everyone), `donate_btc`, `donate_eth`, `donate_sol`, `donate_ltc` (the operator's addresses) and `donate_kofi` (an `https` link): optional, the website's and the launcher's Donate page ([server.md](server.md#donate)); a way left out is not shown, and the page needs at least one. The addresses are public: they appear on the page.
- `daily_links`: optional, a list of at most 10 `{key, url, label, reward}`: the operator's own links on the Rewards page, each opened once a day for a reward ([server.md](server.md#daily-links)); absent or `[]` hides the section and pays nothing. The addresses are public: they appear on the page.
- `cloudflare_api_token`, `cloudflare_zone_id`: optional, both or neither, the Cloudflare API token (scope Zone: Firewall Services Edit) and the zone's id, for the Cloudflare mirror of the IP bans ([Cloudflare IP Access rules](#cloudflare-ip-access-rules)). The token belongs in this file on the VPS and nowhere else.
- `steam_web_api_key`, `steam_app_id`: optional, both or neither, a Steam Web API key (the operator's own, from steamcommunity.com/dev/apikey) and the game's Steam app id (digits). With them `GET /auth/me` says whether the signed-in player's Steam account owns the game ([server.md](server.md#steam-licence)) and the launcher's "Install with Steam" button shows it; without them it says `unknown`. The key belongs in this file on the VPS and nowhere else, like the client secret.

`docker compose restart server` (or `up -d` when the image changes too) after any change of `settings.json` (the server reads it at start; `up -d` alone leaves a running container as it is when only the file changed), except `harvest_gm_bonus`, `mission_reward_bonus`, `game_direct`, `game_direct_min_launcher`, `game_compression`, `rename_cooldown_days`, `store_sales`, `referral`, `bug_bounty`, `daily_links` and the `donate_` settings: the server reads those again within seconds of every change of the file, so a bonus or a store sale is scheduled, the referral rules changed, direct mode turned on or off, its minimum launcher raised, the game's decompression patch turned off, the days between a player's renames changed, or a donation address or the threshold changed, by editing the file, with no restart ([server.md](server.md#harvest-gm-bonus), [server.md](server.md#store-sales), [server.md](server.md#referrals), [The game's direct host](#the-games-direct-host), [server.md](server.md#donate)). A wrong donate value is logged and the old set stays, so look at the log (`donate: ...`) and at `/donate` after an edit. The server image is public like the website's and contains no game files.

### Data files of the community server

The server reads four files from `data_dir` (`/data`, the volume), never committed: `catalogue.json`, `avatars.json` and `challenges.json`, each the JSON of one reply the game gets, and `mission_rules.json` ([server.md](server.md#data-files)). It logs at start where each came from, and warns for one that is missing. They replaced the HAR recordings the server used to read from `~/server/recordings/` (#1494). **The operator converts the live files once, before the first server tag that no longer reads recordings** (the old server ignores the new files, and the new one ignores the recordings, so the two can sit side by side):

```
cd ~/server && mkdir -p data-files
# each HAR holds one reply: the reply's JSON is the text of its response (the newest one with status 200 of that endpoint)
for f in "catalogue Application/application" "avatars Avatar/getAvatars" "challenges Challenge/get_challenges"; do
  set -- $f
  jq -j --arg p "/v1/$2" '[.log.entries[] | select((.request.url | split("?")[0] | endswith($p)) and .response.status == 200)] | last | .response.content.text' recordings/$1.* > data-files/$1.json
done
cp recordings/mission_rules.json data-files/
docker run --rm -v web_serverdata:/data -v ~/server/data-files:/in:ro alpine sh -c 'cp /in/*.json /data/'
```

The file has the same bytes as the recorded text, so the game gets the same replies; check the first start's log for `catalogue.json: read from data_dir (<n> bytes)` and its two siblings, and that `missions: <n> objective rules from mission_rules.json` is still there. `-j` writes no trailing newline; a HAR whose `content` has `"encoding": "base64"` is not this case (the three live files are plain text). Keep `~/server/data-files/` (the volume is not in the `backup` and `rollout.sh` leaves it alone) and keep `recordings/` too: only an image from before #1494 reads it, and a rollback to one needs it ([Rollback](#rollback)). Delete it when no such rollback is wanted. A later change of a file is the same `cp` into `/data` and `cd ~/web && docker compose restart server`; edit `mission_rules.json` in `~/server/data-files/` and copy it the same way (a copy left in `recordings/` is no longer read).

## The game's direct host

The launcher can start the game pointed at `play.<domain>` instead of using the player kit (hosts file block, local certificate, forwarder): [server.md](server.md#the-game-without-the-player-kit) says what the server does with such requests. The `Caddyfile` site `play.{$SITE_DOMAIN}` serves it on HTTPS with the origin certificate and sends every request to the server, `X-Game-Host` removed (Caddy is a trusted proxy: a visitor must not name another host), with no `encode`. Nothing changes for the website's site or for the kit: the current launcher starts the game only through `play.<domain>`, but launchers older than it still use the kit, whose forwarder's requests carry `X-Game-Host`.

**Operator steps, in this order:**

1. **DNS and certificate.** In Cloudflare, a proxied `A` record `play` pointing at the VPS, and an origin certificate that covers `play.<domain>` (a `*.<domain>` one, [Cloudflare](#cloudflare); a certificate for `<domain>` alone must be made again and copied to `certs/`). Caddy serves its certificate for `play.` whether or not it covers the name, and the deploy's health check (`curl -k` on the VPS) cannot tell; Cloudflare's Full (strict) mode refuses a name the certificate does not cover. Check from any PC: `curl -sI https://play.<domain>/client` answers the server (404 until step 4), not Cloudflare's 526.
2. **`game_direct_host`, checked before any restart.** A wrong value stops the server's start, for every player, kit users included, so the edited file is read first by the running server's own image, which leaves the server as it is. This needs the release that has `check-hosts` already rolled out (the running image is the one that reads the file). Write the new file beside the old one in `SERVER_DIR` (`~/server`, mounted read-only at `/srv` in the container, so the container sees it at once), with `"game_direct_host": "play.<domain>"` added (leave `game_direct` out or `false`):
   `cp ~/server/settings.json ~/server/settings.new.json`, edit `~/server/settings.new.json`, then
   `cd ~/web && docker compose exec -T server dotnet server.dll --settings /srv/settings.new.json check-hosts`.
   The server reads the settings first and stops at once on a wrong value, saying which rule it breaks (`game_direct_host: must not contain ...`); fix the file and run it again. The check reads the database read-only, so it is safe in the live container.
3. **`check-hosts`.** The run of step 2 prints its report ([server.md](server.md#the-game-without-the-player-kit)). It must exit 0: decide every source and name it lists (a body the rewrite skips that holds the game's host, a longer name or another name under the domain) and give the ones that are fine to `--allow`; anything else is fixed in the mirror or the data files first.
4. **Restart with the new value.**
   `cp ~/server/settings.json ~/server/settings.old.json && mv ~/server/settings.new.json ~/server/settings.json && cd ~/web && docker compose restart server`.
   `cd ~/web && docker compose ps server` shows it running and `docker compose logs --tail 30 server` has no error; if it does not come up, put the old file back:
   `mv ~/server/settings.old.json ~/server/settings.json && cd ~/web && docker compose restart server`.
   Then from any PC: `curl -s https://play.<domain>/client | grep -c play.<domain>` is more than 0 and `curl -s https://play.<domain>/client | grep -c <game_web_host>` is 0; `curl -sI https://play.<domain>/` answers `302` with `Location: https://<domain>/` and `X-Robots-Tag: noindex, nofollow` (the website's pages are not served there, [server.md](server.md#the-game-without-the-player-kit)); `curl -s https://<domain>/stats/game` has no `direct_host` yet.
5. **`game_direct`.** Set `"game_direct": true` in `~/server/settings.json` (no restart); within 5 s the server logs `game_direct: direct mode on, read from ...` and `GET /stats/game` names `direct_host`: launchers started from then on use the direct host. A log line `... direct mode stays off until a restart` means the server was not restarted with `game_direct_host` (step 4). The console lines of direct requests end with ` via play.<domain>`. To turn it off, set `false`: within 5 s launchers that start are told no `direct_host`. For a launcher without the kit (the release of #654 and later) this is an emergency stop for everyone: every start of theirs fails with `Launch.NoDirect` until it is turned on again, so nobody on those launchers can play; only older launchers, which still have the kit, use it instead. Games already started keep working.
6. **A launcher version that cannot start directly.** When one launcher release mishandles direct starts, raise the minimum instead of turning direct mode off for everyone (which stops every launcher without the kit, step 5): set `"game_direct_min_launcher": "<fixed version>"` (three numbers, such as `0.48.1`) in `~/server/settings.json` (no restart). When direct mode is off, do it in this order: set the minimum first, wait for its log line `game_direct_min_launcher: <version>, read from ...` (within 5 s), and only then set `"game_direct": true`. A minimum the server refuses (`game_direct_min_launcher: not applied, ...`) keeps direct mode off for everyone, even with `game_direct` true in the same file (`game_direct: direct mode ... off while game_direct_min_launcher is refused`), until it is fixed. With the minimum in force, `GET /stats/game` names `direct_host` only to launchers of that version or later; launchers below it are told no direct host: older launchers (with the kit) use the kit at their next start, but a launcher without the kit (the release of #654 and later) then fails every start with `Launch.NoDirect`, so the raised minimum locks that release out of play instead of sending it to the kit; a game one of them already started directly keeps working. Check: `curl -s -A 'HunterResurgence-Launcher/<older version>' https://<domain>/stats/game` has no `direct_host`, `curl -s -A 'HunterResurgence-Launcher/<fixed version>' https://<domain>/stats/game` has it. A local launcher build without a version (`0.0.0-dev`) is told no `direct_host` once a minimum is set. Remove the key to announce to every launcher again.
7. **A rate limit for the crash reports.** Every start of a launcher without the kit sends the game's crash reports to `POST https://play.<domain>/api/<project>/envelope/` ([server.md](server.md#crash-reports)), so anyone can post one there. The crash host's sink was reachable before this too: the `Caddyfile` sends any request with an `X-Game-Host` header to the server, a visitor's as well, so `X-Game-Host: <crash_host>` on `<domain>` reaches it. In Cloudflare, Security, WAF, Rate limiting rules, add one rule (the Free plan allows one, on the path only): expression `(starts_with(http.request.uri.path, "/api/") and ends_with(http.request.uri.path, "/envelope/"))`, counted per IP, 30 requests per 10 seconds, action Block for 10 seconds. With no host in it, it counts the envelope path on both ways in (`play.<domain>`, and `<domain>` with the header), and the server keeps reports from that path only, so every kept report passed the rule (each request is also capped at 1 MiB by the server). Blocked requests never reach the server: see them in Cloudflare, Security, Events (filter on the rule), and raise the limit when players' games show up there (a game sends one request per reported event; several players may share an address).

`GET /stats/game` is sent with `Cache-Control: no-store`, so no cache holds the switch. Cloudflare compresses a reply for a client that asks for compression and then sends it without `Content-Length`; in a direct start the game's own requests ask for gzip and deflate (the launcher's decompression patch, [launcher.md](launcher.md#what-is-real-and-what-is-mock)), and the game reads a reply to its end without needing `Content-Length`. The Caddy site has no `encode`: Cloudflare already compresses for a client that asks, and `encode` would only shrink the leg between the VPS and Cloudflare, which is not the slow one.

**The decompression switch.** When the decompression patch breaks the game for players, set `"game_compression": false` in `~/server/settings.json` (no restart): within 5 s the server logs `game_compression: the launcher's decompression patch off, read from ...`, `GET /stats/game` answers `"compression": false`, and launchers start the game without the patch from their next start. Removing the line (or `true`) turns it on again.

The server marks every HTML reply of the direct host `Cache-Control: ... no-transform`, which makes Cloudflare skip the bot-detection script it would add to the page (the game's browser loaded it on every page); nothing is set in Cloudflare for it, and the check is `curl -sI https://play.<domain>/client | grep -i cache-control` ([server.md](server.md#the-game-without-the-player-kit)).

## Discord Linked Roles

Players link their Discord account to their hunter from the website or the launcher and get 5000 gm$ and 250 em$ once; the server then gives them the Discord server's roles "Verified hunter" and "Veteran" (HunterScore of `discord_veteran_at`, default 20000, or more) with a second bot, and their profile box on Discord shows their handle with the hunterscore under it (`12345 HunterScore`, from the metadata record's name) ([server.md](server.md#discord-linked-roles)). The feature is off until the server's `settings.json` has both `discord_client_id` (the application's id: Developer Portal, General Information, "Application ID") and `discord_client_secret` (OAuth2, "Client Secret"), then `docker compose up -d`; the roles need the role bot's settings too (below). The application is the project's existing Discord (bot) application: its role-connection metadata, one record `key: "hunterscore"` named "HunterScore" of type integer greater than or equal, is registered once with the bot token, outside the repository and the server, which never needs that bot token.

**Steps for the operator** (in any order; players can link once the first two are done and the deploy is out). `<site>` is the website's domain, `SITE_DOMAIN`, the same as the server's `web_host`:

1. Developer Portal, the application, OAuth2: add the redirect `https://<site>/discord/callback`, exactly this address, and copy the client secret into the server's `settings.json` as `discord_client_secret`.
2. Developer Portal, General Information: set **Linked Roles Verification URL** to `https://<site>/discord/link`.

**The roles.** Discord's Linked Roles are managed roles that only the member can claim, and a bot cannot assign them (403 Missing Permissions), so "Verified hunter" and "Veteran" are normal roles that the server gives with a second bot. Its token goes only into the server's `settings.json`; the project application's bot token never goes on the server. Being the only bot whose token the community server holds, the role bot also posts the [bug bounty](server.md#bug-bounty)'s reward messages in the bug forum. Players see it under its name on the Discord server: give it the project's name as its server nickname and its own avatar (on the community server: "Hunter Resurgence" and the project's paw on blue, against the project bot's paw on cream), so its messages read as the project's and the two bots are told apart. The one Linked Role is "Linked" (step 5): Discord shows the profile box only to members who claimed a role that requires the application's connection.

1. Developer Portal: create a second application ("New Application"), give it a bot (Bot: copy its token; turn every Privileged Gateway Intent off, it needs none), and invite it to the Discord server with Manage Roles: OAuth2, URL Generator, scope `bot`, permission Manage Roles, which makes `https://discord.com/oauth2/authorize?client_id=<its application id>&scope=bot&permissions=268435456`. For the [bug bounty](server.md#bug-bounty), give it on #bug-reports only (the channel's permissions): View Channel, Read Message History, Send Messages in Threads and Manage Threads.
2. Discord Server Settings, Roles: drag the new bot's role above "Verified hunter" and "Veteran" (a bot can only give roles below its own; otherwise Discord answers 403 and the server logs it once per sweep).
3. "Verified hunter" and "Veteran" must be normal roles, not Linked Roles: no requirement under Links. Roles that were set up as Linked Roles are made again as normal roles (same names; the new roles have new ids, which are the ones for the next step), and the old ones deleted.
4. In the server's `settings.json`: `discord_role_bot_token` (the bot's token), `discord_guild_id` (the Discord server's id), `discord_role_verified` and `discord_role_veteran` (the roles' ids: Developer Mode on in Discord, then right-click, "Copy Server ID" and "Copy Role ID"), and optionally `discord_veteran_at` (default 20000). Then `cd ~/web && docker compose up -d server`.
5. Discord Server Settings, Roles: create the role "Linked" and, under Links, add the project application as its requirement. This is the role the website's link result page tells players to claim once (server name → Linked Roles → Linked; [website.md](website.md#discord-linked-roles)). Because a role now requires the connection, Discord's Linked Roles page also offers the Verification URL to members who have not linked yet. "Linked" stays out of `settings.json`: the server never gives or takes it.

Linked players get the roles within 10 minutes (the next sweep); a new link gets them at once.

**With the deploy.** The `Caddyfile` sends `/discord/*` to the server (`@server_paths`; a deploy copies it, [Deploys](#deploys)), and the server's first start with this feature raised its schema to 40 (the older server refuses a newer schema: take the [pre-deploy copy](#backups) before the deploy, as for any schema change). Check afterwards that `https://<site>/discord/link` in a browser with no session sends you to the Steam sign-in. The server logs `discord link of account <id>: <why>` for a link that failed, `discord push of account <id>: <why>` for a role data update that failed and `discord roles of account <id>: <why>` for a role given, taken away or refused; a failed push or role is tried again every 10 minutes. A player who removed the application from Discord links again from the website.

**The key file.** The players' Discord tokens are sealed, and the reward ledger's hashes keyed, with the key file `state.db.jwtkey` in the `serverdata` volume, next to the database; the daily backup does not copy it ([Backups](#backups)). Keep it with the volume when the server moves. Without it, linked players link again and the ledger matches nothing, so the reward could be paid a second time.

## Punch-through server

The `natpt` service of `deploy/compose.yml` is the multiplayer feature's punch-through server: a RakNet `NatPunchthroughServer` on **UDP 10000**, published straight on the host (not behind Caddy: it is UDP). Players' game starts register with it, and it introduces a joiner to a host so both can open their routers without a forwarded port. It has no password; its one state is a list of the connected clients (below). `deploy.yml` builds and pushes its image (`<repo>-natpt`) with the others; `ci` builds it too (`docker-natpt`), so a broken RakNet build fails the pull request.

- **Upgrading a stack without it:** add `NATPT_IMAGE=ghcr.io/<owner>/<repo>-natpt` (lower case) and `NATPT_TAG=latest` to `~/web/.env` before the next `server-X.Y.Z` tag, or `docker compose pull` fails and nothing is rolled out. After the first deploy run, make the package `<repo>-natpt` public like the others (step 2 of [First start](#first-start)); every deploy rewrites the tag with the last commit that changed `server/natpt`, so it stays the same, and the container is not recreated, until that folder or `compose.yml` changes. Its base image is a dated tag (`debian:bookworm-<date>-slim`) in the Dockerfile and Dependabot bumps the date (a commit in `server/natpt`, so the next deploy rebuilds): a deploy no longer picks up a newer base by itself.
- **Firewall:** `firewall.sh` and its `DOCKER-USER` rules cover TCP ports 80 and 443 only and leave this port alone. Docker publishes the port before `ufw`'s rules, so `ufw allow 10000/udp` documents the intent but is not what opens it; the provider's firewall (UDP 10000 in), if the VPS has one, has to allow it.
- **The name the game uses:** the server's connect reply gives players `nat_host` of `settings.json`, default `web_host` ([server.md](server.md#run-it)). This stack's `web_host` is behind Cloudflare's proxy, which does not carry UDP, so set `nat_host` here: add a DNS-only (grey cloud) record for the VPS, e.g. `nat.<domain>`, and use it. That record shows the VPS address to anyone who looks it up. The name must resolve; one that does not hangs the game's start.
- **The clients file:** `ptserver` rewrites `/state/clients` (the volume `natptstate`: read-write in `natpt`, read-only at `/natpt` in `server`; temp file, then rename) with one line `guid ip port unix-time` per connected client, empty at its start, rewritten at every connect and disconnect and at least every 60 s (the server treats a file not written for over 3 minutes as empty, so a stopped `natpt` is not trusted; path: its second argument, else the environment variable `NATPT_CLIENTS`). The server reads it when `natpt_clients_file` of `settings.json` is `/natpt/clients`, to give a host that reaches the game server over IPv6 the IPv4 address the punch-through server sees ([server.md](server.md#multiplayer)); unset, an IPv6 host is listed as not joinable; the same list marks a host whose network id is not in it as not joinable (`punch`) while it is current and has clients, so an empty or missing list never does. Only the addresses of players currently connected are in it, and the file is in the volume only (never the repository or a backup). `ptserver`'s own log (`docker compose logs natpt`, the host journal) already shows every client's address and network id (its `id <n> from <ip>|<port> guid <guid>` lines and RakNet's punch-through lines), as it did before the file; the game server's log shows neither. A restart of `natpt` empties it until the games register again (about 30 to 45 s), which they do by themselves; while it is empty no host is marked `punch`, and an IPv6 host stays not joinable; restart it at a quiet hour. An older stack: the `natptstate` volume is created by the next `docker compose up -d`; the image's `/state` folder is owned by `nobody`, which a new volume copies.
- **Check:** `docker compose logs natpt` shows `NatPunchthroughServer on UDP 10000`, and the host's game start shows no 30 s wait. The `docker-natpt` job checks that the image builds, the server starts and it stops within 3 s on SIGTERM.

## Backups

`server-backup` is a second service of the server's own image: once a day (every 24 hours from its start) it runs `server backup /backups 7`, which makes a consistent copy of each database the server uses (`state.db`, the list `DbBackup.Databases`) with SQLite's `VACUUM INTO` (not a file copy, [ADR 0001](adr/0001-sqlite-for-profiles.md)) as `<name>-<yyyymmdd>.db` in the volume `serverbackups`, and keeps the newest 7 of each. It is safe while the server runs, and when the container is stopped meanwhile (every deploy): a copy is written as `<name>-<yyyymmdd>.db.part` and renamed over the day's copy when whole, so a cut-off run leaves the previous copy of the day, at most a `.part` file (and its `-journal`) that the next run removes, of any day (never restore from one). A sidecar instead of a host cron line because it needs nothing on the host (no `sqlite3`, no cron entry, no path to the volume), is deployed and rolled back with the server, and uses the server's `SQLitePCL` build, so the copy is made by the same SQLite that wrote the file; the price is that a daily copy on the same disk is no protection against losing the VPS: copy `serverbackups` off the machine now and then (`docker compose cp server-backup:/backups ./offsite`, then `scp`).

A copy holds what the database held when it was made, among it the hunts' IP addresses, which the server clears after 14 days ([server.md](server.md#network-logs)): so an address stays on disk up to about 21 days in the daily copies, an account's deletion does not reach the copies, and the pre-deploy copies below stay until the operator deletes them (the privacy page, `/your-data`, says so).

Nothing else in `/data` is copied: an operator's safety copy made before a manual step (`state-before-<step>.db`) belongs in `~/` or the backup volume's own folder, not in `/data`: it takes space beside the live data, and opening it there leaves `-shm`/`-wal` files. The claims archive is large and made on the operator's PC, so keep it in a folder below: `/data/archive/archive.db`, with `"archive_db": "/data/archive/archive.db"` in the server's `settings.json` ([server.md](server.md#archive-claims)); the operator's PC keeps the copy that counts.

**The copy before a deploy** (a deploy that changes the schema, [Deploys](#deploys)): the daily backup writes `state-<today>.db` as soon as the new server is healthy, with the database already migrated, so a copy taken into the same folder is replaced within minutes, and the older server refuses a migrated copy. The pre-deploy copy goes to its own folder, `/backups/pre-<sha>` (`<sha>` is the `SERVER_TAG` now running), which the daily backup never writes and the seven kept never count:

```
cd ~/web && docker compose exec -T server-backup dotnet server.dll backup /backups/pre-$(sed -n 's/^SERVER_TAG=//p' .env | tr -d '\r') 1
```

It prints `backup: /backups/pre-<sha>/state-<yyyymmdd>.db`; deploy after that. To go back, put the `<sha>` tags back in `.env` first (the [Rollback](#rollback) command without its `&& docker compose up -d`, so nothing starts yet), then keep what was played on the new version: `docker compose stop server server-backup`, then `docker compose run --rm --no-deps --entrypoint sh server-backup -c 'mkdir -p /backups/post-<new sha> && cp /data/state.db* /backups/post-<new sha>/'` (`<new sha>` is the `SERVER_TAG` before the `sed`; the copy is what a roll-forward starts from, delete it with the pre-deploy folder). Then restore that file ("Restore for real" below, with `/backups/pre-<sha>/state-<yyyymmdd>.db` as the copy): its `docker compose up -d` then starts the old server on the old database. Restoring first would start the new server on the copy, which migrates it again. Delete the folder once the new version has run well for a few days, or at the next schema change, whichever comes first: `docker compose exec -T server-backup rm -r /backups/pre-<sha>`. Take it once, before the deploy: a second run on the same day in the same folder replaces the first.

A backup run takes a lock file (`backup.lock`) in its folder: a second run there at the same moment (a manual one during the daily one) fails with an error instead of racing it, and is run again after the first ends. A run that fails (a full disk) removes its own `.part` file. Only files named `<name>-<8 digits>.db` count for the seven kept: another file in `/backups` is left alone.

**Restore drill**, to run once after the first deploy and then every few months: check that the newest copy opens and holds data, on a scratch volume, with nothing of production touched.

```
cd ~/web && set -a && . ./.env && set +a
docker volume create drill
docker run --rm --user 0 -v drill:/data -v web_serverbackups:/backups:ro -v "$SERVER_DIR:/srv:ro" --entrypoint sh $SERVER_IMAGE:$SERVER_TAG -c 'cp /backups/state-<yyyymmdd>.db /data/state.db && dotnet server.dll backup /tmp/check 1'
docker volume rm drill
```

The last command of the container opens the restored database and copies all of it; it prints `backup: …` when the file is sound and fails when it is not.

**Restore for real** (data lost or corrupt): stop both services that open the files, put the copy in place, remove the old `-wal` and `-shm` files, start again.

```
cd ~/web && docker compose stop server server-backup
docker compose run --rm --no-deps --entrypoint sh server-backup -c 'cp /backups/state-<yyyymmdd>.db /data/state.db && rm -f /data/state.db-wal /data/state.db-shm /data/passes.stamp'
docker compose up -d
```

`passes.stamp` goes too: it says the start passes ran on the database that was there, and the copy has not had them ([server.md](server.md#the-start-passes)). Repeat the `cp` for every other database of `/data` that was lost (`ls /backups` shows the names). The players' progress is what the copy held: the hours since it was made are gone.

## Missions audit

Once a day a cron line of the `deploy` user writes the server's `admin missions-audit` and `admin missions-stuck` ([server.md](server.md#missions)) to files on the VPS: `~/web/reports/missions-audit-<date>.txt` (the mission completions of the last 24 hours that look suspicious, with the count of each flag) and `~/web/reports/missions-stuck-<date>.txt` (the objectives players attempt and nobody completes), the date in UTC, kept 30 days. They are read on demand: when a player says a mission does not complete, grep the newest stuck file for its mission id to see which condition refused the attempts and the values it saw; compare the two newest files to see what is new. The script, `~/web/missions-audit.sh`:

```
#!/bin/sh
# Daily mission reports as files: ~/web/reports/missions-{audit,stuck}-<UTC date>.txt, kept 30 days.
cd ~/web && mkdir -p reports && d=$(date -u +%F) || exit 1
docker compose exec -T server dotnet server.dll admin missions-audit </dev/null > reports/missions-audit-$d.txt 2>&1
docker compose exec -T server dotnet server.dll admin missions-stuck </dev/null > reports/missions-stuck-$d.txt 2>&1
find reports -name 'missions-*.txt' -mtime +30 -delete
```

The crontab line (`crontab -e` as `deploy`):

```
0 6 * * * sh ~/web/missions-audit.sh >> ~/web/missions-audit.log 2>&1
```

`sh ~/web/missions-audit.sh` by hand writes today's files at once (about 9 minutes for both on 2026-12-09). Both reports only read the database, so they run in the live container. The stuck file uses the command's defaults (5 candidates), so it lists every objective worth looking up; the daily Discord post this replaced asked for 50 and was read by nobody.

## Logs

Every service logs to the host journal (`logging: *logging` in `compose.yml`, Docker's `journald` driver), so a deploy that recreates a container keeps its logs; the default `json-file` driver deletes them with the container. Read them on the VPS, as root or a member of `systemd-journal`:

```
journalctl CONTAINER_NAME=web-server-1 --since -2h        # the server; web-web-1, web-caddy-1, web-server-backup-1 likewise
journalctl CONTAINER_NAME=web-server-1 -g 'upload of account'   # every upload outcome (server.md, "Upload a backup zip")
docker compose logs server                                # the current container only
```

The lines hold client addresses and handles, so the journal keeps them at most 30 days and 5 GB in all (the drop-in of [VPS prerequisites](#vps-prerequisites)); `journalctl --disk-usage` shows the size, `journalctl | head -1` the oldest line. An entry takes about 1 KB on disk and the server writes one per request (about 15,000 an hour in November 2026, most of them a crawler on `/hunters`), so 5 GB holds about two weeks; the size cap ends it before the 30 days. The website logs only warnings and errors of the framework's request, routing, static-file and HTTP-client categories (`src/Web/Program.cs`): at Info level they wrote about six lines per request, ten times the server's, and filled 2 GB in 10 hours. Caddy writes no access log.

## Adding another site

- **Another Compose project on the same VPS:** its public service joins the external network `edge` with a unique alias, and it gets a site file in `~/web/sites/`, for example `sites/other.caddy`:

```
<other-domain> {
	tls /certs/<other-domain>.pem /certs/<other-domain>.key
	reverse_proxy other-web:3000
}
```

Its certificate files go in the same `certs/` folder, named per site. Then `docker compose exec caddy caddy reload --config /etc/caddy/Caddyfile`. An empty `sites/` folder is fine.

## Local test

Needs Docker with the Compose plugin; ports 80 and 443 (TCP) and 10000 (UDP) free.

```
docker network create edge
docker compose -f deploy/compose.yml -f deploy/compose.dev.yml up --build -d --wait
```

The override builds the images as `web:dev`, `server:dev` and `natpt:dev` and serves `https://localhost` with Caddy's own local CA, which nothing trusts (`curl -k`, or accept the warning in the browser). The stack starts `server` too, so `SERVER_DIR` (an environment variable or `deploy/.env`, `SITE_DOMAIN=localhost` likewise) must name a folder with a `settings.json` like the one above, a `trusted_proxies` entry of `172.30.10.2` (and `172.30.10.3`, the website's) included; `Caddyfile.dev` routes everything to `web`:

```
curl -ksf https://localhost/feed | grep "Work in progress"
curl -ks -X POST "https://localhost/_blazor/negotiate?negotiateVersion=1"    # WebSockets among the transports
curl -sS https://localhost/ -o /dev/null                                     # fails: certificate not trusted
```

In the browser's network tab a WebSocket to `/_blazor` (status 101) stays open while you move between pages. Stop with `docker compose -f deploy/compose.yml -f deploy/compose.dev.yml down`.

Do not make your browser trust Caddy's local CA: the app's HSTS header would then force `localhost` to https for a year, and `dotnet run` on `http://localhost:5080` would stop loading in that browser.

## Discord threads at release

`.github/workflows/discord-release-threads.yml` tells the Discord posts that the fix or idea has reached players, through Discord's REST API (the bot does not have to be online). It has two triggers, one per side of a change:

- after the `release` workflow succeeds (the launcher's `vX.Y.Z`, published by then): the launcher side. It follows the release run (`workflow_run`) because a release published with the workflow's own `GITHUB_TOKEN` does not fire `release: published`.
- after the `deploy` workflow succeeds (a `server-X.Y.Z` tag, [Deploys](#deploys)): the server side, which is live from then on.

Closing or reopening an issue touches nothing on Discord: a fix is not available to players until it is released or deployed. The Discord server has two forum channels, where each post is a thread: `bug-reports` (tags `Open`, `In progress`, `Resolved`, `Won't fix`) and `ideas` (tags `Idea`, `Planned`, `Done`, `Not planned`).

**Maintainer step:** put the Discord thread link (`https://discord.com/channels/<guild id>/<thread id>`, "Copy link" on the post) in the **pull request's body**, or in the body of the issue the pull request closes (`Closes #<n>`). A body can hold several links. The thread is resolved when every side the pull request changed is out: the launcher release, the server deploy, or both. `Won't fix` and `Not planned` are set by hand in Discord.

The script (`.github/scripts/discord-release-threads.mjs`, Node 20+, no packages) takes the commits from the previous tag of the same kind to the new tag (GitHub's compare; a release starts at the previous stable release, a deploy at the highest lower `server-X.Y.Z` tag whose `deploy` run succeeded, so the pull requests of a tag whose deploy failed are in the next deploy's range), each commit's pull requests merged into the default branch, and the issues each of those closes. It reads the Discord links in the bodies of those pull requests and issues, but only when the pull request or issue was opened by the owner, a member or a collaborator of the repository: anyone can edit their own body, also after a merge, so a link in a stranger's pull request or issue (a Dependabot body quotes third parties' text) cannot make the bot post in other people's threads. A pull request from a stranger can still resolve a thread through the maintainer's issue it closes.

The files a pull request changes say which side it is on:

| Files | Side | Reply |
|---|---|---|
| `server/`, `src/Web/`, `deploy/` | server | "✅ Fixed, it's live now. Nothing to install." |
| `src/Launcher/`, `tools/backup/` | launcher | "✅ Fixed in the launcher (vX.Y.Z). It updates itself the next time you open it." |
| `src/Ui/`, `src/Services/`, `src/Restore/` (shipped in both), or files of both sides | both | each reply, when its side is out |
| anything else (docs, tests, workflows) | none | none: the link is skipped |

`ideas` threads get "✅ Done" in place of "✅ Fixed". A run only touches the threads of a pull request of its own side; the version stays as plain text, and the reply has no link and no preview.

The links are deduplicated. For each one the script checks that the server is the secret's one and that the channel is a thread of a forum named exactly `bug-reports` or `ideas`; any other link (another server, `#announcements`, a normal channel) is logged and skipped. Then, unless the thread already has the tag:

- it posts the reply of its side (above), with embeds suppressed, and mentions nobody, unless the bot's own messages in the thread already hold that reply (a re-run posts nothing twice). Only the thread's newest 100 messages are read: in a longer thread a re-run could post its reply again;
- unless the thread still waits for a side, it sets `Resolved` (`bug-reports`) or `Done` (`ideas`), found by name in the forum's tags, in place of the thread's other status tags of that forum (`In progress`, `Planned`, ...); the thread's other tags stay;
- it archives the thread, not locked: a reply from the reporter unarchives it.

A thread waits for a side while any merged pull request that links it and changes that side is not out on it yet: for the run's own side, merged after the run's tag; for the other side, merged after the newest stable release (launcher) or the highest successfully deployed `server-X.Y.Z` tag (server). So a thread linked from a pull request of both sides, or from a server and a launcher pull request, gets each side's reply when that side is out and is resolved by the run that ships the last one.

A prerelease (`vX.Y.Z-rc.N`) resolves nothing, and the next stable release's range includes its commits. The run fails only on a real API failure (a missing thread, a missing tag, no permission), not on a missing or skipped link. The tag comes from the run and is checked against `vMAJOR.MINOR.PATCH` or `server-MAJOR.MINOR.PATCH`; nothing of a pull request or issue reaches a shell line. The workflow has `contents`, `pull-requests`, `issues` and `actions` (the deploy runs) read permissions, and the bot needs, on both forums, the permissions to view them, read the message history, send messages in posts and manage threads (tags and archiving). Repository secrets:

| Secret | Value |
|---|---|
| `DISCORD_BOT_TOKEN` | the bot's token |
| `DISCORD_GUILD_ID` | the Discord server's id |

Without them (a fork) the run ends with a notice. To run it again for a release or a deploy (or to catch up after the secrets were added), start the workflow by hand (Actions, discord-release-threads, Run workflow) with the `vX.Y.Z` or `server-X.Y.Z` tag, and optionally `from`, the tag of the same kind where the range starts.

## Code signing

The `release` workflow signs the Setup and every exe it ships (the launcher exe, Velopack's Update and the update stub) with one code signing certificate, issued to the maintainer as a person by Certum ("Open Source Code Signing in the Cloud"; Windows shows "Open Source Developer, <the maintainer's name>" as the publisher). Signed releases share the publisher's reputation with Windows SmartScreen and the antivirus engines, where every unsigned file starts from zero; a new certificate still has to earn that reputation, so the first signed releases can show the SmartScreen warning.

**How it works.** The private key never leaves the certificate authority's cloud and is in no file, secret or log. The job installs the authority's desktop client (SimplySign Desktop, pinned by version and SHA-256) and logs in with the account name and a one-time code computed from the enrolment secret (the action `learn-more/certum-signing`, stage `setup`, pinned to a commit); the client then shows the certificate in the runner's store, and each signature is made in the cloud. `src\Launcher\publish.cmd` passes `SIGN_PARAMS` to `.github/scripts/sign-file.ps1`, which vpk runs for each file (`--signTemplate`; vpk 1.2.161 has no signing exclude option) and which signs all of them but DXVK's `dxvk\d3d9.dll` (a signature would change the file the launcher recognises by the SHA-256 of the official release; `check-dxvk.ps1` checks that hash in the package and in the install, in CI and in the release), with SHA-256, the timestamp of `http://time.certum.pl` (a timestamped signature stays valid after the certificate expires) and the authority's intermediate certificate. Before the release is created, `.github/scripts/verify-signatures.ps1` runs `signtool verify /pa` on the Setup, on every exe and dll of the full package and, after a silent install on the runner, on the installed ones, and requires a timestamp on each: one failure and nothing is published. The attested launcher exe is the signed one from the package.

| Where | Name | Value |
|---|---|---|
| Repository variable | `CERTUM_CERTIFICATE_SHA1` | the certificate's SHA-1 thumbprint (40 hex digits; public, printed in the log) |
| Secret of the `signing` environment | `CERTUM_USERNAME` | the SimplySign account name |
| Secret of the `signing` environment | `CERTUM_OTP_URI` | the whole `otpauth://totp/...` text of the QR code shown when the SimplySign account is activated (read it with a QR reader before or while adding it to the phone app) |

Whoever holds the two secrets can sign as the maintainer, so they are environment secrets, not repository secrets: the `signing` environment accepts only `v*` tags, so no pull request, branch or other workflow can read them. It has no required reviewer, so that a release runs unattended: whoever can push a `v*` tag can run a workflow that reads them, which is why write access to the repository stays with the maintainer. Without the variable the release is built unsigned, as before, and its notes say so; with it, a missing secret or a failed login fails the release.

**Limits.** The authority documents only a login by hand; the unattended login relies on its client's `/autologin` switch and may need a new action version when the client changes. One login covers a release. The login can only be tried with the real account, so `ci` proves the rest: it packs with a throwaway certificate made and trusted on its runner and runs the same verification, without the timestamp.

**Renewal.** Renew the certificate in the authority's shop under the same name before it expires, so the publisher stays the same for SmartScreen, then set `CERTUM_CERTIFICATE_SHA1` to the new thumbprint; the secrets stay. Releases signed before stay valid (timestamps).

**Replacing the secrets.** If the enrolment secret may have leaked, have the authority reset the SimplySign account's second factor (a new QR code) and store the new text as `CERTUM_OTP_URI`; ask for the certificate's revocation if something was signed with it that no release explains.

## The pinned Setup

The download page's button links `HunterResurgence-win-Setup.exe` of one release, the **pinned** one, so every player downloads the same file for weeks instead of a new file after every release. Windows SmartScreen builds a file's reputation from its downloads, and each Setup of the latest release got only a few dozen before the next one replaced it ([#1609](https://github.com/yinyin99/hunter-resurgence/issues/1609)). Whether the publisher's reputation from [code signing](#code-signing) is enough alone is not known; the pin is the second step. It is set to `v0.64.1`, the first signed release (2026-12-11).

**The mechanism.** The repository variable `SETUP_RELEASE` (Settings, Secrets and variables, Actions, Variables) holds the release tag, for example `v0.61.0` (a `v`, a digit, then letters, digits, `.`, `_` or `-`; anything else fails the deploy before the rollout). Every deploy writes it into `.env`, compose passes it to `web`, and the page links `<link_source>/releases/download/<tag>/HunterResurgence-win-Setup.exe`. `settings.json` of the website may hold `setup_release` instead; the variable wins. **Unset or empty: the link is `<link_source>/releases/latest/download/HunterResurgence-win-Setup.exe`, as before.** Only the website's button changes: the release files, the Setup and the launcher's update are untouched. The Setup links of README, the guide, launcher.md and the sign-in page point at the Download page, so they follow the pin.

**What a player sees with an old Setup.** The launcher's update never uses the pin: it checks the releases of this repository at every start (`LauncherUpdater`, [launcher.md](launcher.md#install-update-and-the-link)). A player who installed the pinned Setup starts the launcher, and in the background it downloads the newest release (the patch bar shows it as a launcher update; no click). When the download is done a dialog says the launcher has updated, with one **OK** button: it restarts the launcher into the newest version. A player who does not click it gets the newest version anyway, applied automatically at the next start of the launcher. While the game runs nothing is checked or applied, and a failed check or download leaves the installed version without a message. The player never downloads or runs a second Setup.

**Setting it (done: `SETUP_RELEASE` is `v0.64.1`, the first signed release, since 2026-12-11; the server deploy and the checks are left to the maintainer).** After a signed release (its Setup shows "Valid" in `Get-AuthenticodeSignature` and its notes say it is signed):

1. Set `SETUP_RELEASE` to that release's tag.
2. Deploy (push a `server-X.Y.Z` tag, [Deploys](#deploys): the deploy is what writes the line into `.env`).
3. Every other Setup link points at the website's Download page, which follows the pin without another edit (a link to `releases/tag/<tag>` would need one at every move): README's header "Download" (line 5) and "How to play" step 1 (line 25), [guide.md](guide.md) (the intro and step 5), [launcher.md](launcher.md#install-update-and-the-link)'s install line and the "Download it" link of the community server's sign-in page (`server/Server/AuthPages.cs` and its test in `SignInTests.cs`; that one needs a server deploy). A link to a release's notes (the SHA-256, the VirusTotal results) must never say `releases/latest`, which after the next release is another file than the pinned Setup: README's "Is it safe?" sends the player to the releases page and names the tag in the button's address. Only the release badge stays on `releases/latest`. Find them all with `grep -rn "releases/latest" README.md docs server src`.
4. Do the checks below, and at least three weeks after the first signed release the SmartScreen check with Edge on a PC that never ran the Setup ([#1609](https://github.com/yinyin99/hunter-resurgence/issues/1609)).

**Moving it.** Set the variable to a newer tag, deploy and check again when: the certificate is renewed (pin the first release signed with the renewed one, so the Setup carries the current signature); an old Setup can no longer update to the newest release (a release raised the Velopack version or changed the update feed so that the oldest launchers fail the update: the check below shows it). Keep the pin at or above the server's `game_direct_min_launcher` ([server.md](server.md#run-it), [the direct host](#the-games-direct-host) step 6): a new player presses Play before the first-start update is applied, and a launcher below the minimum fails the start with `Launch.NoDirect`. When raising the minimum above the pinned launcher's version, move the pin to a release at or above it and deploy that before editing `game_direct_min_launcher` (the server rereads `settings.json` within 5 s, so the edit takes effect at once, not with a deploy). To move only the pin, tag the commit that already runs with the next server version (only `web` restarts, as its `.env` line changed). A rollback to a commit from before this mechanism drops the pin until the next deploy. Never delete the pinned release or its Setup: the link would be a 404 (the deploy does not check). To go back to the latest release, delete the variable and deploy.

**Check after setting or moving it.**

- `https://<site>/download` has a button whose address contains `/releases/download/<tag>/`, and the file downloads (`gh release view <tag>` lists the Setup).
- The download's SHA-256 is the one in the release notes, and `Get-AuthenticodeSignature` says "Valid" for it.
- A clean-profile install: a Windows Sandbox, a virtual machine or a spare Windows user, never the profile of a real install (the Setup replaces it). Install the pinned Setup, start the launcher, wait for the "launcher updated" dialog, click **OK** and check that it restarts as the newest version (the launcher's log says "The launcher restarts to install version <version>"); a second run that does not click **OK** shows the newest version after the next start. SmartScreen's own verdict is read here too, from the first Run.

## VirusTotal scan

`.github/workflows/virustotal.yml` runs after the `release` workflow succeeds (the release is published by then; like [Discord threads at release](#discord-threads-at-release) it follows the release run, because a release published with the workflow's own `GITHUB_TOKEN` does not fire `release: published`). It is a workflow of its own, so the publish never waits for or fails on VirusTotal. It downloads `HunterResurgence-win-Setup.exe` from the release and, from the release's full update package (`*-full.nupkg`), takes out of `lib/app/` the update stub `<app title>_ExecutionStub.exe` (named after the app's title, so `Hunter Resurgence_ExecutionStub.exe`, with a space) and the launcher exe, the `<mainExe>` of the package's `.nuspec` (`resurgence-launcher.exe`); no name or version is fixed in the workflow. That makes three files, the first as the player downloads it, the last two as an installed launcher runs them and as its updates replace them. It then runs `.github/scripts/virustotal-notes.mjs` (Node 20+, no packages), which:

- uploads each file to the VirusTotal API v3 (`POST /files`; a file over 32 MB, such as the Setup, goes to the address from `GET /files/upload_url` instead);
- polls `GET /analyses/<id>` every 30 seconds, up to 15 minutes;
- appends a `## VirusTotal` section to the release notes (`gh release edit --notes-file`, after reading the current notes): per file (by its file name, the Setup first, then the stub and the launcher exe), "VirusTotal: m/n" (m engines flagged it, n gave a verdict) with the flagging engines grouped by the name of their result, e.g. "3/68 (Avast, AVG: FileRepMalware; Trapmine: ML)", and the report link `https://www.virustotal.com/gui/file/<sha256>` (the SHA-256 is part of the link; the release notes' own SHA-256 lines cover the Setup). When any engine flagged a file, one sentence says that a new file, even a signed one, is often flagged by reputation-based engines until it is widely downloaded and that the SHA-256 above matches what the release built.

The free public API allows 4 requests a minute and 500 a day: the script waits 15 seconds between requests, and a release needs a few dozen at most. A package that cannot be downloaded, a stub or launcher exe that is missing from it (or a nuspec without `<mainExe>`: the launcher exe is skipped) or cannot be extracted (each leaves a notice and the step still succeeds, so the Setup is scanned anyway), a file that cannot be uploaded, or a scan with no result after 15 minutes (an API error, a rate limit that persists) leaves a notice for that file and the other results are kept; with no result at all the notes are left as they are. The notes of a release with a partial section are not scanned again by a re-run (the `## VirusTotal` section is there): remove the section from the notes first to scan again. The job never touches the published files; a release whose notes already have a `## VirusTotal` section is left alone before anything is uploaded, so running it again is safe. The workflow has `contents: write` for the notes. Repository secret:

| Secret | Value |
|---|---|
| `VIRUSTOTAL_API_KEY` | a VirusTotal API key (the free account's is enough) |

Without it (a fork) the run ends with a notice. To scan a release that is already published (or to catch up after the secret was added), start the workflow by hand (Actions, virustotal, Run workflow) with the tag. The script's parsing of an analysis is tested by `.github/scripts/virustotal-notes.test.mjs` (the `scripts` job of `ci`).

**False positives.** A flag by one or two reputation or machine-learning engines on a new file (signed or not) is usually a false positive. The maintainer reports it to each flagging vendor by hand (the vendors' general submission pages, no account needed unless the page asks for one; name the file, its SHA-256 and the release link, and say that the source is public):

| Vendor | Where |
|---|---|
| Avast, AVG | https://www.avast.com/false-positive-file-form.php |
| Microsoft Defender | https://www.microsoft.com/en-us/wdsi/filesubmission |
| Kaspersky | https://opentip.kaspersky.com/ |
| Bitdefender | https://www.bitdefender.com/consumer/support/answer/29358/ |
| ESET | https://support.eset.com/en/kb141-submit-a-virus-website-or-potential-false-positive-sample-to-the-eset-lab |
| Sophos | https://support.sophos.com/support/s/filesubmission |
| Malwarebytes | https://forums.malwarebytes.com/forum/122-file-detections/ |
| Symantec, Norton | https://symsubmit.symantec.com/ |

For any other vendor, search for its "false positive" or "submit a sample" page.

## Known limits

What the live site (the website with `SERVER_URL`) does not do yet, and why. [website.md](website.md#sign-in) lists what is the server's; the banner (`Wip.Banner`) says that some features of the original are still missing.

- **Profiles** are the server's for every player of the server: the header (handle, membership, hunterscore, rank, avatar) and the website's eight tabs (ranks, achievements, skills, statistics, gallery, trophies, dogs, friends), each read from `GET /hunters/<handle>/<area>`; every tab has a source, so none is hidden for lack of one; the friends tab is shown on the player's own profile only. What the tabs leave out: the statistics tab has no "last hunt" pill (the first row of its history is that hunt), and its collectables table is filled; a hunt page lists the pickups (a hunt made here only), the achievements and the shed antlers of that hunt; the score sheet of a hunt restored from a backup opens only when the zip held its page. A handle the server does not know is "Page not found".
- **Friends** are the server's: the status bar's list and the request buttons work for a signed-in player. The server keeps no time for a request, so the requests come by handle, not oldest first; the lists have no "Send message" button, as messages cannot be sent.
- **Messages** are the player's own, read only: the server's notices and the conversations a backup restored ([server.md](server.md#messages)).
- **Missions** are the player's own ([server.md](server.md#missions)), the daily ones included. A broken daily streak is resumed with a Resume Streak card ([server.md](server.md#resume-streak)); a restored active streak starts again at day 1 (a backup holds no length), a restored broken one keeps the backup's `streak_larger`, at most 3650.
- **Hidden for a signed-in player** (no source on the server): the minigame boards show no "your rank" (the hunterscore board does).
- **Not offered** (the address goes to the feed, the hunterscore board or `/help`):
  - the competitions and the community league, and the antler boards: the server has no competitions or antler measurements ([#222](https://github.com/yinyin99/hunter-resurgence/issues/222)); the season boards (species score and range, hall of fame) are the server's ([server.md](server.md#leaderboards-and-seasons));
  - help's guides, video tutorials and community sites tabs: their content is the mock's; help keeps its support tab and its daily missions tab ([#225](https://github.com/yinyin99/hunter-resurgence/issues/225));
  - bank, invite friends, welcome and new message: the website reads no such data from the server yet, and the bank would take real money. The settings page has its avatar tab only. The wallet shows the player's own history only (restored and made on the server), without a bank tab.
- **The store** is the catalogue of the server's `catalogue.json`, frozen on the day it was made: a new price or item means a new file. A sale shows only while the operator's `store_sales` setting holds one ([server.md](server.md#store-sales); the sales the original recorded are no longer read). Without the file, the server falls back to the install's items, with no categories or bundles ([server.md](server.md#the-store-catalogue)).
  - The pictures are the operator's files in `SERVER_DIR/images`, one per slot ([images.md](images.md)); a slot without a file is a labelled box.
  - The price a page shows can be up to 5 minutes old (the website's copy); the server charges today's.
- **The news** is the server's ([server.md](server.md#news)): the mock website shows the project's three first posts in English; the live site shows what `admin news` published, the first three posts included (the server's migration inserts them with their translations). The three first posts keep the slide pictures they had (`competition-hero-170039`, `competition-hero-170031`, `competition-hero-170026`); a post without a picture shows `news-default`.
- **The Lane Bandit and Bust Through boards** list each account's best: the higher of the score restored from a backup and the best the server's hunts reported (heartbeat event 17). Each page view reads every account.
- **A red `ci` on `main` blocks a deploy tag of that commit** (the deploy needs the green `ci` of the tagged commit's push). A flaky test there holds the deploy back until `ci` is run again or the test is fixed.
- **Merged is not live**: what is on `main` reaches players only with the next `server-X.Y.Z` tag ([Deploys](#deploys)).
