# Deploy the website and the community server

## What this is

The [website](website.md) (`src/Web/`) and the community server ([server.md](server.md), `server/Server/`) in containers on one Ubuntu 24.04 VPS, behind Caddy and Cloudflare. Without `SERVER_URL` the website is the **mock** website: its pages show fixed, fictional data. With it (as in `compose.yml`) the sign-in, the store and buying, the profiles, the hunterscore and minigame boards, the wallet, the missions, the friends, the messages and the restore page are the community server's, the news are the server's own posts ([server.md](server.md#news)), and the pages without a source are hidden ([website.md](website.md#state), [Known limits](#known-limits)). A banner at the bottom of every page (`Wip.Banner` in `src/Ui/Strings*.resx`) says that some features of the original are still missing; remove it when that is no longer so.

| File | Purpose |
|---|---|
| `src/Web/Dockerfile` | the image (build context: the repository root). It listens on port 8080 as a non-root user. Its SDK tag is the version of `global.json` and its `aspnet` tag the runtime that SDK ships: a new SDK means `global.json`, both tags and every `packages.lock.json` (`dotnet restore hunter-resurgence.slnx --force-evaluate` with that SDK) in one change, or the locked restore fails with NU1004 |
| `deploy/compose.yml` | production stack: `caddy` (ports 80 and 443) in front of `web` and `server`, plus `server-backup` ([Backups](#backups)), `server-warm` ([The database in memory](#the-database-in-memory)) and `natpt` (UDP 10000 straight on the host, [Punch-through server](#punch-through-server)). `web` and `server` are on `internal` only, `server-backup` is alone on its own plain network `egress` (an outbound bridge with no destination allowlist: the backup bucket and the alert webhook, apart from the stack's network, so it reaches neither `web` nor `server`; [Backups in R2](#backups-in-r2)), `server-warm` is on no network. The named volume `dataprotection` keeps the website's cookie-signing keys (`/home/app/.aspnet/DataProtection-Keys`) across deploys, so cookies stay valid; the Dockerfile gives that folder to the app user, and a new named volume takes its owner. `serverdata` holds the server's databases at `/data`, `serverbackups` the copies. The Caddy image is pinned to a minor tag (`caddy:2.11`); Dependabot's `docker-compose` entry for `/deploy` updates it weekly |
| `deploy/Caddyfile` | Cloudflare's ranges, the only peers whose `CF-Connecting-IP` names the client ([Cloudflare](#cloudflare), [Firewall](#firewall)); the site `{$SITE_DOMAIN}` with the Cloudflare origin certificate: game requests and the server's own paths (`/auth/*`, `/account/*`, `/discord/*`, `/hooks/github`, `/hunters`, `/hunters/*`, `/catalog/*`, `/photos/*`, `/stats/*`, `/news`, `/news/*`, `/content/*`, `/maintenance`, the minigame boards under `/leaderboards/*`) to `server`, the rest to `web` ([routing](#the-community-server)); the game's direct host `play.{$SITE_DOMAIN}`, all of it to `server` ([The game's direct host](#the-games-direct-host)); then `import sites/*.caddy` |
| `deploy/.env.example` | the values of `.env` |
| `server/Server/Dockerfile` | the community server's image, like the website's (same SDK and runtime tags, bumped together; build context: the repository root): non-root, listens on plain HTTP on port 8080 (the proxy's side), `SERVER_SETTINGS=/srv/settings.json`, and creates `/data` and `/backups` owned by the app user, because an empty named volume takes the owner of the folder it is mounted over |
| `server/natpt/` | the punch-through server's image: `ptserver.cpp` (RakNet's NAT plugin and the clients file, about 70 lines) and a Dockerfile that clones RakNet at commit `44ec8ec`, changes one line of its message numbers and builds only what the server needs ([Punch-through server](#punch-through-server)). Build context: `server/natpt` |
| `deploy/firewall.sh` | ports 80 and 443 for Cloudflare only |
| `deploy/rollout.sh` | the deploy's roll-out on the VPS: new tags, health check, the old tags back when the new server fails and going back is safe ([Deploys](#deploys)); `rollback` goes to the version before by hand ([Rollback](#rollback)) |
| `deploy/rollback-level` | one whole number, raised when an older server must not run on the new data ([Rollback](#rollback)) |
| `deploy/compose.staging.yml` | the staging stack ([Staging](#staging)): `staging-web` and `staging-server` as the compose project `staging` on the external network `staging-edge`, with no published port; each roll-out copies the file of `main` to `~/staging/compose.yml` |
| `deploy/compose.staging.anticheat.yml` | optional, on top of `compose.staging.yml`: `staging-server` joins the external network `anticheat`; a roll-out adds it only with `JOIN_ANTICHEAT=1` ([The anti-cheat service network](#the-anti-cheat-service-network)) |
| `deploy/sites/staging.caddy.example` | the Caddy site of the staging hosts, copied once by the operator to `~/web/sites/staging.caddy` with the operator's addresses in it; no deploy writes it |
| `deploy/staging-reset.sh`, `deploy/staging-wipe.sh` | the operator's scripts on the VPS that refresh the staging data from the newest backup, scrubbed, and wipe it when it has expired ([Reset the data](#reset-the-data), [Wipe](#wipe)) |
| `deploy/compose.dev.yml`, `deploy/Caddyfile.dev` | local test on `https://localhost` |
| `.github/workflows/ci.yml` | the `rust` job runs the Rust checks of `native/` ([hr-core.md](hr-core.md#build-and-test): `cargo fmt --check`, `cargo clippy` for x64 and for i686, `cargo test`), the `launcher-tests` jobs build the solution (the launcher's build makes `hr_core.dll`) and run `tests/Resurgence.Tests` in two parts, `build` passes only when both passed and ran every test, and the `launcher` job runs the launcher's publish step without a tag: for `src\Launcher\publish.cmd` it installs `vpk`, checks that the publish folder holds the exe, `hr_core.dll`, `settings.json`, `wwwroot` and `dxvk` (DXVK's `d3d9.dll` and its licence, which the publish downloads and checks by SHA-256, [launcher.md](launcher.md#vulkan-renderer-dxvk)) and that the release folder holds the Setup, the full package and `releases.win.json`, then runs the Setup silently and checks the installed exe and the link scheme, and uninstalls it and checks that the link scheme is gone |
| `.github/workflows/ci.yml` | the `server-tests` jobs run the server's tests on Ubuntu ([server.md](server.md#tests)) in three parts, the only run of them, and `server-ubuntu` passes only when all passed and ran every test; the `changes` job skips `rust`, `launcher-tests`, `build`, `launcher`, `server-tests`, `server-ubuntu`, `scripts` and the `docker*` jobs (not `checks`) for a pull request that changes only `docs/` and `.md` files |
| `.github/workflows/ci.yml` | the `checks` job (pull requests only, never skipped by `changes`) runs the scripts of `tools/checks/` on the pull request's title and changed files: title, big files, translations, JSON and YAML, formatting of `.cs` files ([CONTRIBUTING.md](../CONTRIBUTING.md#commits)); with `build` and `server-ubuntu` it is a required check of the `main: reviewed changes` ruleset |
| `.github/workflows/ci.yml` | the `docker-natpt` job builds `server/natpt` and checks that the server starts, logs that it listens on UDP 10000 and stops within 3 s on `docker stop` (run with `--init`, as compose does) |
| `.github/workflows/ci.yml` | the `docker-server` job builds the server's image, starts it with an empty install and checks that it answers, that the app user can write `/data`, that `server backup` runs, and that the backup loop of `compose.yml` stops within 3 s on `docker stop` (with `--init`) |
| `.github/workflows/ci.yml` | the `docker` job builds the image, starts it and checks that `/feed` shows the banner and names the fingerprinted `shell.<hash>.js` (the import map, see [website.md](website.md#build-and-run)), that `/robots.txt` is served ([website.md](website.md#build-and-run)), and that `/feed` and a 404 carry the security headers ([website.md](website.md#security-headers)) |
| `.github/workflows/ci.yml` | the `scripts` job runs actionlint on the workflows, `docker compose config` on `deploy/compose.staging.yml` with `deploy/compose.staging.anticheat.yml` (the file adds only the network `anticheat`, to `staging-server`), the workflow scripts' tests (`node --test`, among them the roll-out run whole against stubs), `docker compose config` on `deploy/compose.yml` with `deploy/.env.example` (and that `natpt`, `server-backup` and `server-warm` have `init: true`) and on `deploy/compose.staging.yml` ([Staging](#staging): an unset `SERVER_DIR` fails; digest image references only, `staging-edge` the only network, no published port, `staging_` volumes and `dataprotection` the only read-write mounts, production's `web_natptstate` the one external volume, and the six `SERVER_DIR` paths and `./config` read-only binds that are never created when missing), shellcheck on `deploy/firewall.sh`, `deploy/rollout.sh`, `deploy/staging-reset.sh`, `deploy/staging-wipe.sh` and the git hooks of `tools/hooks/`, the two staging scripts' `--selftest` (a synthetic database, no docker), the real `Caddyfile` with `deploy/sites/staging.caddy.example` unedited in front of stub backends at the compose file's fixed addresses (each path to its service; only the address that a trusted peer's `CF-Connecting-IP` names is let in, a spoofed header from another peer is refused, the staging services cannot be reached from a network Caddy shares with production; the site's three path matchers are copies of the `Caddyfile`'s, compared line by line), the roll-out script against stub `docker`, `curl`, `date` and `sleep` (sleep moves the stub clock: no real waiting) (healthy, also a server that answers after 150 s: the new tags stay, also with a punch-through tag of its own (second argument) that lands in `NATPT_TAG`; a restarting server whose previous image opens the database: the old tags are back; a healthy server beside a 502 or a game's direct host that does not answer: the server is never stopped and the new tags stay; a previous image that refuses the migrated database, a check that errors, or a script stopped during the check: the new tags stay, the new images are started again and the run says whether the release is in place; the stub fails the test on a check that is not the expected command, tag or order, and the test checks that `start_period` matches the script's bound), and the firewall script against stub `iptables` and `curl` (no ranges: it fails and adds no rule; two ranges: the `RETURN`, `DROP` and `DOCKER-USER` rules), and runs the tests of `.github/scripts` (`node --test .github/scripts/*.test.mjs`: the VirusTotal parsing, [VirusTotal scan](#virustotal-scan); the Discord threads script, [Discord threads at release](#discord-threads-at-release); the website's head script that stores the browser's time zone); then it puts the real `Caddyfile` in front of two stub backends and checks which one each path reaches ([routing](#the-community-server)), that the game's direct host reaches the server with its own Host and without a visitor's `X-Game-Host` ([The game's direct host](#the-games-direct-host)), that a request from a peer outside Cloudflare's ranges reaches the backend with its own address (the curl container's, not a constant), host and scheme in `X-Forwarded-*` and not the `CF-Connecting-IP`, `X-Forwarded-For`, `X-Forwarded-Host` or `X-Forwarded-Proto` it sent, that the same `Caddyfile` with the test network added to its trusted ranges passes on two different `CF-Connecting-IP` values as `X-Forwarded-For` and keeps its own host and scheme against the peer's `X-Forwarded-Host` and `X-Forwarded-Proto`, and that a request sent while the backends are gone is answered once they are back ([Deploys](#deploys)). The `docker` job also checks that the app user can write `/home/app/.aspnet/DataProtection-Keys` |
| `.github/workflows/deploy.yml` | build, push and roll out on a `server-X.Y.Z` tag of a commit of `main` whose `ci` passed |
| `.github/workflows/deploy-alert-test.yml` | by hand on `main`: one test message of [the roll-out's alert](#the-roll-outs-alert) |
| `.github/workflows/deploy-staging.yml` | by hand on `main`: stages a commit whose `ci` passed on the staging copy ([Stage a commit](#stage-a-commit)); never touches production |
| `.github/workflows/dependabot-locks.yml` | adds the regenerated `packages.lock.json` files to a Dependabot SDK or NuGet pull request |
| `.github/workflows/virustotal.yml`, `.github/scripts/virustotal-notes.mjs` | after a release is published, scans the Setup and the update stub and launcher exe on VirusTotal and appends the result to the release notes ([VirusTotal scan](#virustotal-scan)) |
| `.github/workflows/discord-release-threads.yml`, `.github/scripts/discord-release-threads.mjs` | after a launcher release is published or a server deploy succeeds, tells the Discord forum threads linked in the pull requests it ships, and the issues they close, that the fix is out, and resolves them ([Discord threads at release](#discord-threads-at-release)) |
| `.github/workflows/ghcr-retention.yml` | every Monday (and by hand, a dry run unless told otherwise), deletes the old versions of the three image packages: it keeps the newest 20 tagged versions of each, `latest`, `staging` (the image [Staging](#staging) runs; it is not a deploy and takes no slot) and `buildcache`, and removes the rest and the untagged ones older than a week ([Rollback](#rollback)) |
| `.github/workflows/codeql.yml` | CodeQL's code scanning on every push to `main` (a newer push cancels the older scan), weekly, and by hand for one commit of `main`; not on pull requests. GitHub's default setup (Settings → Advanced Security → CodeQL analysis) must stay off: while it is on, GitHub refuses this workflow's results |
| `.github/workflows/codeql-caches.yml` | every 6 hours (and by hand), deletes the Actions caches `codeql-overlay-base-database-*` that CodeQL saves for every push to `main` (about 1 GB a day), except the newest per language |
| `.github/actions/setup-sdk/action.yml` | installs exactly the SDK of `global.json` for `ci`, `release` and `dependabot-locks`: it reads `sdk.version`, turns `rollForward` off in the runner's copy of `global.json` (never committed), runs `setup-dotnet` with that version and the NuGet package cache (keyed by every `packages.lock.json`) and prints `dotnet --version` |
| `.github/actions/build-image/action.yml` | `docker buildx build` for the `docker*` jobs of `ci`, with the layer cache in the `buildcache` tag of the image's GHCR package (`ghcr.io/<owner>/<repo>-web:buildcache`, `-server`, `-natpt`): read by every run, written (all stages, `mode=max`) by a push to `main` only; a cache that cannot be read or written never fails the build. Every Docker Hub image the workflows use (BuildKit, the Dockerfiles' base images, the `docker run` images of `ci`) is pulled through `mirror.gcr.io`, because anonymous Docker Hub pulls are rate-limited per runner IP and hosted runners share IPs; the VPS pulls from Docker Hub itself |

**SDK and NuGet updates.** Dependabot opens one weekly pull request, the `dotnet-sdk` multi-ecosystem group in `.github/dependabot.yml`, when a new SDK patch or feature band is out. It is meant to move `global.json` and the `dotnet/sdk` and `dotnet/aspnet` tags of both Dockerfiles together, but it may bump only the Dockerfile tags (#386: `global.json` stayed on 10.0.403, so the lock files were not regenerated and `docker` failed with NU1004): then push a commit that sets `global.json` to the Dockerfile's SDK and start `dependabot-locks` on the branch. A new .NET major is ignored, because it is a migration. A NuGet pull request (the `nuget` entry of `.github/dependabot.yml`) changes the bumped project's `.csproj` and `packages.lock.json`, but not the lock files of the projects that reference it (`server/Server.Tests` references `server/Server`; `tests/Resurgence.Tests` references most of `src` and `tools`). `dependabot-locks.yml` runs on every Dependabot pull request that changes `global.json`, a Dockerfile above, a `.csproj` or a `packages.lock.json`; it skips pull requests by anyone else. It restores with exactly the SDK of `global.json` (`dotnet restore hunter-resurgence.slnx --force-evaluate`; the action turns `rollForward` off for the rest of the job, or the newest 10.0 SDK on the runner would write the lock files) and commits any changed lock files to the pull request's branch as "build: regenerate lock files". The `pull_request` runs on that commit by `github-actions[bot]` are held for approval ("action required"), so the ruleset `main: reviewed changes` sees no required check `build` and the pull request stays blocked (#124 and #117: the ruleset's records of those merges show only `required_status_checks` failing, "Required status check "build" is expected."). The maintainer approves the held `ci` run (Actions, the run, Approve and run; or `gh api -X POST repos/{owner}/{repo}/actions/runs/<id>/approve`; `gh run list --commit <sha> --workflow ci.yml` gives the id). Its checks then count for the pull request, and once they pass it merges with `gh pr merge <n> --squash --delete-branch`, without `--admin` (#386). The held `dependabot-locks` run needs no approval: it would skip the bot's commit. For an SDK update, check that the `aspnet` tag is the runtime that the new SDK ships: Dependabot bumps each tag to its own latest version. If the lock-file job fails, or `build` or `docker` fails with NU1004: start the job again with Actions, `dependabot-locks`, Run workflow, on the pull request's branch, or run the restore with that SDK yourself and push the lock files. After the bot's lock-file commit Dependabot no longer updates the pull request (no rebase, no newer version): comment `@dependabot recreate` to start over from `main`, and the job runs again on the new commit.

**SkiaSharp.** The server's picture library, which draws the harvest card on a shared picture ([the share link](server.md#gallery-share-card)), comes as two packages that must stay on the same version: `SkiaSharp` and its native Linux assets (`SkiaSharp.NativeAssets.Linux.NoDependencies`, no system library in the aspnet image). The `skiasharp` group of the `nuget` entry bumps them in one pull request, and its major updates are ignored: 4.157.0 crashed the native JPEG decoder on Windows in the gallery tests (#799), so the server stays on 3.x until #801 finds a 4.x release that passes. The ignore also stops security pull requests for a fix released only in 4.x; the alert still shows. The image is glibc and holds the native libraries of the architecture it is built for only (`TARGETARCH`: linux/amd64 or linux/arm64; another one fails the build, it does not start without SQLite and Skia). The package's own `THIRD-PARTY-NOTICES.txt` and `LICENSE.txt` (Skia's BSD terms, and HarfBuzz, FreeType, libjpeg-turbo, libpng, libwebp, expat and zlib, which `libSkiaSharp.so` contains) are published in `licences/`, and the image build fails if they are not there.

**Locked restore.** The `launcher-tests`, `launcher` and `server-tests` jobs of `ci.yml` and the job of `release.yml` set `RestoreLockedMode: "true"` (an environment variable, which MSBuild reads as the property), so every restore in the job, including the implicit ones of `dotnet build`, `dotnet test` and `publish.cmd`, uses the committed `packages.lock.json` files as they are and fails with NU1004 when one does not match its project. All three build with exactly the SDK of `global.json` (the action above), so the SDK of a release is the one that was reviewed. `global.json` keeps `rollForward: latestFeature` for local builds, which restore unlocked. A pull request that changes a `PackageReference` (or the SDK) without its lock files therefore fails `build`, `launcher` and `server-ubuntu`; regenerate them with `dotnet restore hunter-resurgence.slnx --force-evaluate` using exactly the SDK of `global.json` (a newer local SDK writes its own version of the packages the SDK adds itself, such as `Microsoft.NET.ILLink.Tasks`, so do not commit lock files it rewrote). On a Dependabot SDK or NuGet pull request `build`, `launcher` and `server-ubuntu` fail until `dependabot-locks.yml` has pushed the lock files and a maintainer has approved the held `ci` run on that commit.

## VPS prerequisites

- Ubuntu 24.04, Docker Engine and the Compose plugin from [Docker's apt repository](https://docs.docker.com/engine/install/ubuntu/).
- A non-root user for deploys (`deploy` below) in the `docker` group, with the public half of the deploy key in `~/.ssh/authorized_keys`. Never root.
- That user in `systemd-journal`, once, as root, so it can read the [Logs](#logs) without sudo: `sudo usermod -aG systemd-journal deploy` (applies from its next login).
- The shared network, once: `docker network create edge`.
- The data volume must support hard links, as a Docker volume does: the server creates a picture with `link(2)`.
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
rollback-level            copied by every deploy (## Rollback)
incoming/                 where a deploy puts its files before it moves them in place
rollout.lock              held by the roll-out that runs
versions                  the healthy roll-outs, written by rollout.sh
replaced                  what the running version replaced, written by rollout.sh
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
SENTRY_DSN=
```

`rollout.sh` adds `SERVER_LEVEL` itself, the [rollback level](#rollback) of the version that runs; leave the line to it.

`WEB_IMAGE`, `SERVER_IMAGE` and `NATPT_IMAGE` are in lower case. Every deploy rewrites the `WEB_TAG`, `SERVER_TAG` and `NATPT_TAG` lines with the commit sha it rolled out, so the lines have to exist. Every deploy also replaces the `LINK_DISCORD=<url>` and `LINK_SOURCE=<url>` lines with the repository secrets of the same names, the ones the release uses too (no line for an unset secret; `LINK_SOURCE` defaults to the repository the deploy runs from); compose passes them to `web`, and `LINK_DISCORD` to `server` too. The same replacement writes `SETUP_RELEASE=<tag>` from the repository variable of that name when it is set ([The pinned Setup](#the-pinned-setup); unset: no line).

The website's other settings are environment variables of the `web` service: `FORWARDED_TRUSTED`, `IMAGES_DIR`, `LINK_DISCORD`, `LINK_SOURCE`, `SERVER_URL`, `SETUP_RELEASE` and the error tracking's `SENTRY_DSN`, `SENTRY_ENVIRONMENT` and `SENTRY_RELEASE` ([Error tracking](#error-tracking); the `SENTRY_DSN=` line of `.env` is empty, so off, until the operator fills it). `IMAGES_DIR` is `/images`, where compose mounts `SERVER_DIR/images` read-only: the slot pictures ([images.md](images.md)). `SERVER_URL` is the community server's address on the `internal` network (for example `http://server:8080`); it must answer itself, never redirect, or every visitor reads as signed out. With it the website signs players in through the server (see [website.md](website.md#sign-in)); without it the website keeps its mock session. The server's `web_host` setting must be the website's domain, and Caddy has to send the server's paths (`/auth/*` first, the others in [the routing table](#the-community-server)) to the server for the sign-in links and the launcher to work.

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
- **Network Error Logging** stays off for the zone. While it is on, Cloudflare adds `Nel` and `Report-To` headers, and the game's built-in browser sends its network errors to `a.nel.cloudflare.com`.
- Once the site is live, submit `https://<domain>/sitemap.xml` in the search engines' consoles: `robots.txt` cannot name it.
- Cloudflare's browser cache time (4 hours) treats a reply by its path (measured on the live site, 2026-12-05). A **dynamic** reply (a path with no file extension or a data one: the server's JSON, `/news/<id>/picture`, `/images.json`, the pages; `cf-cache-status: DYNAMIC`) keeps the `Cache-Control` we send (`/news` `public, max-age=60`, `/stats/online` `public, max-age=30`, `/images-missing.json` `public, max-age=300`). A **file with a static extension** (`.css`, `.js`, `.png`, `.jpg`, `.ico`, `.txt`, ...) is cached at the edge and keeps ours only when it says `no-store` or a `max-age` of 4 hours or more (`/images/<file>` and the `_framework` files: `public, max-age=31536000, immutable`); any shorter `max-age` and `no-cache` come back as Cloudflare's `max-age=14400` (`/robots.txt`, `/favicon.ico`). `/photos/<id>/avatar.jpg` has a static extension: it is sent with `max-age=14400` (the 4 hours it gets anyway), and the gallery's pictures with `no-store`, as is the 500 of a picture read that failed (the edge [does not keep a 500 by default](https://developers.cloudflare.com/cache/how-to/configure-cache-status-code/), but the [browser cache time](https://developers.cloudflare.com/cache/how-to/edge-browser-cache-ttl/) is put on a reply with no `Cache-Control` and the page excepts no status). The game's browser keeps its disk cache between starts, so a game that fetched such a file keeps using it for up to 4 hours after a server change. The in-game page's `client.js`, `client.css` and `libs.css` are linked under a `?t=` token that is changed with them ([server.md](server/current-build.md#style-sheet-pictures)); any other file of the page (locale scripts, other scripts) can be up to 4 hours stale after a server change.
- **Smart Tiered Cache Topology** (Caching > Tiered Cache, free) is on since 2026-12-15 (#1878): the upper tier asks the server about once per picture per 4 hours instead of once per Cloudflare location, so each avatar and display-link picture costs the bucket about one read per 4 hours. The server also looks for an own-picture avatar in the bucket (one `Stat`) once per 4 hours per process, the age the CDN keeps the same picture, not every 10 minutes; a missing one is asked again every time.

Caddy passes the client's address to the apps as `X-Forwarded-For`: Cloudflare's `CF-Connecting-IP` for a request from one of Cloudflare's ranges, else the address of the peer itself (below). The website accepts forwarded headers from Caddy's address only (`FORWARDED_TRUSTED`): `caddy` has a fixed address on `internal` (`172.30.10.2`, in a pinned subnet `172.30.10.0/24`, both in `deploy/compose.yml`), and `FORWARDED_TRUSTED` and the server's `trusted_proxies` repeat it: change them together. The website has a fixed address too (`172.30.10.3`), and the server's `trusted_proxies` lists it as well: the website passes its visitor's address (the one it got from Caddy) to the server in `X-Forwarded-For` on every call it makes for him, so that the server can keep the addresses of the signed-in accounts ([server.md](server.md#network-logs)); without that entry the server ignores the header, the website's calls come from a private address and nothing is recorded for them. The entry is added **alongside** Caddy's, and `FORWARDED_TRUSTED` of the website stays Caddy's address only. Put it in `settings.json` and restart the server **before** the release that records addresses is rolled out (it is harmless earlier): a sign-in already records the browser, because Caddy sends `/auth/*` straight to the server, but a page of the website is recorded only through this entry.

The address does not rest on the firewall alone: the VPS's address is public (the punch-through server's DNS-only record names it), and a hole or a lapse of the firewall lets anyone reach Caddy. Caddy believes `CF-Connecting-IP` only from Cloudflare's ranges (the global `servers` option of `deploy/Caddyfile`: `trusted_proxies static <ranges>`, `client_ip_headers CF-Connecting-IP`, `trusted_proxies_strict`) and sends its `{client_ip}`; any other peer is its own TCP address, so it can neither pose as another player's address nor dodge an [IP ban](server.md#ip-bans) with a made-up header. Caddy also sets `X-Forwarded-Proto` and `X-Forwarded-Host` itself (the connection's scheme and the `Host`), as it did before it trusted Cloudflare: a trusted peer's would otherwise be passed on, and Cloudflare forwards a visitor's own `X-Forwarded-Host`.

**The address must reach Caddy unchanged.** Caddy takes the client from `CF-Connecting-IP` only when the TCP peer is one of Cloudflare's addresses, so Docker must hand it the peer as it is. Over IPv4 it does, which is why the origin's proxied records are `A` records only: do not add an `AAAA` record for the origin, and do not let Docker publish ports 80 and 443 over IPv6, unless the check below passes with it. Docker's userland proxy for an IPv6 listener on an IPv4-only bridge can present the bridge's gateway as the peer; that is no Cloudflare address, so every visitor would be recorded as the gateway (a private address: the server records none, and the player's own addresses are missing). Never add the gateway or the bridge's subnet to `trusted_proxies`: anyone who reaches the origin could then name his own address. A Cloudflare peer with no usable `CF-Connecting-IP` falls back to the peer itself, the edge: the server records that address (it never bans it, [server.md](server.md#ip-bans)), so a Cloudflare address among a player's addresses is the other symptom.

**Check the address after a deploy that ships this, and after a change to Docker, the firewall, the DNS or Cloudflare's ranges.** The list of an account's addresses keeps history, so a match proves nothing until its time is new. Note the UTC time when the deploy (or the change) is done (`date -u`). Then, from two networks whose public addresses you know (your own and a phone's, say), load a page of the website signed in as the same account, and run `docker compose exec server dotnet server.dll review diagnostics <account>` (its times are UTC): the account's addresses (the second list) must hold **both**, each as you know it (an IPv6 address shows in full; a ban of it holds its /64), and each with a `last` time **after** the one you noted. A restarted server writes an address at its first request, but a server that was not restarted (a Caddy-only change) writes it again only after 5 minutes: when a `last` has not moved, load a page again after 5 minutes and read it again. An address that is missing or whose `last` is old means that network's requests arrive as something else: a private one (the bridge's gateway; the server records none) or a Cloudflare one. A Cloudflare address in the list means Caddy took the edge for the client: its ranges lack that edge, or the request carried no usable `CF-Connecting-IP`. Check the address against Cloudflare's published ranges ([IPv4](https://www.cloudflare.com/ips-v4), [IPv6](https://www.cloudflare.com/ips-v6)), not against the server's refusal: `admin ban-ip --list <address>` says `holds a Cloudflare address` only for a range that is in the server's copy, and a range missing from both copies is not refused. Fix it before any ban is made on the addresses.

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
- **The same ranges in two files.** `firewall.sh` reads Cloudflare's list each time it runs, but Caddy's `trusted_proxies` (the global `servers` option of `deploy/Caddyfile`, [Cloudflare](#cloudflare)) and the ranges the server never bans (`CloudflareEdge` in `server/Server/IpBans.cs`, [server.md](server.md#ip-bans)) are copies of it, read on the date their comments give. When Cloudflare changes its ranges, change both copies together in one pull request and deploy it. A new Cloudflare range missing from Caddy's list makes Caddy take Cloudflare's edge for the client: every visitor who comes through it is recorded as, and could be banned as, Cloudflare's address (and without the range in `IpBans.cs` the server would accept that ban, blocking everyone behind that edge); a range Cloudflare gave up stays trusted to name any client. The timer's run says how many ranges it allowed (`journalctl -u cloudflare-only`): 15 IPv4 and 7 IPv6 for the list of 2026-12-13 (IPv6 only when Docker publishes over IPv6); another number means the list changed. Cloudflare's own page: [IP ranges](https://www.cloudflare.com/ips/).
- **Cloudflare's "Pseudo IPv4"** stays off (the default): with "Overwrite headers" it would replace an IPv6 client address by a made-up IPv4 one, and the server could no longer see that a host is on IPv6 (the `network` reason of [server.md](server/multiplayer.md#multiplayer)).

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
3. `cd ~/web && docker compose up -d`, then `docker compose ps`: `web` and `server` healthy, `caddy`, `natpt`, `server-backup` and `server-warm` running.
4. Open `https://<domain>/` through Cloudflare.

### After the repository moved to another owner

GitHub leaves the image packages with the old owner, while the next deploy pushes to `ghcr.io/<new owner>/`. The VPS pulls the names in `~/web/.env`, which no deploy changes. So before the next `server-X.Y.Z` tag:

1. On the VPS, `docker tag` the running web, server and punch-through images (`*_IMAGE` with their `*_TAG`) to the same names under the new owner, so that a failed deploy can put them back.
2. Copy `~/web/.env`, then put the new owner, in lower case, into its `WEB_IMAGE`, `SERVER_IMAGE` and `NATPT_IMAGE` lines.
3. Make the three new packages public ([First start](#first-start), step 2). `ci` on `main` creates them with its layer cache, so this can be done before the deploy. If one is still private, the deploy stops at `cannot pull the images` with nothing changed, and passes when it is run again after the change.

The first deploy after the move also restarts the punch-through server, because its image has a new name: running multiplayer sessions can drop, so pick a quiet hour.

A version from before the move exists only under the old owner. To [roll back](#rollback) to one by hand, put the old owner back into the three lines first, and the new owner again before the next deploy. A new `server-X.Y.Z` tag on the old commit needs neither: it builds the images again under the new owner.

## Admin listener

**Set this up before the deploy of the version that brings it (#1863), or `claim`, `import`, `review ... approve`, `review reject`, `review shots ... reject`, `admin avatars`, `admin avatar reset` and `admin revoke --apply` refuse to run beside the server.** Those commands write or delete pictures, so beside a running server they run inside it, over its admin API ([server.md](server.md#picture-commands-and-the-running-server)). In `SERVER_DIR/settings.json` on the VPS, add to `listeners`, beside the port 8080 entry:

```json
{ "address": "127.0.0.1", "port": 8081, "admin": true }
```

A staging server that already exists needs the same entry in its own `settings.json`.

`listeners` is read at start, so the next restart (the deploy's own) opens it. The server versions before this one accept the entry too. It is reachable only from inside the `server` container: a loopback address, not published by `compose.yml`, and the admin API serves only a loopback peer with no forwarding header, so neither Caddy nor the website reaches it.

- Run those commands with `docker compose exec -T server dotnet server.dll ...`. A one-off container (`docker compose run`) has a loopback of its own and cannot reach the server: there these commands work only with the server stopped.
- Run them from the new image only after the new server is up: an older server holds no `server.lock`, so the new command line would take it for stopped.

## Deploys

`.github/workflows/deploy.yml` runs when a tag `server-MAJOR.MINOR.PATCH` is pushed. The website and the community server have this version of their own, separate from the launcher's `vX.Y.Z` (`release.yml`): a merge to `main` deploys nothing, a launcher release deploys nothing, and a server tag releases no launcher. Patch: fixes only; minor: anything new; major: a change that needs the operator (a new setting, a file on the host). The first is `server-1.0.0`.

```
git checkout main && git pull
git tag -a server-1.1.0 -m "What changed, one line per change"
git push origin server-1.1.0
```

<a id="code-scan-before-a-tag"></a>**No deploy and no launcher release without a successful code scan of exactly the tagged commit.** A newer push to `main` cancels the older scan, so the commit may have none. Before pushing a `server-*` or `v*` tag:

```
sha=$(git rev-parse server-1.1.0^{commit})
gh api --paginate "repos/{owner}/{repo}/code-scanning/analyses?ref=refs/heads/main&tool_name=CodeQL&per_page=100" \
  --jq ".[] | select(.commit_sha == \"$sha\" and .error == \"\") | \"\(.category) \(.results_count)\"" | sort -u
```

It must print six lines, each with the number of findings in that commit: `/language:actions`, `/language:c-cpp`, `/language:csharp`, `/language:javascript-typescript`, `/language:python` and `/language:rust`. When a number is not 0, look at the findings before tagging: the repository's Security page shows the state of `main`, where a later commit may have fixed them already.

When a line is missing, scan that commit by hand, and ask again when the run is green: `gh workflow run codeql.yml --ref main -f sha=$sha`. The results of an older commit then count as the newest of `main` and can reopen or close alerts there, so scan the newest commit afterwards: `gh workflow run codeql.yml --ref main`.

**Rewards changed?** When the deploy alters what a hunt pays, add an entry to `stats_markers` of `settings.json` once it is live, with `at` the time it went live. The `kind` is `payout` (a species' reward, the base rewards, a new reward source), `behaviour` (spawns, flocks, AI), `missions`, `store` or `other` ([Statistics over time](server.md#statistics-over-time)).

`git log server-1.0.0..main --oneline` lists what the next deploy takes. The run first checks, and fails without rolling anything out, that the tag has that form, that its commit is on `main` (a commit of an unmerged branch is refused), and that the `ci` run of that commit's push to `main` succeeded; a tag pushed while that `ci` still runs waits for it, up to 30 minutes. Deploys run one at a time, in the order the tags were pushed: push one tag at a time. Forks get no secrets. Then the deploy:

1. builds the website and server images from that commit and pushes `ghcr.io/<owner>/<repo>-web:<sha>` and `-server:<sha>`, each also as `:latest`; the layers come from the `buildcache` tag that the `ci` run of the same commit on `main` wrote, so the log shows them `CACHED` and nothing is compiled again. The punch-through image is `-natpt:<natpt sha>`, where `<natpt sha>` is the last commit up to the tag that changed `server/natpt` (its whole build context): when GHCR has that tag already, nothing is built or pushed for it, so the image the host runs is the same image id and `docker compose up -d` leaves the `natpt` container running ([Punch-through server](#punch-through-server));
2. copies `compose.yml`, `Caddyfile`, `rollout.sh` and `rollback-level` to `~/web/incoming/` over SSH and puts them into `~/web/` (a deploy during another roll-out changes nothing and fails), writes `LINK_DISCORD`, `LINK_SOURCE` and, when the variable is set, `SETUP_RELEASE` into `.env`, then runs `rollout.sh <sha> <natpt sha>`: it notes the `WEB_TAG`, `SERVER_TAG` and `NATPT_TAG` that run now, writes the commit's rollback level as `SERVER_LEVEL` ([Rollback](#rollback)), writes `<sha>` into the first two and `<natpt sha>` into `NATPT_TAG` (the second argument defaults to `<sha>`), runs `docker compose pull`, then `docker compose up -d --no-deps server` and `docker compose up -d` (the server first, then the rest of the stack), reloads Caddy (also when `up -d` failed, so new images that answer late never run with the old `Caddyfile`), checks the health (below) and, when healthy, removes dangling images and old versions ([Images on the VPS](#images-on-the-vps)). Compose stops the old `server` before it starts the new one, so two never write the database at once.

The server takes about 10 s from its start to answering on the live data (it loads the data files and the state; the hunterscore recount and the missions check run after it listens, and not at all while nothing they read changed, [server.md](server.md#the-start-passes)), more on the first start after a schema change. 80 to 100 s was the time before the passes moved out of the start (#1308), and the bound below stays for a schema step. The deploy allows it 300 s (`bound` in `rollout.sh`): the server's health check in `compose.yml` has `start_period: 300s`, the same number (the `scripts` job of `ci` checks that they match), and checks every 5 s during it (`start_interval`, Docker Engine 25 or newer), so `up -d`, which waits for that health check, returns a few seconds after the server answers; then the checks poll every 5 s until 300 s after the start of the roll-out's first `up -d`. A server that needs more than 300 s, even once after a schema change, fails both starts below: raise both numbers together before such a release. The checks: every container of the stack is running (not restarting or exited, and neither `starting` nor `unhealthy` by its own health check), and Caddy, called from the VPS with the site's `SITE_DOMAIN` as Host, answers `/` (the website) and `/stats/game` (the server), and with `play.<SITE_DOMAIN>` as Host answers `/` (the game's direct host, [below](#the-games-direct-host)), each with anything but 502, 503 or 504. A failed `pull` changes nothing: the noted tags go back into `.env` and the run fails.

**Ready for players.** After those checks, two real pages of the site must answer status 200 within 1 s, three rounds in a row, 5 s apart: `/news`, which reads the database on every request, and `/stats/online`, the page players see (both through Caddy, so `web_host` of `settings.json` must be `SITE_DOMAIN`). The same 300 s limit applies; rounds in a row that began before it may finish. When it passes without three good rounds, the roll-out fails like any other failed check and names the page with its status and time: the server is healthy, so nothing is rolled back ([below](#deploys)). The container's health check still only means that the server is alive, so a slow server is not restarted in a loop. A server that is only slow for its first 5 minutes turns the run red: the images are then not cleaned up, the version is not listed in `versions`, and the release threads get no reply until the next green deploy, whose replies cover this release too ([Discord threads at release](#discord-threads-at-release)). **Do not re-run the job:** it builds `web` and `server` again under the same tag, and compose can then restart the running server. Once the pages are fast, finish on the VPS without a restart, with both commit shas the red run prints: `cd ~/web && sh rollout.sh <sha> <natpt sha>` (with one sha it asks for a punch-through image that usually does not exist). Then, if you want the replies now, run `discord-release-threads` by hand with the tag.

**Daily missions ×2 for an event** ([server.md](server.md#mission-reward-bonus)): **deploy the release that has `dailies_only` first and check it is live, then edit the file.** An older server ignores `dailies_only` and would pay x2 on every mission (regular, event and community included). The server reads `settings.json` again within 5 s and the period ends by itself. Add to the file (the Christmas 2026 event; `dailies_only` leaves the catalogue missions, mission 1301 and the community missions at ×1):

```json
"mission_reward_bonus": [{"from": "2026-12-20T13:00:00Z", "until": "2027-01-10T23:00:00Z", "multiplier": 2, "name": "Christmas daily missions x2", "dailies_only": true}]
```

**Competitions** ([server.md](server.md#competitions)): the first start with a `competitions` list in `settings.json`, and every start or settings edit that changes what one counts, fills `competition_entries` from every account's harvests before it goes on, outside the write lock (a temporary table, then one short swap transaction; `competition_entries: write lock held <n> ms by the swap` in the log; the whole refill took about 0.3 to 0.6 s for 9,000 harvests; `competition_entries: filled from every account's harvests in <n> ms` in the log; a start or edit that changes nothing fills nothing). Measure it before such a deploy or edit: `admin competition-check <copy of state.db>` on a copy of the live database prints the same line. A wrong definition stops the start (`competitions: <name> (id <id>): <why>`), so check a new list with `competition-check` first; an edit while the server runs is refused and logged instead, and the list in force stays.

If the checks fail, or `up -d` or the Caddy reload does, the script prints what failed (the containers and the addresses) and the last 30 log lines of the failed containers, and fails the `deploy` run in one of these ways:

- **The server is healthy** and something beside it fails (Caddy, `web`, `natpt`, an address through Caddy), or one of its two pages stays slow (above): nothing is rolled back and the server is not stopped, since it may already have migrated the database. The `::error::` names what fails and the commands to look and to start again.
- **The server fails and the run says `nothing is put back`** (the release has a higher [rollback level](#rollback), or the version before was not healthy): the new tags stay. Look and start again with the commands the run prints. It worked when `sh rollout.sh <sha> <natpt sha>` then ends healthy. To go back instead, see [Rollback](#rollback), "A failed roll-out after a schema change".
- **The server fails** otherwise: the script stops it and starts the previous server image once, alone, on the database (`dotnet server.dll admin news list` in a one-off `server-backup` container named `rollout-probe`, at most 120 s; the previous `SERVER_TAG` only in that command's environment, `.env` keeps the new tags meanwhile). On a database that is not migrated this only reads (an image from before #2201 also runs its start-up passes, which change nothing its own next start would not). Then:
  - it exits 0: the database is not migrated. The script writes the tags it noted back into `.env` and runs the same two `up -d` commands again: the previous images run again (the log names the containers). It puts back images only, not the `Caddyfile` or `compose.yml`.
  - it prints `the database is from a newer server`: the new server already migrated the database and the previous one could only restart in a loop.
  - anything else (a timeout, a container that cannot start, a locked database, a settings error): the script cannot tell, so it does not roll back either and prints what the check printed.

  In the last two cases the script keeps the new tags, starts the new images again with the same 300 s and fails the run either way, with an `::error::` that says which: "in place and healthy after a second start" (the release runs; the first start's logs say why it was slow or failed), "runs, and the previous images were not put back, but ... still fails" (the server is up and a check beside it or a page is not), or "NOT in place" with what still fails and the commands of [Rollback](#rollback) for a failed roll-out after a schema change. A script that stops while the server is stopped for the check (an error, a cancelled run, a dropped SSH session) removes `rollout-probe` and starts that server again on its way out.

Timed, a roll-out ends within about 9 minutes after `pull` (90 s for the server's `up -d`, 360 s for the stack's, 60 s for the Caddy reload, and the last checks, at most about 30 s past the limit), and at worst within about 24.5 (the same twice, plus 60 s to stop the server, 120 s for the check and 2.5 minutes for the record's notes before the start). The `Roll out` step of `deploy.yml` stops after 30 minutes (`timeout-minutes`), `pull` included. `rollout.sh` is tested with stubs in the `scripts` job of `ci`; the real path runs only on a `server-*` tag. A run that lost its SSH connection turns red while `rollout.sh` may still work on the VPS: before the next deploy, look that no `rollout.sh` runs there (`pgrep -af rollout.sh`; the measurement `rollout.sh measure` may).

**Downtime of a deploy.** `rollout.sh` recreates the `server` alone first (`docker compose up -d --no-deps server`) and then the rest of the stack (`docker compose up -d`): compose stops the old `server`, creates the new container and starts it, and the other changed containers are recreated while it loads or after it is healthy, no longer between the stop and the start. So the gap is the old server's stop, the new container's creation and its load time (the first recorded deploy with this order says how long: [The roll-out's record](#the-roll-outs-record)); the game and the website are unanswered from the stop of the old `server` until the new one answers. A rollback to the previous images takes the same two steps. A first step that fails does not decide: the second one does the whole stack, though the server may stay stopped until then. When that one fails while the new server is still loading, the script waits until the server's health says whether it is what fails (at most the same 300 s). `natpt`, `server-backup` and `server-warm` run with `init: true` (docker's init is PID 1 and passes SIGTERM on): as PID 1 a program with no signal handler, like `ptserver`, or a shell loop ignores SIGTERM, and each stop then waited the 10 s of `stop_grace_period` before the kill, 10 s of every deploy during which the new `server` was not yet started. Now each stops within a second. `server` has `stop_grace_period: 30s`: an orderly stop waits up to 10 s for an [anti-cheat service](server.md#anti-cheat-service) that hangs (the `sync` in flight, then the last one), which is Docker's whole default, and the server would be killed in the middle of its stop. A backup in progress when `server-backup` stops is cut off, which is safe: it is written as `<name>-<yyyymmdd>.db.part` and renamed when whole ([Backups](#backups)). The `natpt` container is recreated only when `server/natpt` or its entry in `compose.yml` changed (above), so a deploy no longer drops the punch-through server's clients. While `server` or `web` is recreated (the new `server` takes about 10 s before it answers, `web` a few seconds), Caddy holds a request and dials again every 500 ms for up to 50 s (`lb_try_duration` in the Caddyfile's `upstream` snippet), so a player who is hunting or browsing sees a slow reply, not a 502. 50 s is below the game's own 60 s receive timeout, which ends the request in the game; it is no health check or other route's setting, and it only bounds the retries Caddy makes anyway: a failed dial, and for a `GET` also a round trip that failed after connecting (an in-flight `GET` when the old server stops waits for the new one too). Only a failed dial is retried for a request other than `GET`: a heartbeat, an inventory move or a purchase that reached the old container is never sent twice. A restart longer than 50 s still gives 502. The `scripts` job of `ci` checks the waiting: it removes the stub backends, sends a `POST` and a `GET`, and starts the backends again 5 s later; its `docker-natpt` and `docker-server` jobs check that `natpt` and the backup loop stop within 3 s. **Next deploy:** `journalctl -u docker -g 'failed to exit within 10s'` on the VPS, since the deploy started, finds no line for `web-natpt-1` and `web-server-backup-1` (the 2026-12-03 deploy logged both); `docker compose up -d` in the deploy log says `Running` for `natpt` unless `server/natpt` changed.

**Warn the players first.** A deploy cuts the hunts that are running, and a player who is out hunting does not read Discord. Some minutes before the old `server` stops, announce the time on the VPS (UTC, `HH:mm` for today or an ISO time):

```
docker compose exec server dotnet server.dll admin maintenance --at 11:05 --minutes 5 --note "New release"
docker compose exec server dotnet server.dll admin maintenance --cancel
```

Every player in a hunt then gets an in-game notice 30, 10, 5 and 1 minute before, and the website and the launcher show a banner ([Planned downtime](server.md#planned-downtime)). It needs no restart and no schema step. `--cancel` stops it, and so does the time passing: the restart ends it.

Secrets of the `deploy` environment, separate from the release secrets in [CONTRIBUTING.md](../CONTRIBUTING.md#releases). The environment accepts only `server-*` tags and `main` (Settings → Environments → `deploy` → Deployment branches and tags), so a workflow changed on a pull request or another branch cannot read them. It has no required reviewer, so a deploy stays one tag push: whoever can push a `server-*` tag can run a workflow that reads them (the tag ruleset stops moving and deleting such a tag, not creating one). The `rollout` job of `deploy-staging.yml` reads the same three from it:

| Secret | Value |
|---|---|
| `DEPLOY_HOST` | the VPS address |
| `DEPLOY_USER` | the deploy user |
| `DEPLOY_KEY` | the private half of that user's SSH key (no passphrase) |
| `DEPLOY_ALERT_WEBHOOK` | optional: the Discord webhook of the staff channel ([the roll-out's alert](#the-roll-outs-alert)) |

Without the first three (a fork, or no VPS yet) the run ends with a notice and deploys nothing. The host key is taken with `ssh-keyscan` at every run (trust on first use); the stricter option is one more secret with the pinned `known_hosts` line.

Repository secrets (Settings, Secrets and variables, Actions, Secrets), the same ones the launcher release reads ([launcher.md](launcher.md#settingsjson)):

| Secret | Value | Unset |
|---|---|---|
| `LINK_DISCORD` | the operator's Discord invite (`https://`): the website's feed widget, footer icon and support tab line, and the "Join the Discord" line on the launcher's start page when signed in (the server's `environment`; the website's sign-in pages read the website's own); the launcher release reads the same secret. For the feed's widget, the Discord server's owner turns it on once: Server Settings, Widget, Enable Server Widget | `link_discord` of the website's and the server's `settings.json`, else none |
| `LINK_SOURCE` | the project's repository, linked by the feed's posts whose link is `link:source`; the download page's launcher button and player guide link are built from it | the repository the deploy runs from (`https://github.com/<owner>/<repo>`) |

An unset secret removes its line; spaces and line breaks around a value are trimmed. The launcher release trims `PLAY_SERVER_URL` and `STEAM_APP_ID` the same way: an unset or blank one, a `PLAY_SERVER_URL` that is not an `https://` address (no spaces) or a `STEAM_APP_ID` that is not digits only fails the release. A `LINK_DISCORD` or `LINK_SOURCE` that is not a plain `https://` URL (no spaces, `'`, `$` or `#`) fails the deploy before the rollout, after the image is pushed. The deploy also ends `.env` with a newline before it appends the lines. The address in `PLAY_SERVER_URL` must answer itself, not redirect: it is the launcher's `server_url`. The deploy no longer reads a `LINK_BACKUP` secret: delete it if the repository still has one.

### The roll-out's record

Each roll-out writes its downtime gap, cut hunts, time to normal and 5xx answers into the run summary of the deploy (the `record` job). The numbers come from the VPS: the server's console log, the `expeditions` rows of `state.db` (opened read-only) and requests to `/stats/online`. The summary holds counts and seconds only, no account, hunt id or name.

`rollout.sh`, when `deploy.yml` gives it a `ROLLOUT_ID`, notes after the pull and before the first `up -d` which hunts run and which `server` container runs, and starts a measurement in the background (`~/web/rollout-record/<ROLLOUT_ID>/`, replaced by the next roll-out; `measure.log` has its errors). It follows that container's log until it stops and asks `/stats/online` through Caddy every 2 s, until the roll-out has ended, 300 s have passed since and the last 180 s of answers came within 1 s (one slower 200 between two such answers aside), at most 25 minutes; then it writes the record. It asks `/stats/game` as often: those requests are in the server's log like any other (a good `/stats/online` is not, since it is polled), so the gap is exact to about 2 s even with no player. Of the log it copies only the time of each answered request, the 5xx ones apart for their count (no account, path or address), and removes the copies when it ends. The `record` job waits for it (usually 5 to 6 minutes after the roll-out), outside the `deploy` concurrency group, so it holds back no next deploy or rollback; the run stays in progress until then, and the [Discord threads](#discord-threads-at-release) follow it. Nothing of the measurement can fail the roll-out, delay its checks or stop its rollback, and a failed `record` job leaves the run successful.

| Line of the record | How it is worked out | When data is missing |
|---|---|---|
| Heading | the deployed commit and how `rollout.sh` ended: `healthy`, `rolled back to the previous images`, `in place after a second start`, `failed, nothing put back` or `failed` | `had not ended`: the 25 minutes passed first |
| Gap | from the last request the old server logged (any status below 500) to the first one the new server logged | `not measured` when one of the two logs has none; `none` when the server container was not replaced |
| Hunts running before | the hunts open with a heartbeat in the last 120 s (what `/stats/online` counts), read before `up -d`; a hunt still loading, with no heartbeat yet, is not counted | `not measured` when the database could not be read, or without the `python:3.12-alpine` image (a host that lacks it downloads it before the old server stops) |
| Hunts cut | of those, the hunts with no heartbeat after the old server's last request and not ended by their own game (closed as silent, or by a new launch) | `not measured` without the running hunts or a gap, or when the new server was watched for less than 150 s |
| `/stats/online` back under 1 s | from the old server's last request to the first probe from which every later one was answered 200 within 1 s; one slower 200 between two such answers does not count (the record then says how many, and the slowest) | `not reached` with the time watched when the last probe was still slow or failed; `not measured` without a gap or probes |
| 5xx answers in the new server's first 5 minutes | the requests the new server logged with a status of 500 or more and the exceptions its web server logged (a request whose handler threw), within 300 s of its first log line | Caddy's own 502 during a long gap is not counted (the gap shows it). `not measured` without a log line of the new server, `at least N, log read in part` when the log that was read ends before the 5 minutes; `none` when the server container was not replaced |

A record that never came (another roll-out started, or the measurement died) reads `No roll-out record`. A failed `docker compose pull` changes nothing and has no record.

### The roll-out's alert

When the roll-out did not end `healthy`, or a number of the record is over its limit, the `record` job prints an `::error::` line for it and sends one message to the staff's Discord channel: the tag, the commit, how the roll-out ended, the numbers over their limit, a link to the run and, unless the roll-out put the previous images back or found no version to put back, the command of [Rollback](#rollback) (not without a record: nothing may have been rolled out). No player data. It rolls nothing back by itself, and the run stays successful.

| Limit (a repository variable) | Default: alert when over it |
|---|---|
| `DEPLOY_ALERT_SECONDS`: `/stats/online` back under 1 s | 120 |
| `DEPLOY_ALERT_ERRORS`: 5xx answers in the new server's first 5 minutes | 20 |
| `DEPLOY_ALERT_HUNTS_CUT`: hunts cut | 5 |

The defaults are not measured values: adjust them after a few recorded deploys. A number that was not measured, was watched for too short a time or never got under 1 s alerts too, and so does a missing record. A healthy roll-out that did not replace the server container sends nothing. A watch that a rollback by hand or the next roll-out ended is judged by what it has: how the roll-out ended and every measured number, but what could not be measured is no reason, and the message has no rollback command. After the next roll-out only how the earlier one ended is left. A run cancelled by hand during the roll-out has no record and sends nothing: look at the server yourself. When the record job cannot judge the record, the run gets an `::error::` line.

The message goes to the webhook in the `DEPLOY_ALERT_WEBHOOK` secret of the `deploy` environment. Without the secret, or when Discord does not answer 204 after two retries, the job only prints the error lines and a warning. To check the webhook, run the workflow `deploy-alert-test` by hand from `main` (**Actions** → **deploy-alert-test** → **Run workflow**): it posts one message that starts with `TEST`, and fails when it was not sent.

### Images on the VPS

After a healthy roll-out, `rollout.sh` keeps, in each of the three repositories of `.env` (`WEB_IMAGE`, `SERVER_IMAGE`, `NATPT_IMAGE`), three tags: the running one, the one this roll-out replaced, and the one of the healthy roll-out before that (`~/web/versions` lists them, one `<web tag> <server tag> <natpt tag> <rollback level>` line per healthy roll-out, the newest 20; lines from before the level have three fields). The other tags are removed with `docker rmi`, never with `-f` or `docker image prune -a`. So a [rollback](#rollback) to either of the two versions before the running one needs no pull, and after a rollback deploy the version rolled back from is still there. While `versions` is short (the first roll-outs), the newest other images fill the three places.

An image that any container uses stays, the [staging](#staging) stack's too (an extra tag of an image that keeps another of the three goes); untagged images, which staging pulls by digest, are not looked at. When the containers cannot be listed nothing is removed, and a `docker rmi` that fails is a `::warning::` in the run's log: neither fails the roll-out. A failed or rolled-back roll-out removes nothing.

## Rollback

**One command, to the version before.** After a bad release that is running, announce it like a deploy ([Deploys](#deploys), "Warn the players first"), then on the VPS, inside `tmux` (it can take over 20 minutes):

```
cd ~/web && sh rollout.sh rollback <sha of the bad release>
```

The database stays. It worked when it ends with `rolled back from <bad> to <older>`. A lost connection stops neither this command nor a deploy's roll-out: read how it ended in `~/web/rollout.log` (`tail -f` follows one that still runs), and after a cut-off (a reboot, Ctrl+C, `kill`) run the same command again. When it says `no rollback, nothing changed`, it also says why. When it names a lower or an unrecorded rollback level, go back only with the database copy (below, "A failed roll-out after a schema change"); otherwise deploy a version by tag. One exception: the version that ran just before the first one with a level (its line in `~/web/versions` has three fields) counts as level 1. When `SERVER_LEVEL` in `~/web/.env` is 1 and `Version` in `server/Server/Store.cs` is the same in both commits, keep the database and run `cd ~/web && sh rollout.sh <older sha> <natpt sha>` (the second and third field of that line). Before the next `server-*` tag or a "Re-run" of the bad release's job, revert or fix it on `main`. Check the "Rolling back to ..." notes below for a step the older version needs.

**The rollback level.** A pull request raises `deploy/rollback-level` (to one more than `main` has when it merges) when an older server must not run on the data the new one writes, and always with `Store.Version`. Change stored data in two releases: add in one, remove or reuse only after the release that stopped reading it runs on the live server.

A tag of a commit from before the command records no level and takes no lock: do not run `rollback` beside its deploy.

**By tag, to any older commit.** Check the older commit's [code scan](#code-scan-before-a-tag), then tag it (a commit of `main`) with the next version and push it: `git tag -a server-1.1.1 <older sha> -m "Roll back to server-1.0.0"`. The deploy rolls that commit out like any other (its image is rebuilt from the commit). It checks no rollback level. A tag is never moved or reused.

**Rolling back to a commit from before the `deploy` environment (#2243):** a tag push runs the tagged commit's own `deploy.yml`, and an older one does not name the environment. Once the repository-level `DEPLOY_*` secrets are deleted, such a run reads none, ends green with the "not set" notice and deploys nothing, and the next deploy's range of changes starts at that tag, which shipped nothing. Roll back to such a commit by hand, with the command at the end of this section. That needs the commit's images to still exist (the newest 20 pushes are kept); when they are gone, put the three repository-level secrets back for that one tag run and delete them again afterwards.

**Rolling back to an image from before the check-ins (#2398)**: mute the four [monitors](#monitoring) before the deploy. The older image sends none for the backup and does not know `check-in`, which the audit script sends through it, so all four would report a missed run. Unmute them after the roll-forward. When a failed deploy [rolls itself back](#deploys) to such an image, mute them then.

**Rolling back to an image from before self-starting daily streaks (#2521):** roll the website back with the server. Resumable streaks are kept but not offered, and players on a newer launcher whose streak is frozen must activate on the website.

**Rolling back to an image from before the bug bounty (#1560)** once the webhook is in use: the older server does not know `POST /hooks/github`, so it answers 404 (the Caddyfile is separate and still sends the path to it) and GitHub does not send a failed delivery again by itself. Every issue closed while the older image runs is unpaid until someone resends its delivery by hand from the webhook's "Recent Deliveries" (kept 3 days) after the roll-forward, or pays it with `admin bounty pay`. Payments already made stay (wallets, items), and the ledger (`bug_bounty`) and the record of paid issues (`bug_bounty_paid`) stay in the database for the roll-forward; the older server ignores both tables, and since `bug_bounty` has no foreign key a restore that changes an account's id still works on it. To avoid losing track, disable the webhook in the repository's settings before the rollback and note the issues closed meanwhile.

**Rolling back to an image from before the account locks:** the older server ignores `locked_accounts` (the schema number is unchanged) and reads a locked account's flag (`banned` 2) as a ban: the account stays out of most reads and its sign-in ends on the banned page (with no reason) instead of the locked one. It does not read `locked_accounts` at a sign-in or when it makes an account, so a locked Steam id with no account gets one and signs in, and its `admin ban` then `admin unban` of a locked account clears the flag (the account is then open to its owner and shown to everyone). While the flag stays, it treats the account as banned: its daily purge deletes the account's stored addresses after 14 days, and it still serves the account's photos to anyone with their link and lists its handle in the host bans and referral lists of the others. Its commands neither lock nor unlock: `admin lock --list` before the rollback says what is locked. Rolling forward re-applies every lock at start: each account of a locked Steam id gets the flag again, its sessions and game tokens are deleted and its board rows dropped (one line `locks: account <id> ...` each); the new server's `admin unlock-account` lifts a lock after that.

**Rolling back to an image from before the heartbeat mark (#2375):** nothing to do. The older server ignores the table `heartbeat_marks` (the schema number is unchanged), and a heartbeat sent again after a lost answer counts twice again, as before. A mark of an account it deletes is removed at the next start of a newer server.

**Rolling back to an image from before the event presents (#1977):** the older server ignores `present_hunts`, `present_pickups` and `present_prizes` (the schema number is unchanged), and the presents the new server paid stay in the wallets and inventories. It does not place presents in a connect and does not move the tables when a restore or a claim moves an account to another id (`Restorer.Adopt`). The tables have no foreign key, so such a move still works, but the account's present rows stay under its old id: the next start of the new server moves them to the account that owns the hunts now (the hunt is the expedition id, which the older server moved) and drops the rows whose hunts have no owner, so counts and gifts are kept.

**Rolling back to an image from before the operator holds (#1760):** the older server ignores `held_profiles`, `held_accounts` and `held_renames` (the schema number is unchanged). While it runs, **every hold is lifted**: a held profile's claims restore themselves again below 10,000, a held account is no longer watched or delayed, and a waiting rename request is never decided (the player's name stayed the old one). The first start of the new server also deleted the hand-written placeholder rows (state `held`) of `claims` and logged one line for each (`holds: placeholder claim of account <id> ...`); they come back only from the backup taken before that start, so keep the log lines and, to protect a profile again after a rollback, restore the placeholder from them or hold the profile once the new server is back. `admin hold --list` before the rollback says what is held.

**Rolling back to an image from before the hunt lines of held accounts (#1788):** the older server ignores the table `held_notes` and the columns `expeditions.held_reported` and `held_accounts.note_hold` (the schema number is unchanged). The hunts it starts post no `Held account hunt` line, neither then nor once the newer server is back (`admin hold --report` shows them; one still running at that start does); a line of a hunt from before the rollback that was still due is posted then. The notes of a hold the older server lifted are deleted at that start.

**Rolling back to an image from before the bundle shares (#1729):** the older server ignores `bundle_shares` and `bundle_share_payments` (the schema number is unchanged) and its sale of a copy works as before; the copies the back-fill gave a row sell back on it too. `bundle_share_payments` has no foreign key on purpose, so the older server's restore can give an account another id: the ledger rows stay under the old id, and the new server drops them at its next start (a payment the back-fill handled is then read again: its copies have rows, so it finds no run and ties nothing; only a copy sold meanwhile, plus a run of the same items, could be tied once more, which the preview shows). A bundle bought while the older server ran has no row for its copies, as before; the new server's back-fill cannot read it (only payments before `bundle_shares.since` are read), so it stays unsellable.

**Rolling back to an image from before the picture name list (#1876):** the older server ignores `photo_versions` (the schema number is unchanged) and reads the bucket for every name as before. Nothing is lost; the table stays. The lists live only in memory, so a newer server that starts after the rollback lists every account afresh and nothing is stale; the older one does not count its writes, which matters only if it writes while a newer server runs, and a deploy never does that.

**Rolling back to an image from before the referral payouts (#1558, #1561, #1568):** (a) once `extra_recruit_reward` or `extra_discord_reward` is in the `referral` block of `settings.json`, the older server does not know the keys and **stops at start** (the whole block is checked at start; the container restarts in a loop): remove both keys from `settings.json` before the rollback, and replace every `"bundles"` entry of a reward (in the `referral` block, in a `bug_bounty` level or in a `daily_links` entry) by its items, or remove it: the older server does not know that key either and stops at start the same way. (b) The schema number is the same, so the older server runs on this database without complaint, but it pays the welcome reward at the entry and leaves `referrals.welcome_ts` empty: after the roll-forward the next `pay-welcome --apply` would pay those recruits a second time. Before any `pay-welcome --apply`, mark the entries the older image paid: `docker compose exec -T server dotnet server.dll admin referral mark-welcome --since <ISO time the older image started, UTC>` lists each entry it would mark (account, handle, entry time) and the count, then the same with `--apply` (it writes one line to the log with the count). It marks only an entry that has no mark and whose recruit has a "Referral reward" wallet row written at the entry (the older server writes that row in the entry's own transaction, so its time is the entry's second or up to 5 seconds after it); an entry with no such row stays unmarked and is paid by `pay-welcome`, as intended. Then check that the `admin referral pay-welcome` dry run lists none of the entries that were paid. Better still: do not set `recruit_reward` until the deploy that brings the marker is settled ([server.md](server.md#referrals)).

**Rolling back to an image from before the same-device and held referral rules (#1954):** the older server ignores `referrals.same_device` (the schema number is unchanged), has no same-device rule and pays held recruiters. At its next check of a recruiter it counts the recruits the newer server left uncounted for those reasons (up to `weekly_cap`) and pays the steps they reach; its `admin referral pay-qualified --apply` pays held recruiters too. Those payments stay. A recruit the older image qualified has no stored answer: after rolling forward he is judged at his next check from the device keys that exist then. A newer server again keeps what was counted and paid meanwhile.

**Rolling back to an image from before the public photo links (#1573):** the older server ignores `photo_counter` and the plain display links (it answers them 401 signed out, as before), and nothing is lost. One narrow case: if a photo was deleted while the new server ran (the newest id of all), a photo is uploaded on the older server (it reuses that id and so that name) and the new server is deployed again, the deleted photo's old public link opens the new photo; the new server never hands the id out again, so this needs the rollback in between.

**Rolling back to an image from before the network logs (#1613):** the older server does not know the `country`, `ip`, `asn` and `max_gap` columns of `expeditions` and ignores them (the schema number is unchanged), but it never clears `ip`: while it runs, the 14-day limit lapses and the addresses already stored stay. Once, at the rollback, clear them all (the older server writes none, so nothing newer is lost). Stop the two services that open the database (`server-warm` only reads the file and can stay up), run the `UPDATE` in a throwaway container with the data volume (`web_serverdata`: the project name `web` and the compose volume `serverdata`), run it as the server's own user (`--user 1654`, the `APP_UID` of the `aspnet` base image that `server/Dockerfile` uses and that owns `/data`) so that no file the server cannot write is left behind, close the connection (`c.close()`: SQLite then replays and removes the `-wal` and `-shm` files itself; never delete them), and start again:

```
cd ~/web && docker compose stop server server-backup
docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; c = sqlite3.connect('/data/state.db'); print(c.execute('UPDATE expeditions SET ip = NULL WHERE ip IS NOT NULL').rowcount, 'addresses cleared'); c.commit(); c.close()"
docker compose up -d
```

The daily copies in `/backups` made while the newer server ran still hold addresses ([Backups](#backups)). Or roll forward again, which clears them by the 13-day rule; the older server also does not read `X-Client-ASN`.

**Rolling back to an image from before the session guard (#1761):** the older server ignores the table `read_days` and the session columns `kind`, `label`, `browser`, `lang`, `launcher`, `created_ts` and `last_ts` (the schema number is unchanged), and with them the session guard and the read caps of a day. While it runs, `read_days` is never purged, and an account's deletion or a restore's adoption leaves its rows under the old id. It also purges expired cookie sessions only at its start, so a session that ends during the rollback would keep its browser, language and use times. Before a rollback that is meant to last, clear both (`docker compose stop server server-backup`, then `DELETE FROM read_days; UPDATE web_sessions SET label = NULL, browser = NULL, lang = NULL, created_ts = NULL, last_ts = NULL` in `/data/state.db` with the one-line `docker run` above): every session stays signed in, and after a roll forward each one's browser is noted again at its next use. After a roll forward, drop the rows of accounts that are gone: `DELETE FROM read_days WHERE account_id NOT IN (SELECT id FROM accounts)` (the new server purges the old days within the hour). The daily copies in `/backups` keep what they held until they are replaced ([Backups](#backups)).

**Rolling back to an image from before the device key (#1761):** the older server ignores the table `devices` and the session columns `key_jkt`, `key_kind` and `rekey_ts` (the schema number is unchanged): its sessions work unbound, it does not know the launcher's `/auth/device/*` (any answer but a proof), and the launcher then sends no proof (nothing breaks; rule E and the 🔑 and 👥 alerts are gone with it). While it runs, `devices` is never purged, and an account's deletion or a restore's adoption leaves its rows under the old id. Before a rollback that is meant to last, clear them (`docker compose stop server server-backup`, then `DELETE FROM devices; UPDATE web_sessions SET key_jkt = NULL, key_kind = NULL, rekey_ts = NULL` in `/data/state.db` with the one-line `docker run` above). After a roll forward without that clean-up, drop the rows of accounts that are gone: `DELETE FROM devices WHERE account_id NOT IN (SELECT id FROM accounts)` (the new server purges keys unused for 90 days within the hour). `session_bind: off` in `settings.json` turns the device key off without a rollback.

**Rolling back to an image from before the evidence archive (#1792):** the older server has no schema barrier against it (the schema number is unchanged), ignores the folder `evidence/` and does not write one: the zips already there stay on the volume untouched, the older command line has no `admin evidence` to list or delete them, and an account deleted while held or banned during the rollback leaves no archive (its live data is gone, and a roll-forward cannot recreate it). Rolling back to before #1791 (PR #1796) also takes protection away, exactly: the addresses of a **held-only** account (`account_ips` and the hunts' addresses) are purged by age again, while those of banned and locked accounts were already protected before #1796; the problem reports (`reports/<id>/`) and crash reports of **banned and held** accounts are purged by age again (the older server purges expired `reports/` at start), while a **locked-only** account's reports were never protected. What the older server purges is gone, and a roll-forward does not recreate it. Before starting the older server, preserve the `reports/<id>/` directories of every held and banned account (the crash reports are rows of `state.db`: the [backup](#backups) holds them) ([server.md](server/restore.md#what-a-delete-keeps)).

**Rolling back to an image from before the in-game avatar (#1782):** the older server does not know the in-game picture (`photos/<account id>/avatar-game-<photo id>.jpg`) or the marker `avatar-reset`; the schema is unchanged and nothing is lost. An account whose avatar is its in-game picture has no picture on the website and the launcher's pages (the older `AvatarUrl` knows only the imported one and the listed avatars), the settings page has none selected, and `/photos/<account id>/avatar-game-<photo id>.jpg` answers 401 signed out on the website's host and counts in a signed-in reader's picture limit. The connect reply keeps the stored game-host link, so a direct-mode viewer sees the empty square of #1162 again. New look-at-self pictures are not adopted while it runs, the older `admin avatars` sweep ignores `avatar-reset` (it can fetch the upload of a reset account again), and there is no `admin avatar reset` or `admin avatars --from-game`. The privacy rule of the newer server (the in-game picture is served to others only while it is the avatar) does not hold on the older one: its game host serves any `avatar-game-*` file that exists without asking whether it is the account's avatar, and its website host serves it to any signed-in viewer, so a picture that a player hid by switching to a listed avatar is open again at its old link while the older server runs (it is meant to stay hidden). Before a rollback that is meant to last, an operator who needs those pictures closed deletes the `avatar-game-*` files of the accounts that are not on one (the account row says: `avatar_url` not ending in its own `avatar-game-<n>.jpg`); a deleted file is gone (the player takes a new picture after the roll-forward), which is the only thing this paragraph can cost. After the roll-forward the in-game files and the markers are used again, and `--from-game` skips an account that has an in-game picture already.

**Rolling back to an image from before the stored content reports (#2138):** the older server ignores the table `species_reports` and the row 2138 of `schema_marks` (the schema number is unchanged) and keeps the reports in memory again: after its start, running games get the plain looks until they are started again. Rows it leaves behind are dropped by the next newer server's purge. Back on the newer server, a launch whose report the older one took has none in the database, so it gets the plain looks, and no event on the event's reserves in a new hunt, until the game is started again.

**Rolling back to an image from before the special rewards (#1518):** the older server keeps `hard` and `hard_paid` in the daily missions' rows and pays no special reward. The Hard days done on it are not counted into a running streak, and the next start of the newer server does not mark them again (the mark is made once). After the next deploy, read the payments still due again, and once more 16 days later: a step the server passed over is listed only after the account's next Hard day ([Hard days from before the special rewards](#hard-days-backpay)). A restore made on the older server drops `hard_paid`: the newer server pays that account its steps again, from 1.

<a id="hard-days-backpay"></a>**Hard days from before the special rewards (#1518):** the server's first start with them sets `hard_paid` to the Hard days an account had completed and pays none of those; the operator pays them, after that deploy, with the server running. Nothing has to be saved before it: what is due is the em$ of the steps up to `hard_paid` (the item and trophy steps left out) less the `Daily mission special reward` payments and the operator's `admin em` payments made since that first start, so a second reading lists only what is still unpaid. Any other `admin em` payment to a listed account counts as this payment from the newer server's first start on, not from your first reading: so pay the list soon after the deploy, and give those accounts no other em$ adjustment before that. Before your first payment the line `counted as already paid by hand:` must say `nothing`. If it names accounts then, that em$ was for something else: copy that `{…}` into `other_em` in the script, look again, and pay the list. Take it from that first look only (later the line counts your own payments too), and keep it in the script for every later look. Steps a server passed over after a rollback are listed once it has paid a step above them. In a private folder, save the script below as `due.py`, define `P() { docker run --rm -i --user 1654 -v web_serverdata:/data python:3.12-alpine python "$@"; }`, look with `P - < due.py` (it only reads; `account em$` per line) and pay (safe to repeat, also after it broke off):

```sh
P - < due.py | while read -r id em; do
  (cd ~/web && docker compose exec -T server dotnet server.dll admin em "$em" --account "$id" </dev/null)
done
```

```python
import sqlite3, sys
c = sqlite3.connect('file:/data/state.db?mode=ro', uri=True)
mark = c.execute('SELECT ts FROM schema_marks WHERE version = 1518').fetchone()
if mark is None:
    sys.exit('the server with the special rewards has not started on this database')
other = (5, 6, 10, 11, 12, 15, 20, 21, 23, 29, 30)  # the item and trophy steps
other_em = {}  # em$ given by hand for something else since that start: the named line of the first look
rows = c.execute("""SELECT d.account_id, json_extract(d.body, '$.hard_paid'),
    (SELECT COALESCE(SUM(w.amount), 0) FROM wallet_log w WHERE w.account_id = d.account_id AND w.currency = 'em' AND (w.summary = 'Daily mission special reward'
        OR (w.summary = 'Adjustment by the operator.' AND w.amount > 0 AND w.ts >= ?)))
    FROM daily_missions d WHERE json_extract(d.body, '$.hard_paid') > 0 ORDER BY d.account_id""", mark)
due = [(account, 50 * sum(n not in other for n in range(1, min(step, 30) + 1)) - int(paid - other_em.get(account, 0))) for account, step, paid in rows]
due = [(account, em) for account, em in due if em > 0]
for account, em in due:
    print(account, em)
print(f'{len(due)} accounts, {sum(em for _, em in due)} em$ still due', file=sys.stderr)
hand = c.execute("""SELECT w.account_id, SUM(w.amount) FROM wallet_log w JOIN daily_missions d ON d.account_id = w.account_id WHERE json_extract(d.body, '$.hard_paid') > 0
    AND w.currency = 'em' AND w.summary = 'Adjustment by the operator.' AND w.amount > 0 AND w.ts >= ? GROUP BY w.account_id""", mark).fetchall()
print('counted as already paid by hand:', dict(hand) or 'nothing', file=sys.stderr)
```

**Rolling back to an image from before the IP bans (#1758):** the older server ignores the tables `account_ips` and `banned_ips` (the schema number is unchanged), but it never purges `account_ips`, deletes an account's rows, enforces a ban or removes a Cloudflare rule. While it runs, the addresses of every account pile up past 14 days, and the bans are not enforced in the server; the Cloudflare rules stay live. A deploy that rolls itself back ([Deploys](#deploys)) does the same: after it, run the clean-up below (the older server is running; stop it first). Before a rollback that is meant to last, clear the addresses (`docker compose stop server server-backup`, then `DELETE FROM account_ips` in `/data/state.db` with the one-line `docker run` above, `account_ips` in place of the `expeditions` update; the bans in `banned_ips` stay for the roll forward) and decide about the rules: `admin ban-ip --list` (run on the newer image) says which bans have one, the Cloudflare dashboard's IP Access Rules (notes `server ban`) lists them, and an unwanted rule is deleted there or by `admin unban-ip` while the newer server still runs (it removes the rule within seconds; `admin ban-ip --list` shows when it is gone) before the rollback. After rolling forward again, `admin ban-ip --sync` makes the running server reconcile the rules with the bans at its next pass (the first pass after a start does it anyway): it makes a rule again that was deleted by hand (the row's stored id is not trusted, the rules are read from Cloudflare by their range) and deletes the rules of ours that no ban names. A backup copy or a restored database holds the rows it had when it was made, the addresses of every deleted account kept for a ban among them: the first purge of the newer server clears what is over 14 days. **Before a server starts on a restored database, do the check of [Restore for real](#restore-ip-bans)**: read the restored bans, compare them with the dashboard's IP Access Rules, ban again the ones made since the copy and lift again the ones lifted since, with the server stopped, or start with the Cloudflare settings taken out; the first pass after a start and every `admin ban-ip --sync` delete the rules the database does not name.

**Rolling back to an image from before backups in R2 (#1867):** the older server's `backup` takes `<folder> [keep]` only, so the loop of the new `compose.yml` runs `backup /backups 7 --offsite` and, when that exits 1 (the older image's refusal of a flag it does not know), `backup /backups 7` without it, so an older image falls back to the plain 7-copy rotation by itself, with no change of `compose.yml` and no copy lost (an image-only rollback, the deploy's own and `rollout.sh` by hand, keeps the new `compose.yml`). The older server ignores the `backup_store` block: nothing is uploaded, the bucket keeps its copies until the lifecycle rule expires them, and only the 2 daily copies the volume holds are there until the older rotation has made 7 again.

**Rolling back to an image from before the picture store (#1843):** the older server ignores the `photo_store` block and reads the local folder only, so a picture made since the switch to the bucket, and every picture after `--delete-local`, answers 404 on it, and an account deleted on it leaves its objects in the bucket. Pull them back before the rollback, with the newer image, which is the only one that has `admin photos-move --pull`: [Rolling back the picture store](#rolling-back-the-picture-store) has the order and the disk room it needs. A deploy that rolls itself back to such an image ([Deploys](#deploys)) is the same case: pull afterwards, with the newer image running again.

**Rolling back to an image from before the share link's harvest card (#1962):** the older server ignores `accounts.card_token` (the schema number is unchanged). The drawn copies are in a folder of their own per account, `photos/-<account id>/` (the local disk's `<data_dir>/photos/-<account id>/`), which no route of the older server opens: it looks a stored name up in the account's own folder, never one that starts with `-`, and its name list, its `admin photos-move` and its evidence archive do not list it. So the rollback, automatic (`deploy/rollout.sh`) or by hand, serves no copy and needs no step before it. It does not delete them either: its picture deletes and restores leave the copies of those pictures behind, and an account it deletes keeps its copy folder; they are unreachable and cost storage only. After the next upgrade, `docker compose exec -T server dotnet server.dll admin card-copies` replaces the card token of every account (`--account <id or handle>`: one; an id also for an account that is gone, whose folder a deletion left) and deletes the copies, so the next share link draws its card again. A **database restore** needs `admin card-copies` (every account, and every card folder the store has, also the ones of accounts the restored database does not know) **before the server takes traffic again**: the bucket is not rolled back with the database, and a restored database can hand out a picture id or a token again that the bucket already has a copy of, drawn from other facts or another picture (a picture's stored name follows from its account and id), which a link would then serve. The same command settles the message `the card copies of account N were not removed` of a command that changed kills (`admin rescore`, `admin ethics --apply`, `admin mp-harvests --apply`), of a restore or an adoption: the copies it names are asked for by nobody and cost storage only.

**Rolling back to an image from before the judging context (#1965):** the older server ignores the table `hit_context` and the column `kills.context` (the schema number is unchanged), writes neither and judges, scores and pays as before: nothing a player sees depends on them. Two things it does not do: deleting an account on it leaves that account's `hit_context` rows (nothing reads them), and `admin mp-harvests` on it moves a harvest and keeps the `kills.context` that names the harvester's hits, wallet row and missions. On the return to a newer image, remove the orphans with `DELETE FROM hit_context WHERE account_id NOT IN (SELECT id FROM accounts)`, and for a harvest moved while on the older image clear `UPDATE kills SET context = NULL WHERE account_id = <shooter> AND kill_id = <kill>` (the kills that run moved). Kills and hits made while it ran have no context.

**Rolling back to an image from before the harvester's mission objectives (#2000):** the older server ignores the columns `events.hand` and `expeditions.hand` (the schema number is unchanged) and judges multiplayer harvests by the rule before ([server.md](server/multiplayer.md#multiplayer), "Before this rule"): live, a pick counts for the shooter's objectives whose title does not ask for a harvest, the harvester gets only his `Harvest ...` objectives, and a single-player mission counts what is done in a session. Its start (a new build id) checks the missions again from the stored events: it finishes the shooter's open `Kill`, `Take` and `Shoot` objectives that an animal picked up since the deploy meets, and pays a mission that completes, although the harvester already has the same objective, so that animal counts twice; it also finishes single-player objectives met in a session since the deploy. Before rolling back, see what that would be: run the older image's `admin missions-recheck` (dry run) on a copy of the database ([admin commands](#admin-commands-on-the-vps)); prefer a fix forward if it lists objectives. Upgrading again: the events the older server stored have no `hand` and keep the rule they were counted under, so what it finished from them is neither reopened nor flagged; but the objectives its start check finished from events this server stored (picks, session events) are listed `unmet` by the audit, and `missions-rollback --apply` reopens them (which takes the double count back).

**Rolling back to an image from before the mission areas (#2122):** the older server ignores `mission_areas.json`: a `place` objective is met only where the game says the player entered, as before, and its start takes nothing away that a shape confirmed. **Don't run `admin missions-rollback --apply` on it**: it knows no shapes, so it reopens what only a shape confirmed, and the next start of a newer image with the file finishes and pays those objectives again.

**Rolling back to an image from before the harvest checks (#1975):** the older server ignores the settings `harvest_checks`, `harvest_bounds` and `write_limits` and the table `harvest_flags` (created at every start, the schema number is unchanged): a flagged harvest counts on every board again, and nothing caps the write routes. The automatic rollback after a failed start is safe (no harvest was flagged yet). A later rollback by hand needs care: on the older image, a restore that adopts an account with a flag fails (`FOREIGN KEY constraint failed`), and `admin mp-harvests` leaves a moved harvest's flag on its harvester. Before such an adoption or move on the older image, stop the server and delete that account's rows: `DELETE FROM harvest_flags WHERE account_id = <account>` (the flags are lost; a later deploy of the newer image checks new harvests only).

**Boards filtered by decisions (#2254):** the first start in `enforce` (and a start that leaves it) fills the boards again from every account's data before it serves; a database with no stored decision shows what it showed before. An older image ignores the decisions on every page: its own start fills the boards from all harvests, so everything left out is back until a newer image starts again and fills them once more.

**Rolling back to an image from before the anti-cheat decisions (#2253):** the older server ignores `expeditions.shadowed` and `shadowed_at` and the tables `solo_players`, `brought_harvests`, `brought_decisions` and `decision_deletions` (added at every start, the schema number is unchanged): it stores no decision, purges none of them and keeps what is stored. An account it deletes leaves its hashes and its own brought rows behind, a restore of it that changes a user id leaves the rows under the old one, and its `admin mp-harvests` moves a harvest without its row. The next start of a newer server moves the rows of a renumbered account to the hunt's owner and drops those whose harvest is gone, among them a row of a harvest moved meanwhile: that harvest has no row and no mark any more. Its hourly purge takes the hashes no account has as deleted from then on. An account deleted by the older server whose player signed in again before that purge is not told apart: its hashes stay as long as the new account.

**Rolling back to an image from before the add-on animals (#2284):** the older server ignores the `addons` key of settings.json, the columns `accounts.addons_off` and `expeditions.addons` and the table `addon_reports`, all kept for the next upgrade (the schema number is unchanged). It sends no add-on species in a new connect, also to a hunt that began with one, and serves a mounted wolverine to every game again, also to one whose content cannot load it. The skill rows of the two species stay, so its skill lists are two entries longer (the game reads them by species id).

**Rolling back to an image from before the content sign-in (#2442):** the older server ignores `content_sign_in`, so **the content packages are public again while it runs**, also with the setting `true`. It ignores the table `content_days` (the schema number is unchanged) and counts nothing. Nothing else needs doing: after the roll-forward the setting is in force again and the stored counts are still there.

**Rolling back to an image from before the carcass rule (#2175):** the older server knows no carcass. A stored one stays out of its missions, boards and competitions, because its harvest, spot and clue events have a row in `harvest_flags` (state `carcass`), which every server since the harvest checks (#1975) obeys; its `admin harvest-flags` lists those rows: **don't `--clear` or `--void` them**. A carcass picked up, spotted or tracked *during* the rollback has no row, so the older server counts it as any animal: in the hunt statistics, the hunterscore and the achievements, and in a mission or daily mission it meets. After rolling forward again, run `admin carcasses` and then `admin carcasses --apply` ([A picked-up carcass](server.md#a-picked-up-carcass-2175)): it takes off the statistics, achievement counters and hunterscore what the new pick-ups added, and what the older server counted again of the stored carcasses in a hunt it closed. `admin carcasses` must run after **every** such roll forward: no start does it. An earned achievement time, a finished mission and a paid reward stay.

**Rolling back to an image from before the background delete (#2502):** the older server deletes nothing still ordered; rolling forward goes on with it. Before the rollback, list the open orders: `SELECT account_id, datetime(ts, 'unixepoch') FROM account_deletions;`. Going back below this version: approve no waiting backup of an account that is being deleted. Do not `admin ban` and then `admin unban` one (it is open until the newer server starts), nor `admin revoke --delete` one (its addresses are kept, as for a ban).

**Rolling back to an image from before the easier Christmas dailies (#2561):** the translated [mission texts](server.md#mission-texts) on the data volume stay as they are, so keep the previous `<lang>.mt.json` files when you upload the new ones, and put them back before the older server starts (it reads them at its start). Else players in the other languages read the new targets while it judges the old ones; after a deploy that [rolled itself back](#deploys), put them back and restart the server. An account without the event's content that has daily 2128 or 2133 open also keeps it on the older server until the UTC day ends, and an open spot step then asks for a coat its game does not show.

A deploy whose server fails rolls itself back, unless the new server already migrated the database, the release has a higher rollback level, or the version before was not healthy (below; [Deploys](#deploys)). For a rollback that cannot wait for a run, the running versions are the `WEB_TAG`, `SERVER_TAG` and `NATPT_TAG` lines of `~/web/.env`, and the newest 20 pushed shas of each package stay in GHCR ([below](#rollback), `ghcr-retention`); find an older one in the list of `deploy` runs on GitHub, on the package page, or with `docker images` on the VPS. Then:

```
ssh deploy@<vps> "cd web && sh rollout.sh <older sha> <natpt sha>"
```

This form checks no rollback level: compare the levels first (`~/web/versions`, fourth column; the running version's is `SERVER_LEVEL` in `~/web/.env`, and a release that was only slow is not listed in `versions`), and never use it to put an older server on data that a newer level wrote.

`<natpt sha>` is `git log -1 --format=%H <older sha> -- server/natpt` (the punch-through image's tag is that commit, [Deploys](#deploys)). That tag exists only if a deploy after this scheme pushed it: when `docker compose pull` cannot find it (a commit deployed before it), pass `<older sha>` as the second argument too, a tag every earlier deploy pushed; or, when `server/natpt` did not change in between, the running one (the `NATPT_TAG` line of `~/web/.env`). The next deploy sets the tags again.

After running a server image from before #1308 on the data (a rollback past it), delete the start passes' marker before the next deploy: `docker compose exec -T server rm -f /data/passes.stamp` (the server must be up; or `docker compose run --rm --no-deps --entrypoint rm server /data/passes.stamp`). That image runs its own passes and never writes the marker, so it would still name the build that ran before the rollback, and the same build rolled out again would skip passes it needs ([server.md](server.md#the-start-passes)). A rollback between two images from after #1308 needs nothing: their builds differ, so each runs the passes.

Only the newest 20 deploy images of each package stay in GHCR (`ghcr-retention`, weekly, plus `latest`, `staging` and `buildcache`): a rollback past that is rebuilt by tagging the old commit as above.

**Rolling back past the `Caddyfile` that trusts Cloudflare's ranges (#1758).** An image-only rollback (the deploy's own, which puts the previous tags back, or `rollout.sh <older sha> <natpt sha>` above) keeps the new `Caddyfile` and the edited `sites/`: nothing to undo in Caddy. The older server then lacks the checks of a banned address on tokens and running sessions; no schema is converted. A full rollback by tagging an older commit copies that commit's `Caddyfile` (no `trusted_proxies`) and reloads Caddy, but never touches `sites/`: a site that sends `{client_ip}` would then send the Cloudflare edge's address for every visitor. Put the old pair back **together**, before you push the older tag, and load it with one reload: an old site under the new global block is not safe (an old site that relied on Caddy discarding a visitor's `X-Forwarded-Host` would pass it through from a trusted peer), nor is the new site under the old block. In `~/web`: `cp Caddyfile.before Caddyfile` (in place: the container mounts the file), `cp -a sites.before/. sites/` (remove a site file added since), `docker compose exec caddy caddy validate --config /etc/caddy/Caddyfile`, and when it passes `docker compose exec caddy caddy reload --config /etc/caddy/Caddyfile`. Then push the older tag: the deploy copies the older commit's `Caddyfile` (the file saved as `Caddyfile.before` when it is the version that ran before) and reloads again, which changes nothing. When the tag is of another commit than the one that ran before the deploy, use that commit's `deploy/Caddyfile` instead of `Caddyfile.before`, and check the sites against it. A rollback by hand does the same: both files back together, one validate and one reload.

A deploy that changes the database schema migrates it at the server's first start, and the older server refuses a newer schema: before such a deploy, take the pre-deploy copy ([Backups](#backups)), since rolling back then means restoring that copy. Take the same copy before every deploy that raises `deploy/rollback-level`, also with the same schema number: the older images must not start on what the new server wrote. The first start of the server that brings the ownership limits (schema 38) also removes, from the inventories, the copies of an item over its limit and records them (the pass at start, once, [server.md](server.md#the-pass-at-start)): neither the server nor the deploy script takes a backup, so the pre-deploy copy is a manual step of the operator, and that copy is the one to restore from.

**A failed roll-out after a schema change.** The deploy never puts the previous images back on a database the new server migrated (its `::error::` says "NOT in place"): the new tags stay in `.env`. The same holds for a release that only raised the rollback level (the schema number is the same) when the run says "nothing is put back": the older images must not start on its data without the pre-deploy copy. On the VPS, in `~/web`, find why the new server does not start, start it again once that is fixed, and reload Caddy:

```
docker compose ps && docker compose logs --tail 100 server
docker compose up -d && docker compose exec -T caddy caddy reload --config /etc/caddy/Caddyfile
```

Going back to the previous images instead means putting the previous tags back in `.env` first (the `WEB_TAG`, `SERVER_TAG` and `NATPT_TAG` lines, by hand; remove the `SERVER_LEVEL` line), then restoring the pre-deploy copy ([Backups](#backups), "The copy before a deploy"), whose last step starts the stack on those tags; never the previous tags alone, which leave the old server restarting in a loop.

## The community server

**Routing** (`deploy/Caddyfile`, one domain `<domain>`, in this order):

| Request | Goes to |
|---|---|
| carries the header `X-Game-Host` (every request of a player's local forwarder, for every game host name, the signup host included) | `server:8080`, header kept |
| path `/auth/*`, `/account/*`, `/discord/*`, `/hooks/github`, `/hunters`, `/hunters/*`, `/catalog/*`, `/photos/*`, `/stats/*`, `/news`, `/news/*`, `/content/*` or `/maintenance` (the `@server_paths` matcher, the one place to change the production site's website-facing paths: the staging site has a copy of it, of `@server_boards` and of `@game` in `deploy/sites/staging.caddy.example`, which `ci` compares line by line, so a change goes into both files, [Staging](#staging)): sign-in, the two addresses of [Discord Linked Roles](#discord-linked-roles), the repository's `issues` webhook of the [bug bounty](server.md#bug-bounty) (`/hooks/github`, signed), the player's own data (cookie and `X-Requested-With` or a same-origin `Origin` on every write), the public profiles and board, the store's catalogue, the gallery's pictures, the online counts, the news feed and its pictures, the announced downtime. The website's server reaches them over `SERVER_URL`, the launcher and the backup tool on the public domain | `server:8080`, `X-Game-Host` removed |
| path `/leaderboards/*` whose `Accept` does not name `text/html` (the `@server_boards` matcher): the minigame boards and the species boards by season, which the launcher reads. A browser's page load of the same path (`/leaderboards/lanebandit` is also a page of the website) carries `Accept: text/html` and stays the website's, as does `/leaderboards` itself | `server:8080`, `X-Game-Host` removed |
| anything else | `web:8080`, `X-Game-Host` removed |

The game's direct host `play.<domain>` is a second site ([The game's direct host](#the-games-direct-host)): every request goes to `server:8080` with its own `Host`, `X-Game-Host` removed, and without `encode` (Cloudflare already compresses a reply for a client that asks; a compressed reply comes without `Content-Length`, and the game reads a reply to its end without needing it).

The server believes `X-Game-Host` only from `trusted_proxies`, so a client cannot choose a game host except through Caddy, and only Caddy's and the website's addresses are listed (the website sends no such header). The server builds its sign-in links as `https://` plus the request's `Host`, which Caddy passes on unchanged, and the website forwards the browser's `Host` in its server-side calls (`SERVER_URL=http://server:8080`, set in compose).

**What the operator puts on the VPS**, in `SERVER_DIR` (default `~/server/`, in `.env`; mounted read-only at `/srv`), never committed:

```
settings.json     from server/Server/settings.example.json, with the real values (below)
install/          from the operator's own copy of the game: a trimmed archive pair and two JSON files are enough (below)
recordings/       the old HAR recordings: no longer read; the source of the one-off conversion below, then deleted (`rm -r ~/server/recordings`)
mirror/           the saved static pages (server.md)
images/           the slot pictures (images.md), mounted read-only in `web`; the game's avatars `avatar-<id>.png` too (server.md#avatars), and the stock copies `avatars/256/<id>.png`
avatar-uploads/   optional: the saved thumbnails of the players' uploaded avatars, `242/<uid>.jpg` (server.md, `avatar_uploads_dir`); `/srv` already holds it, no mount to add
```

A start line `mirror: WARNING …` is about pictures in `mirror/`. Files under "no picture or unreadable" (often an HTML page saved for a picture the original site had dropped) are not served: replace each with the real picture, or delete it. Pictures "of another type than the name says" are still served (except an uploaded avatar and the grey one, which go out only as a real JPEG while `images_dir` has the default avatar's picture to send instead); put a picture of the name's type there when convenient (do not rename the file: its name is the address it answers). "Folder(s) unreadable" means the server may not read them: fix the permissions. A replaced file is served at once, without a restart ([server.md](server.md#mirror-pictures)).

`install/` need not be a full copy of the install folder: one archive pair that holds the entries the server reads ([server.md](server.md#run-it), `install_dir`), with `game/json_connect_results.json` and `game/json_inventory.json`, is enough; what such a pair lacks must then be in `mirror/`. A self-hoster points `install_dir` at the folder of his own licensed copy of the game. The server then answers pictures, map tiles, fonts and page texts from it ([current-build.md](server/current-build.md#install-fallback)). He needs no page program in `mirror/` (`/client`, `client.js`, `libs.js`, `client.css`, `libs.css`): without one the in-game pages are the previous page of his install, with this server's own lodge pages; what differs is listed in [current-build.md](server/current-build.md#previous-page). He still lacks the [data files](#data-files-of-the-community-server), the pictures his install does not hold (award, mission and avatar pictures, and some item and dog skill pictures) and the species names by which a non-English trophy shot is matched, which the server reads from the mirror's locale scripts only ([server.md](server.md#local-trophy-shots)).

`images/` may be empty: every picture is then its labelled box, and the game's avatars are a miss (a broken picture in the game). The game's avatars are the files `avatar-<id>.png` of the avatar list (the same ones the website draws): the server reads them from `images/` (and, for an id with no such file, the stock copy `images/avatars/256/<id>.png`; the `images_dir` setting, default `images`, next to `settings.json`) at each request, with no restart; `web` reads the folder at start, so restart it after a change. Create it as `deploy` before the first deploy that mounts it, else compose creates it as root and the copy below fails. The pictures are copied from the operator's PC:

```
ssh deploy@<vps> "mkdir -p '<server dir>/images' && find '<server dir>/images' -mindepth 1 -maxdepth 1 -type f -delete"
tar -C <pictures folder> -cf - . | ssh deploy@<vps> "tar -C '<server dir>/images' -xf -"
ssh deploy@<vps> "cd ~/web && docker compose restart web"
```

`settings.json` for this stack, relative paths being relative to the file:

- `web_host`: the website's public domain, `<domain>` (`SITE_DOMAIN`). The server and the website share it: the website forwards the browser's `Host`, and the server's cookies and Steam return links are made for it.
- the other host keys: `game_web_host` (required) and the rest, the game's real host names; a key left out is a placeholder ([server.md](server.md#run-it)).
- `install_dir`: `install`; `data_dir`: `/data` (the volume, which also holds the [data files](#data-files-of-the-community-server)); `mirror_dir`, `images_dir` as in the folder above. A `recordings_dir` left in the file is ignored by the current server and can be deleted, with the `recordings/` folder.
- `listeners`: `[{ "address": "0.0.0.0", "port": 8080 }]`: plain HTTP, no `cert`, no `admin`; a second entry, `{ "address": "127.0.0.1", "port": 8081, "admin": true }` for the commands that run inside the server ([Admin listener](#admin-listener); the admin API is for a person at the machine and is never behind the proxy).
  The admin commands that matter on the VPS are therefore command-line ones, run in the running container, e.g. `cd ~/web && docker compose exec -T server dotnet server.dll admin rescore --account <id> --kill <kill id>` (a dry run; `--apply` writes: take a [backup](#backups) first; [server.md](server.md#admin-api)).
  <a id="admin-commands-on-the-vps"></a>**Which admin commands are safe on the running server** (#1199): an admin command opens a database of the server's own schema as it is, with no schema step and none of the start's writing passes, and a dry run reads in a deferred transaction, so none of these holds the write lock a player's request waits for ([server.md](server.md#admin-commands-lock)). On a database that lacks something this server adds (the server has not started on it yet), a command stops and says to run `admin migrate` with the server stopped: that runs the schema step alone and starts nothing else ([Restore for real](#backups) has it for a restored copy). The exception is an `--apply` of the server-stopped list below (not those of `backfill-bundle-shares`, `restore-stats`, `restore-skills`, `renumber-lodge` and `empty-hunts`): it migrates the database as a start does, so never run it beside the server.
  - Safe in the running container (`docker compose exec -T server dotnet server.dll admin ...`): every dry run (without `--apply`) of `missions-rollback`, `missions-recheck`, `missions-backfill`, `mp-harvests`, `used-up-stacks`, `empty-ammo`, `event-prizes`, `mission-rewards`, `backfill-lodges`, `ammo-fit`, `restore-repair`, `backfill-bundle-shares`, `weapon-skills`, `mark-restored`, `rescore`, `ethics`, `body-fix`, `faces`, `backfill-rewards`, `referral pay-qualified`, `referral pay-welcome`, `referral mark-welcome` and `bounty pay` (the dry run is the command without `--apply`); `missions-audit`, `missions-stuck`, `ethics list`, `referral list`, `bounty list`, `traffic`, `kill`, `player-ref` and `ban-ip --list` (they only read); the dry runs of `restore-stats`, `restore-skills`, `renumber-lodge` and `shot-names` (they open the existing database read-only: no write lock, nothing created or migrated); `admin mission-weapons` and `admin weapon-families`, which work in a scratch folder and never touch the live database; the top-level `coverage` (not an `admin` command), which opens only scratch databases; and the writes of one account or one row (`item`, `em`, `gm`, `ban`, `unban`, `message`, `maintenance`, `mark-restored --account <id> --from <guid> --to <guid> --apply`, `rescore --account <id> --apply`, a `news` post), after a [backup](#backups) when they change player data.
  - <a id="backfill-bundle-shares-runbook"></a>`backfill-bundle-shares` (#1729, [server.md](server.md#backfill-bundle-shares); once, after the release that brings the rule), in this order: (1) deploy the server version and wait for its start (it makes `bundle_shares.since`; a dry run before it is refused); (2) dry run in the running container, `docker compose exec -T server dotnet server.dll admin backfill-bundle-shares > dry.txt`: nothing is written, and every payment it leaves has a `skipped` line with its reason; (3) compare its total line with the rehearsal in the release's pull request (`payments`, `copies`, the `em` and `gm` shares and `doubtful` about the same: play since the copy adds a few payments) and check that for every payment the shares add up to at most `paid`; **abort** (do not stop the server; read the lines) when `doubtful` or the shares differ from the rehearsal by more than the play since can explain; **accepted residual risk (maintainer's decision, #1729):** a free grant or reward of the same items that left no wallet row can be the only complete run when the paid copy of an item was used up; the command then ties the free copy (sellable for 40 % of its share) and the paid one stays unsellable. The preview cannot tell these apart, so read every tied payment (account, guids, items) and note each account whose history shows a grant of those items; (4) stop the server, `docker compose stop server`, and take the backup **after** that, into a folder the daily copy never writes: `docker compose exec -T server-backup dotnet server.dll backup /backups/before-1729 1` (it prints `backup: /backups/before-1729/state-<yyyymmdd>.db`; keep it until the result is accepted, then delete the folder by hand; not named `pre-*`, so [the job](#pre-deploy-copies) leaves it alone); (5) preview again in a one-off container, `docker compose run --rm --no-deps -T server admin backfill-bundle-shares --exclude <account> ... > plan.txt` (one `--exclude` per account noted in step 3; none if none) and compare `plan.txt` with `dry.txt` line by line (payment, guids, shares; the excluded accounts' lines are the only ones that go): **the final comparison is here, before any write**; a line that appeared, went or changed otherwise is read and explained, else `docker compose start server` and stop; (6) only then, still stopped, the same command with `--apply` added, `> applied.txt`, and check that `applied.txt` equals `plan.txt` apart from the total line's `applied` flag (`diff <(sed 's/"applied":[a-z]*//' plan.txt) <(sed 's/"applied":[a-z]*//' applied.txt)` prints nothing); a payment left as `neighbour` or `window` whose account the operator has read (a player who reported it) is written in the same stop, one payment at a time, the payment's wallet number being the `payment` of its `skipped` line: first `docker compose run --rm --no-deps -T server admin backfill-bundle-shares --account <id> --force-run --payment <wallet id>` (no `--apply`; it judges that payment alone) and read its lines, then the same command with `--apply` appended, `>> applied.txt`; then `docker compose start server`; (7) after the start, the second dry run, **with the same `--exclude` flags (every one of step 5) and without `--force-run`**, must list no payment (`payments` 0, `done` counting the ones written; an excluded account's payments are not counted) and the log hold no exception; (8) comment the aggregates (accounts, payments, copies, shares) on #1729, then **delete `dry.txt`, `plan.txt` and `applied.txt`** (they list player accounts) and the copies of the rehearsal. **To undo `--apply`**: `docker compose stop server`, then restore `/backups/before-1729/state-<yyyymmdd>.db` ("Restore for real" below; the file has the same schema as the running server), which also loses what was played since the backup: so undo only at once, before players are back. **Undo after the restart** without losing play: stop the server, then delete exactly the rows `applied.txt` lists (a copy sold since has no row to delete, and a guid a later purchase took again keeps its own row: each `DELETE` names the item, currency, share and the payment's time), the server stopped and `applied.txt` on the host:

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
  - `avatars --from-game` (#1782, [server.md](server.md#avatars); once, at the deploy of the version that brought the in-game avatar, server 1.85.0) runs on the live server, dry run and `--apply` alike: `docker compose exec -T server dotnet server.dll admin avatars --from-game` lists what it would change (one line per account and the counts) and writes nothing; take a [backup](#backups), then run it again with `--apply`. A repeat changes nothing.
  - Before a one-time `--apply` that changes many accounts (`weapon-skills` and the others), rehearse on a copy of the live database (`admin migrate` on the copy, then the dry run) and read the dry run.
  - A copy that the one-time ownership-limit pass removed by mistake is put back by hand from its row in `own_limit_removals`: no command does it, and nothing was refunded.
  - With the server stopped: `admin migrate` (the schema step alone, for a database no server may start on yet, [Restore for real](#backups)). It does not check that the server is stopped: beside a running one it can clear the mark of the competition counts and leave them behind until a restart of the server fills them again.
  - With the server stopped, after a [backup](#backups) (one-time steps that rewrite many accounts, each documented in server.md): `missions-rollback --apply`, `mp-harvests --apply`, `ethics --apply`, `ammo-fit --apply`, `empty-ammo --apply --undo <new file>` (#1746: take the [backup](#backups) before you deploy this version: from its first start each connect deletes that player's spare empty ammunition boxes, which the undo file does not record; after the roll-out: `docker compose stop server`, `docker compose run --rm --no-deps -T server admin empty-ammo --apply --undo /data/empty-ammo-$(date +%Y%m%d-%H%M%S).jsonl`, start the server again. It skips the accounts whose game may still hold a box, among them those whose latest hunt was closed for silence and last heard within 7 days (a chosen limit, [server.md](server.md)), counted as `openHunts`; their boxes go at their next connect. With a schema change in the release the order is the same, as the roll-out has migrated the database before the command runs, and going back to the older server then means restoring the backup), `used-up-stacks --apply` (#1802: take the [backup](#backups) before you deploy this version, not only before `--apply`: from its first start each connect deletes that player's 0-unit consumable rows; the command deletes the rest; run its dry run first and compare its total with the rehearsal in the pull request, 1,959 rows on 385 accounts on the 2026-12-14 backup: expect fewer, because the game's own quantity-0 report deletes a player's rows at each of his connects since the deploy; a number above the rehearsal's is read before `--apply`), `backfill-bundle-shares --apply`, `restore-repair --apply --undo <new file>` (taken back with `restore-repair --restore <file> --apply`; its dry run only after `serve` of the version that brings it has started: it repairs the restores made before that first start, [server.md](server/restore.md#restore-repair)), `event-prizes --apply`, `competition-prizes --apply`, `mission-rewards --apply`, `body-fix --apply`, `faces --apply`, `backfill-rewards --apply`, `weapon-skills --apply`, `restore-stats --apply`, `restore-skills --apply` (after `restore-stats`) and `renumber-lodge --apply` (once, with nobody in a lodge).
  - `empty-hunts` (#1861, [server.md](server.md#hunt-without-a-heartbeat)): take the [backup](#backups) and keep it before you deploy this version, not only before `--apply`: from its first start the timer, a connect and the hunt reads close the open hunts that never had a heartbeat. Order: deploy, dry run on the live server (`docker compose exec -T server dotnet server.dll admin empty-hunts`; compare its totals with the rehearsal in the pull request), then, with the server stopped (`cd ~/web && docker compose stop server`), `docker compose run --rm --no-deps -T server admin empty-hunts --apply --undo /data/empty-hunts-$(date +%Y%m%d-%H%M%S).jsonl`, then `docker compose run --rm --no-deps -T server admin empty-hunts` (it must print `"hunts":0`) and check the totals and that the undo file has one line per hunt; only then `docker compose start server`. The undo file stays in the data folder; `admin empty-hunts --restore <file>` gives its hunts back.
  - The start of `serve` itself is covered only in part: before it listens it backfills the lodges account by account (0.4 s on the 2026-12-03 backup); the hunterscore recount and the missions check run after it listens, each account in short transactions ([server.md](server.md#the-start-passes)).
  - Never on the live database: `admin boards-check` takes a copy of `state.db` as its argument and migrates and writes that file ([server.md](server.md#leaderboards-and-seasons)); run it on a copy, outside `/data`.
  Not every `--apply` runs in the live container: `admin missions-rollback --apply` ([server.md](server.md#missions)) and `admin mp-harvests --apply` ([server.md](server/multiplayer.md#multiplayer)) must run with the server stopped, after a [backup](#backups): `cd ~/web && docker compose stop server && docker compose run --rm --no-deps server admin missions-rollback --apply; docker compose start server` (the image's entry point is `dotnet server.dll`, so `run` takes the command after it; the server is started again even if the rollback fails). Its dry run, `docker compose exec -T server dotnet server.dll admin missions-rollback`, writes nothing and is fine on the live server. The same for `admin mp-harvests`: first its dry run, `docker compose exec -T server dotnet server.dll admin mp-harvests` (it lists each harvest that would move and each mission objective it would reopen; read it), then, after a backup, `cd ~/web && docker compose stop server && docker compose run --rm --no-deps server admin mp-harvests --apply; docker compose start server`.
- `trusted_proxies`: `["172.30.10.2", "172.30.10.3"]`, Caddy's address and the website's (it passes its visitor's address on, [Cloudflare](#cloudflare)); `host_header`: `X-Game-Host`.
- `website_peers`: `["172.30.10.3"]`, the website's address alone (not Caddy's): the peers a website session may be shown from on the data routes, the TCP peer address compared, never a header ([server.md](server/sign-in.md#session-guard)). Without it the website-session rule is off and a rebuilt host has no such protection, so a new host sets it; it repeats the website's fixed address in `deploy/compose.yml` like `trusted_proxies`, change them together. Read again without a restart, like the session rules (`web_cookie_outside`, `session_rule_a`, `session_rule_c`, `session_rule_d`, `session_rule_e`: `alert` for the first live week, then removed; `session_bind`: unset, `off` only to stop the device key) and `read_refuse_per_day` (unset until the daily `read counts` log lines confirm the largest real day): no restart.
- `game_direct_host`: `play.<domain>`, once its DNS record is in place; `game_direct`: `false` until the checks of [The game's direct host](#the-games-direct-host) pass.
- `natpt_clients_file`: optional, `/natpt/clients`: the punch-through server's list of connected clients, so that a host whose game reaches the server over IPv6 is joinable, and a host that never registered with the punch-through server (its network id is not in a current list that has clients) is not (`punch`) ([Punch-through server](#punch-through-server), [server.md](server/multiplayer.md#multiplayer)); the server reads it again whenever the file changes (the setting itself at start).
- `photo_store`: optional, the players' pictures in a private R2 bucket instead of the volume: `{"endpoint": "https://<account>.eu.r2.cloudflarestorage.com", "bucket": "<bucket>", "access_key_id": "…", "secret_access_key": "…"}`. Unset: the pictures stay in `<data_dir>/photos/`. The secret belongs in this file on the VPS and nowhere else, like the client secret. Read at start only (a restart applies it), and refused in a staging file. The whole switch, with the checks and the rollback: [Picture storage (R2)](#picture-storage-r2); the key: [server.md](server.md#run-it).
- `geoip_file`: optional, `geoip.mmdb`: the offline city-level IP database behind the multiplayer list's distance dots ([server.md](server/multiplayer.md#how-far-a-host-is)). The operator's step, each month: download the free **IP to City Lite** file in MMDB format from DB-IP (`https://download.db-ip.com/free/dbip-city-lite-<yyyy>-<mm>.mmdb.gz`, page `https://db-ip.com/db/download/ip-to-city-lite`; about 60 MB packed, 120 MB unpacked; CC BY 4.0, whose credit the Servers page shows), unpack it, copy it into `SERVER_DIR` (`~/server/`, which the server already reads at `/srv`) under a new name and `mv` it over `geoip.mmdb`, then `cd ~/web && docker compose restart server` (or wait for the next deploy: the server reads the file at its start, the old one keeps working until then; replace the file with `mv`, never by writing into it while the server runs). Check that the server picked it up: `cd ~/web && docker compose logs server | grep "distance dots"` prints `distance dots: from geoip.mmdb (built <date>)` when the file is in use (the date is the file's own build date: after the monthly update it is the new month's), or `distance dots: off (<reason>)` when it is not (no `geoip_file`, a missing or wrong file); a file that turns out damaged later prints the same `off` line once and the dots go off until the next restart. The file is not in the repository and the deploy does not fetch it. Without the setting or the file every game simply has no dot; nothing else depends on it.
- `mission_texts_dir`: optional, default `<data_dir>/mission-texts`, so `/data/mission-texts` on the volume: the missions' texts per language ([server.md](server.md#mission-texts)), game text that is not in the repository. The operator's step, whenever the texts change: `tar -C <folder> -cf - . | ssh deploy@<vps> "cd ~/web && docker compose exec -T server sh -c 'mkdir -p /data/mission-texts && tar -C /data/mission-texts -xf -'"`, then `docker compose restart server` (the server reads the folder at its start). Without the folder the missions stay English. Only the `<lang>.original.json`, `<lang>.fix.json` and `<lang>.mt.json` files are read; `en.json`, `todo/` and `names/` are for the tool and can stay on the operator's PC.
- `item_texts_dir`: optional, default `<data_dir>/item-texts`, so `/data/item-texts` on the volume: the items' and bundles' names, variants and descriptions, the species', reserves' and places' names and the places' descriptions per language ([server.md](server.md#item-texts)), game text that is not in the repository. Uploaded and read like the mission texts (the same `tar` command with `/data/item-texts`, then `docker compose restart server`); without the folder the items, those names and descriptions stay English. Only the `<lang>.original.json`, `<lang>.fix.json` and `<lang>.mt.json` files are read, and `en.fix.json` ([server.md](server.md#item-texts)).
- `page_texts_dir`: optional, default `<data_dir>/page-texts`, so `/data/page-texts` on the volume: the in-game pages' words where the original left English ([server.md](server.md#page-texts)), game text that is not in the repository. The operator's step, whenever the texts change: `tar -C <folder> -cf - . | ssh deploy@<vps> "cd ~/web && docker compose exec -T server sh -c 'mkdir -p /data/page-texts && tar -C /data/page-texts -xf -'"`, then `docker compose restart server` (the server reads the folder at its start). Without the folder the pages keep the original's words. Only `en.json`, the `<lang>.mt.json` files and the optional `<lang>.fix.json` corrections are read; `<lang>.original.json`, `todo/` and `names/` are for the tool and can stay on the operator's PC. For a speaker of a language to check it, make a review list (key, English, our text) from `en.json` and `<lang>.mt.json`; corrections go into `<lang>.mt.json`.
- `discord_client_id`, `discord_client_secret`: optional, both or neither, the Discord application's id and client secret ([Discord Linked Roles](#discord-linked-roles)). The secret belongs in this file on the VPS and nowhere else: never in the repository, a workflow, an issue or `.env`.
- `discord_role_bot_token`, `discord_guild_id`, `discord_role_verified`, `discord_role_veteran`, `discord_veteran_at`: optional, the role bot that gives the Discord roles ([Discord Linked Roles](#discord-linked-roles)); off unless the first four are set. The token belongs in this file on the VPS and nowhere else, like the client secret.
- `donate_min_hours` (default 12, `0` hides the page for everyone), `donate_btc`, `donate_eth`, `donate_sol`, `donate_ltc` (the operator's addresses) and `donate_kofi` (an `https` link): optional, the website's and the launcher's Donate page ([server.md](server.md#donate)); a way left out is not shown, and the page needs at least one. The addresses are public: they appear on the page.
- `daily_links`: optional, a list of at most 10 `{key, url, label, reward}`: the operator's own links on the Rewards page, each opened once a day for a reward ([server.md](server.md#daily-links)); absent or `[]` hides the section and pays nothing. The addresses are public: they appear on the page.
- `cloudflare_api_token`, `cloudflare_zone_id`: optional, both or neither, the Cloudflare API token (scope Zone: Firewall Services Edit) and the zone's id, for the Cloudflare mirror of the IP bans ([Cloudflare IP Access rules](#cloudflare-ip-access-rules)). The token belongs in this file on the VPS and nowhere else.
- `steam_web_api_key`, `steam_app_id`: optional, both or neither, a Steam Web API key (the operator's own, from steamcommunity.com/dev/apikey) and the game's Steam app id (digits). With them `GET /auth/me` says whether the signed-in player's Steam account owns the game ([server.md](server.md#steam-licence)) and the launcher's "Install with Steam" button shows it; without them it says `unknown`. The key belongs in this file on the VPS and nowhere else, like the client secret.

`docker compose restart server` (or `up -d` when the image changes too; `up -d` alone leaves a running container as it is when only the file changed) is needed only after a change of a key marked `restart` in the settings table ([server.md](server.md#settings-reload) says why for each: the hosts, `listeners`, `data_dir`, `photo_store`, the Discord, Steam, Cloudflare and Sentry keys, ...). The server reads every other setting again within 5 s of a change of the file, so a bonus or a store sale is scheduled, the referral rules changed, direct mode turned on or off, its minimum launcher raised, the event changed, or a donation address changed by editing the file, with no restart. A changed restart key is logged `<key>: changed, needs a restart` and keeps its old value until then; a wrong file changes nothing and is logged `settings: not applied, every setting in force stays: <key>: <why>` (also sent to the review webhook). After each edit wait for its log line and fix a refused file at once: it stays on disk, so the next restart or deploy stops on it, and the rollback of a deploy (`rollout.sh`) reads the same file and fails too. The server image is public like the website's and contains no game files.

Seasons do not start by themselves: the operator starts each with the admin listener's `season/start` ([Admin listener](#admin-listener); the original did it on 1 March, June, September and December).

### Data files of the community server

The server reads five files from `data_dir` (`/data`, the volume), never committed: `catalogue.json`, `avatars.json` and `challenges.json`, each the JSON of one reply the game gets, `mission_rules.json` and `mission_areas.json` ([server.md](server.md#data-files)). It logs at start where each came from, and warns for one that is missing. They replaced the HAR recordings the server used to read from `~/server/recordings/` (#1494). **The operator converts the live files once, before the first server tag that no longer reads recordings** (the old server ignores the new files, and the new one ignores the recordings, so the two can sit side by side):

```
cd ~/server && mkdir -p data-files
# each HAR holds one reply: the reply's JSON is the text of its response (the newest one with status 200 of that endpoint)
for f in "catalogue Application/application" "avatars Avatar/getAvatars" "challenges Challenge/get_challenges"; do
  set -- $f
  jq -j --arg p "/v1/$2" '[.log.entries[] | select((.request.url | split("?")[0] | endswith($p)) and .response.status == 200)] | last | .response.content.text' recordings/$1.* > data-files/$1.json
done
cp recordings/mission_rules.json data-files/
chmod -R u=rwX,go=rX ~/server/data-files
docker run --rm --user 1654 -v web_serverdata:/data -v ~/server/data-files:/in:ro alpine sh -c 'set -e; for f in catalogue avatars challenges mission_rules mission_areas; do [ -e "/in/$f.json" ] || continue; cp "/in/$f.json" /data/; done'
```

The file has the same bytes as the recorded text, so the game gets the same replies; check the first start's log for `catalogue.json: read from data_dir (<n> bytes)` and its two siblings, and that `missions: <n> objective rules from mission_rules.json` is still there. `-j` writes no trailing newline; a HAR whose `content` has `"encoding": "base64"` is not this case (the three live files are plain text). Keep `~/server/data-files/` (the volume is not in the `backup` and `rollout.sh` leaves it alone). `recordings/` is read by nothing now: delete it once the conversion is checked. A later change of a file is the same `cp` into `/data` and `cd ~/web && docker compose restart server`; edit `mission_rules.json` and `mission_areas.json` in `~/server/data-files/` and copy them the same way (a copy left in `recordings/` is no longer read). Put `mission_areas.json` ([server.md](server.md#mission-areas)) into `/data` before the server tag that first reads it, so one start checks the missions with it; the start's log then has `missions: <n> shapes from mission_areas.json` with the number of shapes in the file, and no `mission_areas.json: WARNING`.

Installing or changing `mission_areas.json` makes the next start finish and pay open objectives. List them first on a copy of the database with the file in place: `admin migrate`, then `admin missions-recheck`.

The copy runs as the server's user (uid 1654) and names the files: `spawn.json` and `named_animals.json` may lie in `data-files/` too ([the operator's copies](#disaster-recovery-on-a-new-vps-from-r2)), but the running server writes them, so an old copy must not replace the live one. If an earlier form of this command ran as root, the server cannot write those two where root owns them (`admin spawn` fails, and so does a start that places a new named animal); give the data files back once, before the next copy:

```
docker run --rm --user 0 -v web_serverdata:/data alpine sh -c 'chown 1654:1654 /data/*.json'
```

### Changing a price or what the store sells

The `store_items` block of `settings.json` ([server.md](server.md#store-items)), no restart needed:

1. Edit the block in a copy of `settings.json`, kept beside it (the container sees that folder as `/srv`).
2. Check the copy: `docker compose exec server dotnet server.dll admin store-items --check /srv/<name of the copy>` prints each item's old and new values, or the wrong key and exits 1.
3. Install the copy as `settings.json`.
4. It worked when the log shows a `store_items:` line per changed item and the website's store shows the new prices (the website keeps the store up to 5 minutes).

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
5. **`game_direct`.** Set `"game_direct": true` in `~/server/settings.json` (no restart); within 5 s the server logs `game_direct: direct mode on, read from ...` and `GET /stats/game` names `direct_host`: launchers started from then on use the direct host. A log line `... direct mode stays off until a restart` means the server was not restarted with `game_direct_host` (step 4). The console lines of direct requests end with ` via play.<domain>` (count them with `docker compose logs server | grep -c ' via '`). To turn it off, set `false`: within 5 s launchers that start are told no `direct_host`. For a launcher without the kit (the release of #654 and later) this is an emergency stop for everyone: every start of theirs fails with `Launch.NoDirect` until it is turned on again, so nobody on those launchers can play; only older launchers, which still have the kit, use it instead. Games already started keep working.
6. **A launcher version that cannot start directly.** When one launcher release mishandles direct starts, raise the minimum instead of turning direct mode off for everyone (which stops every launcher without the kit, step 5): set `"game_direct_min_launcher": "<fixed version>"` (three numbers, such as `0.48.1`) in `~/server/settings.json` (no restart). When direct mode is off, do it in this order: set the minimum first, wait for its log line `game_direct_min_launcher: <version>, read from ...` (within 5 s), and only then set `"game_direct": true`. A minimum the server refuses (`settings: not applied, every setting in force stays: game_direct_min_launcher: ...`) refuses the whole edit: the minimum and the switch in force stay until it is fixed. With the minimum in force, `GET /stats/game` names `direct_host` only to launchers of that version or later; launchers below it are told no direct host: older launchers (with the kit) use the kit at their next start, but a launcher without the kit (the release of #654 and later) then fails every start with `Launch.NoDirect`, so the raised minimum locks that release out of play instead of sending it to the kit; a game one of them already started directly keeps working. Check: `curl -s -A 'HunterResurgence-Launcher/<older version>' https://<domain>/stats/game` has no `direct_host`, `curl -s -A 'HunterResurgence-Launcher/<fixed version>' https://<domain>/stats/game` has it. A local launcher build without a version (`0.0.0-dev`) is told no `direct_host` once a minimum is set. Remove the key to announce to every launcher again.
7. **A rate limit for the crash reports.** Every start of a launcher without the kit sends the game's crash reports to `POST https://play.<domain>/api/<project>/envelope/` ([server.md](server.md#crash-reports)), so anyone can post one there. The crash host's sink was reachable before this too: the `Caddyfile` sends any request with an `X-Game-Host` header to the server, a visitor's as well, so `X-Game-Host: <crash_host>` on `<domain>` reaches it. In Cloudflare, Security, WAF, Rate limiting rules, add one rule (the Free plan allows one, on the path only): expression `(starts_with(http.request.uri.path, "/api/") and ends_with(http.request.uri.path, "/envelope/"))`, counted per IP, 30 requests per 10 seconds, action Block for 10 seconds. With no host in it, it counts the envelope path on both ways in (`play.<domain>`, and `<domain>` with the header), and the server keeps reports from that path only, so every kept report passed the rule (each request is also capped at 1 MiB by the server). Blocked requests never reach the server: see them in Cloudflare, Security, Events (filter on the rule), and raise the limit when players' games show up there (a game sends one request per reported event; several players may share an address).

`GET /stats/game` is sent with `Cache-Control: no-store`, so no cache holds the switch. Cloudflare compresses a reply for a client that asks for compression and then sends it without `Content-Length`; in a direct start the game's own requests ask for gzip and deflate (the launcher's decompression patch, [launcher.md](launcher.md#game-bug-fixes)), and the game reads a reply to its end without needing `Content-Length`. The Caddy site has no `encode`: Cloudflare already compresses for a client that asks, and `encode` would only shrink the leg between the VPS and Cloudflare, which is not the slow one.

**The decompression switch.** When the decompression patch breaks the game for players, set `"game_compression": false` in `~/server/settings.json` (no restart): within 5 s the server logs `game_compression: the launcher's decompression patch off, read from ...`, `GET /stats/game` answers `"compression": false`, and launchers start the game without the patch from their next start. Removing the line (or `true`) turns it on again. The sign that the patch works: the game's network log shows the connect answered (`V1 <- 200`) and no failure to read its JSON after it.

The server marks every HTML reply of the direct host `Cache-Control: ... no-transform`, which makes Cloudflare skip the bot-detection script it would add to the page (the game's browser loaded it on every page); nothing is set in Cloudflare for it, and the check is `curl -sI https://play.<domain>/client | grep -i cache-control`, which shows `no-cache, no-transform` ([server.md](server.md#the-game-without-the-player-kit)).

## Trophy feed

The server posts notable trophy shots to a Discord channel ([docs/server.md](server.md#trophy-feed)). Operator step after the deploy: create a webhook in the 🏆-trophies channel (name "Trophy feed"), put its URL in `settings.json` as `"trophy_feed": {"webhook": "<url>"}` (`delay_minutes`, `top` (0 turns the board rule off) and `rare` (false turns the rare-coat rule off) are optional; a change of them needs no deploy), and announce the opt-out ("Post my trophy shots to Discord" in the harvest card settings) in #🆕-updates. The server reads the file again within 5 s; without `trophy_feed.webhook` nothing is queued or posted. The URL is a secret, kept out of the logs; a staging file may not hold it. A 401, 403 or 404 from Discord (the webhook was deleted or refused) stops the feed with one review alert: create a new webhook and set it.

To clear the posts of an older webhook that you deleted in Discord by hand (or to give them up), stop the server and run on `state.db` (with `sqlite3`, or with Python's as in [Rollback](#rollback)) `"UPDATE trophy_posts SET state = 'deleted', message_id = NULL WHERE state = 'deleting' AND webhook_id IS NOT '<id of the webhook in force>'"` (the id is the number after `webhooks/` in its URL). Setting the old webhook again lets the server delete them itself.

**Rolling back to an image from before the trophy feed (#2053):** the older server ignores the table `trophy_posts`, the column `accounts.trophy_feed` and the setting `trophy_feed` (the schema number is unchanged); nothing is posted, and the posts already in the channel stay.

**Rolling back to an image from before the trophy rows were keyed by the kill (#2167):** nothing to do. The table and its key are unchanged, so the older server starts and posts on it. It keys its own new rows by the game's animal number again, with the fault that #2167 fixed, and it does not see the newer rows as its animals: a shot of an animal posted before the rollback, taken after it, would be posted a second time. The next start of a newer server keys the older server's rows by the kill.

**Rolling back to an image from before a shot belonged to the newest kill not newer than it (#2226):** nothing to do. The table and its key are unchanged. The older server again gives a shot the newest kill of its animal number and spawn, so two such animals can be posted as one. The next start of a newer server keys the rows by the rule again and posts nothing a second time. Some rows stay on another key or go: one whose picture or kill is gone keeps its key; where a kill has two rows, one stays and the other is dropped, but two posted rows both stay ([docs/server.md](server.md#trophy-feed)).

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
- **The clients file:** `ptserver` rewrites `/state/clients` (the volume `natptstate`: read-write in `natpt`, read-only at `/natpt` in `server`; temp file, then rename) with one line `guid ip port unix-time` per connected client, empty at its start, rewritten at every connect and disconnect and at least every 60 s (the server treats a file not written for over 3 minutes as empty, so a stopped `natpt` is not trusted; path: its second argument, else the environment variable `NATPT_CLIENTS`). The server reads it when `natpt_clients_file` of `settings.json` is `/natpt/clients`, to give a host that reaches the game server over IPv6 the IPv4 address the punch-through server sees ([server.md](server/multiplayer.md#multiplayer)); unset, an IPv6 host is listed as not joinable; the same list marks a host whose network id is not in it as not joinable (`punch`) while it is current and has clients, so an empty or missing list never does. Only the addresses of players currently connected are in it, and the file is in the volume only (never the repository or a backup). `ptserver`'s own log (`docker compose logs natpt`, the host journal) already shows every client's address and network id (its `id <n> from <ip>|<port> guid <guid>` lines and RakNet's punch-through lines), as it did before the file; the game server's log shows neither. A restart of `natpt` empties it until the games register again (about 30 to 45 s), which they do by themselves; while it is empty no host is marked `punch`, and an IPv6 host stays not joinable; restart it at a quiet hour. An older stack: the `natptstate` volume is created by the next `docker compose up -d`; the image's `/state` folder is owned by `nobody`, which a new volume copies.
- **Check:** `docker compose logs natpt` shows `NatPunchthroughServer on UDP 10000`, and the host's game start shows no 30 s wait. The `docker-natpt` job checks that the image builds, the server starts and it stops within 3 s on SIGTERM.

## Anti-cheat service

Optional, and `off` by default: the server is complete without it ([server/anti-cheat.md](server/anti-cheat.md)). The service is not part of this repository or of its deploy. It runs beside a server as **its own compose project**, **publishes no port** and has no site in Caddy: Docker publishes ports past the host firewall ([Firewall](#firewall)), so a `ports:` entry would put it on the internet.

**Production** does not run it: `attestation` stays absent or `off` and `attestation_service` unset. `docker compose logs server | grep seam:` then shows `seam: configured off, effective off, address unset, client none, calls 0, failed 0, busy 0`.

**Where a service runs** is the staging copy ([The anti-cheat service network](#the-anti-cheat-service-network) has the steps). The network `anticheat` of a host is for staging only: production's `server` must never join a network a staging server is on, because staging runs commits that are not merged.

**The mode.** `attestation` is `off`, `observe` or `enforce` ([Modes](server/anti-cheat.md#modes)). **Do not leave `off` on a server that has players until the delete dialog and the website's "Your data" page say**, in every language, what is sent and kept while the mode is on, and how it is deleted.

**Downtime of a mode change.** The first start in `enforce`, and a start that leaves it, fills the boards again before the server serves ([Rollback](#rollback), "Boards filtered by decisions"): on a copy of the live data about a minute. Plan it like a deploy.

**Rotating the secret.** Each side's file may hold two lines. Give the service the old secret, then the new one; give the server the new one, then the old one, and restart it; give the service the new one only; last, remove the old line from the server's file and restart it. The server signs with its first line, takes a reply signed with either, and takes a changed secret only at a restart. It also checks the file at every [settings reread](server.md#settings-reload), and while the file is missing, unreadable or short no other edit of `settings.json` is applied.

**The key file.** The hashes by which the service knows players and hunts, and by which the decisions about players are stored, are made with `state.db.jwtkey`, next to the database; the daily backup does not hold it. **Keep it with the database: back it up with it, and never replace it while decisions are stored.** With another key, every hash is new:

- solo-only limits stop applying from that start;
- that same start, in every mode, just after the server starts to listen (and every hourly purge after it), takes every stored player who had an account for deleted: it drops the kept `brought` decisions, clears the hashes of the brought harvests that are neither marked nor left out once they are 7 days old, and after `attestation_keep_days` clears the rest and removes the ended solo-only limits;
- the marks on hunts stay, and so does the state of the brought harvests already marked or left out.

**Outage.** While the service is down, a launch takes about 2 s longer and starts without its extra fields (after three failures in a row the call is skipped for 10 s), the service is not told of that launch later, heartbeats are unaffected, relayed requests answer 503, stored decisions stay and no new ones arrive, and a solo-only limit still ends on time. The queued heartbeat facts are sent once it is back, as far as the queue held them; a restart of the server drops the queue.

## Backups

`server-backup` is a second service of the server's own image: once a day (every 24 hours from its start) it runs `server backup /backups 7 --offsite` (the loop is in [The daily backup run](#the-daily-backup-run-log-lines-and-alerts)), which makes a consistent copy of each database the server uses (`state.db`, the list `DbBackup.Databases`) with SQLite's `VACUUM INTO` (not a file copy, [ADR 0001](adr/0001-sqlite-for-profiles.md)) as `<name>-<yyyymmdd>.db` in the volume `serverbackups`, and keeps the newest 7 of each (with the `backup_store` block it also sends each copy to a bucket and keeps fewer: [With the bucket](#backups-with-the-bucket) below). It is safe while the server runs, and when the container is stopped meanwhile (every deploy): a copy is written as `<name>-<yyyymmdd>.db.part` and renamed over the day's copy when whole, so a cut-off run leaves the previous copy of the day, at most a `.part` file (and its `-journal`) that the next run removes, of any day (never restore from one). A sidecar instead of a host cron line because it needs nothing on the host (no `sqlite3`, no cron entry, no path to the volume), is deployed and rolled back with the server, and uses the server's `SQLitePCL` build, so the copy is made by the same SQLite that wrote the file; the price is that a daily copy on the same disk is no protection against losing the VPS, which is why the copies also go to a bucket of their own ([Backups in R2](#backups-in-r2)); without that block, copy `serverbackups` off the machine now and then (`docker compose cp server-backup:/backups ./offsite`, then `scp`).

A copy holds what the database held when it was made, among it the hunts' IP addresses, which the server clears after 14 days ([server.md](server.md#network-logs)): so an address stays on disk up to about 21 days in the daily copies (an address a ban, a lock or a hold keeps stays in every new copy while it is kept; after the lift the next purge deletes it from the database and the last copy holding it goes up to seven daily rotations later, when 7 newer copies are kept), an account's deletion does not reach the copies, and the `pre-*` and `post-*` copies below stay until 3 newer ones of their kind replace them (the privacy page says that backups and test copies hold a deleted account's data until they are replaced or deleted). That is the bound without the `backup_store` block; with it the copies stay up to 8 days in the bucket and only the newest 2 on the volume, unless a copy stays unverified ([How long a copy stays](#how-long-a-backup-copy-stays)).

Nothing else in `/data` is copied, the folders `reports/`, `photos/` (with the `photo_store` block the pictures are in the bucket instead, and R2 is their copy: [Picture storage (R2)](#picture-storage-r2)), `restores/`, `refused/` and `evidence/` ([server.md](server/restore.md#what-a-delete-keeps), the archives of deleted held or banned accounts: the volume holds the only copy; list and remove them with `admin evidence`) included: an operator's safety copy made before a manual step (`state-before-<step>.db`) belongs in `~/` or the backup volume's own folder, not in `/data`: it takes space beside the live data, and opening it there leaves `-shm`/`-wal` files. The claims archive is large and made on the operator's PC, so keep it in a folder below: `/data/archive/archive.db`, with `"archive_db": "/data/archive/archive.db"` in the server's `settings.json` ([server.md](server.md#archive-claims)); the operator's PC keeps the copy that counts.

**The copy before a deploy** (a deploy that changes the schema or raises `deploy/rollback-level`, [Deploys](#deploys)): the daily backup writes `state-<today>.db` as soon as the new server is healthy, with the database already migrated, so a copy taken into the same folder is replaced within minutes, and the older server refuses a migrated copy. The pre-deploy copy goes to its own folder, `/backups/pre-<sha>` (`<sha>` is the `SERVER_TAG` now running), which the daily backup never writes and the seven kept never count:

```
cd ~/web && docker compose exec -T server-backup dotnet server.dll backup /backups/pre-$(sed -n 's/^SERVER_TAG=//p' .env | tr -d '\r') 1
```

It prints `backup: /backups/pre-<sha>/state-<yyyymmdd>.db`; deploy after that. To go back, put the `<sha>` tags back in `.env` first, by hand: set `WEB_TAG`, `SERVER_TAG` and `NATPT_TAG` and remove the `SERVER_LEVEL` line (not `rollout.sh`: it would start the older server before the copy is back), then keep what was played on the new version: `docker compose stop server server-backup`, then `docker compose run --rm --no-deps --entrypoint sh server-backup -c 'mkdir -p /backups/post-<new sha> && cp /data/state.db* /backups/post-<new sha>/'` (`<new sha>` is the `SERVER_TAG` before your edit, so note it first; the copy is what a roll-forward starts from, the job keeps [the 3 newest](#pre-deploy-copies) of these folders too). Then restore that file ("Restore for real" below, with `/backups/pre-<sha>/state-<yyyymmdd>.db` as the copy; when the server that starts on it has the IP bans, do [their check](#restore-ip-bans) before its `docker compose up -d`): that `docker compose up -d` then starts the old server on the old database. Restoring first would start the new server on the copy, which migrates it again. The job deletes the folder once [3 newer ones](#pre-deploy-copies) exist; to free the space sooner: `docker compose exec -T server-backup rm -r /backups/pre-<sha>`. Take it once, before the deploy: a second run on the same day in the same folder replaces the first.

<a id="pre-deploy-copies"></a>**Only the 3 newest pre-deploy copies are kept.** After a daily run that made its copy (also one whose upload failed), the loop deletes all but the 3 newest (by modification time) `pre-<sha>/` folders and, counted on their own, all but the 3 newest `post-<new sha>/` folders; after a failed copy it deletes nothing. Every folder whose name starts with `pre-` or `post-` counts, so give a copy you want to keep another name; an empty one (a failed run removes its half-written files) is removed first and takes none of the 3 places. A copy cut off midway (the container stopped, the process killed) can leave such files behind: that folder is not empty and takes one of the 3 places. So when the `pre-` command did not print `backup: …`, or the `cp` into a `post-` folder did not finish without an error, run it again, or remove that folder (`docker compose run --rm --no-deps --entrypoint sh server-backup -c 'rm -r /backups/pre-<sha>'`, or `post-<new sha>`; this works with the services stopped). So until the next run there can be more than 3, and **a rollback further back than 3 deploys needs a daily copy**. These folders are never uploaded (only the daily loop passes `--offsite`, and they are made in another folder), and they are the bulk of the volume (about 2.1 GB each on 2026-12-21). The operator's `state-before-<ver>.db` files are not touched by the job; remove one by hand once its deploy has run well for a few days:

```
cd ~/web && docker compose exec -T server-backup ls -la /backups
docker compose exec -T server-backup rm -f /backups/state-before-<ver>.db
df -h /
```

Name every file by hand, never `/backups/*`: the daily copies (`state-<yyyymmdd>.db` and their `.offsite` notes) and the pulled copies of [Backups in R2](#backups-in-r2) live in the same folder.

<a id="old-copies"></a>**Every four weeks, remove the old hand-kept copies.** The privacy page says IP addresses are gone three months at most after their last use. That covers these copies too, and nothing removes them by age. An address can be 14 days old when it is copied, so a copy must be gone before it is 75 days old (14 + 75 = 89 days). So every four weeks remove each `pre-*` and `post-*` folder, `state-before-<ver>.db`, `state-before-<step>.db` in `~/`, and renamed or pulled copy older than 45 days. A pulled copy's age counts from the date in its name, not the day of the pull. Counted so, no copy's addresses pass 14 + 45 + 28 = 87 days. List them, then remove by name:

```
cd ~/web && docker compose run --rm --no-deps --entrypoint sh server-backup -c 'ls -lR /backups'
ls -l ~/state-before-*.db
docker compose run --rm --no-deps --entrypoint sh server-backup -c 'rm -r /backups/pre-<sha>'
```

<a id="backups-with-the-bucket"></a>**With the bucket** (the `backup_store` block of `settings.json`, [Backups in R2](#backups-in-r2)): the loop's run, after the local copy, sends every daily copy that the bucket does not hold yet, checks each one in the bucket, and only then lets the local copies beyond the newest `keep_local` (default 2) go. The rule that matters: **an older copy is deleted only if the bucket is proven to hold it in the same run** (a fresh look at its object: this copy's own key, same size and MD5; an ETag that is not an MD5 proves nothing), and **an unverified copy is never deleted**, however old; the newest `keep_local` are kept whether verified or not, and so is the run's own day's copy (`state-<yyyymmdd>.db` of today, even when a later-dated file would push it out of the newest), so today's copy is always there and [staging's reset](#reset-the-data) finds it. The keep-7 rotation never runs with the block (the `7` of the loop is ignored, `keep_local` replaces it), and a copy whose upload failed in the run is not pruned in that run. Before a copy is sent, a `.offsite` note that cannot be read or contradicts the file's bytes is deleted, so an old proof never covers new bytes; a note whose copy is gone is removed. `--offsite` is passed by the loop only: the pre-deploy copy (its own folder, no flag) and a copy made by hand without the flag never go to the bucket. Without the block, or without the flag, the rotation is the one above (7 kept), so removing the block is the rollback. A failed upload never stops the local copy, and that daily copy is not deleted (the loop still cuts the `pre-*` and `post-*` folders down to [the 3 newest](#pre-deploy-copies)): it is logged, alerted, and tried again by the next run ([The daily run](#the-daily-backup-run-log-lines-and-alerts)).

A backup run takes a lock file (`backup.lock`) in its folder: a second run there at the same moment (a manual one during the daily one) fails with an error instead of racing it, and is run again after the first ends. A run that fails (a full disk) removes its own `.part` file. Only files named `<name>-<8 digits>.db` count for the seven kept: another file in `/backups` is left alone.

**Restore drill**, to run once after the first deploy and then every few months: check that the newest copy opens and holds data, on a scratch volume, with nothing of production touched.

```
cd ~/web && set -a && . ./.env && set +a
docker volume create drill
docker run --rm --user 0 -v drill:/data -v web_serverbackups:/backups:ro -v "$SERVER_DIR:/srv:ro" --entrypoint sh $SERVER_IMAGE:$SERVER_TAG -c 'cp /backups/state-<yyyymmdd>.db /data/state.db && dotnet server.dll backup /tmp/check 1'
docker volume rm drill
```

The last command of the container opens the restored database and copies all of it; it prints `backup: …` when the file is sound and fails when it is not. A copy pulled from the bucket ([Backups in R2](#backups-in-r2)) is drilled the same way: put its own name in the `cp` (`/backups/<folder>/state-<yyyymmdd>-<HHmmss>.db`, `<folder>` the one it was pulled into).

**Restore for real** (data lost or corrupt): stop both services that open the files, put the copy in place, remove the old `-wal` and `-shm` files, start again. `server-warm` only reads the file and can stay up.

```
cd ~/web && docker compose stop server server-backup &&
docker compose run --rm --no-deps --entrypoint sh server-backup -c 'cp /backups/state-<yyyymmdd>.db /data/state.db && rm -f /data/state.db-wal /data/state.db-shm /data/passes.stamp' &&
# brings the copy up to the image's schema and starts nothing else (#2201): a copy from before the last update needs it for the commands below
docker compose run --rm --no-deps server admin migrate &&
# the bans of IP addresses of the copy, before any server starts on it: see below
docker compose run --rm --no-deps server admin ban-ip --list &&
# the share links' drawn cards of the bucket (#1962), also those of accounts the copy does not know
docker compose run --rm --no-deps server admin card-copies
```

Each line runs only when the one before it succeeded. The block starts no server: that is [a step of its own](#restore-start), after the check of the IP bans below, and no server may be started on a copy whose bans are not checked. An image from before `admin migrate` does not have it and needs none: leave that line out, its `admin` commands migrate the copy by themselves.

**The drawn share-link cards of a restored database (#1962), before `up -d`.** The bucket is not rolled back with the database. A copy's name follows from the account's card token, the picture's id and the card's settings, and a restored database can issue a picture id again that the bucket holds a copy for (another picture at that id, other facts). `admin card-copies` replaces every account's token and deletes every card folder of the store (`photos/-<id>/`), the folders of accounts the copy does not know included; run it with the server stopped, as in the block above, and before any traffic. The cards are drawn again when a link is read.

<a id="restore-ip-bans"></a>**The IP bans of a restored database (#1758), before `up -d`.** The server's first pass after every start makes Cloudflare match the bans it finds ([server.md](server.md#ip-bans)): it deletes the IP Access Rules of ours (notes `server ban`) that the restored `banned_ips` does not name, which are the bans made after the copy was taken, and it makes again the rule of a ban that was lifted after the copy (the restored database still has it active). So, with the server still stopped: (1) read the restored bans (`admin ban-ip --list`, in the block above) and the dashboard's rules (**Security** > **WAF** > **Tools** > **IP Access Rules**); (2) for a rule the dashboard has and the list lacks, ban the range again (`docker compose run --rm --no-deps server admin ban-ip <range> <reason>`: it writes the row, and the first pass finds the rule and keeps it); for a ban the list has and was lifted since, lift it again (`docker compose run --rm --no-deps server admin unban-ip <range>`); (3) only then start. If that cannot be done before the start, take the two Cloudflare settings out of `settings.json` first (the server then never calls Cloudflare, and `admin ban-ip` and `admin unban-ip` only change the rows), start, fix the bans the same way with `docker compose exec server dotnet server.dll admin ...`, put `cloudflare_api_token` and `cloudflare_zone_id` back and `docker compose restart server`: the first pass after that restart reconciles with the bans as you left them. This holds for every database put back under a server that has the IP bans: this restore, the rollback of a deploy to its pre-deploy copy and a roll forward of a copy (there too, `admin migrate` comes before the other commands).

<a id="restore-start"></a>**Start**, only after that check (or with the two Cloudflare settings taken out, as above):

```
cd ~/web && docker compose up -d
```

**A copy from the bucket** is restored by the same steps with its file name in the `cp` (`state-<yyyymmdd>-<HHmmss>.db` in `/backups`, or in the folder it was pulled into: `admin backups-pull` never overwrites and never rotates, so it stays there until you delete it, [Disaster recovery](#disaster-recovery-on-a-new-vps-from-r2)). `passes.stamp` goes too: it says the start passes ran on the database that was there, and the copy has not had them ([server.md](server.md#the-start-passes)). Repeat the `cp` for every other database of `/data` that was lost (`ls /backups` shows the names). The players' progress is what the copy held: the hours since it was made are gone.

## Picture storage (R2)

The players' pictures (trophy shots, camera photos, avatars, restored gallery pictures, saved score pages: `photos/<account id>/<name>`, [server.md](server.md#where-the-pictures-are-stored)) can live in one private Cloudflare R2 bucket instead of the data volume. Without the `photo_store` block of `settings.json` they stay on the volume, as before (and in development, tests, the emulator and [staging](#staging), which never get the block). The server still answers every picture request itself: it reads the bytes from the bucket and sends them with the headers it sent before, so the links, the visibility rules and the pages do not change for players. The bucket is never public and has no address of its own.

Why: pictures were 17 GB of the VPS's 96 GB disk on 2026-12-15 (295,000 files, 1,190 accounts; 41 % of the bytes are automatic shot screenshots, 50 % trophy shots), growing about 20 GB a month (0.7 GB a day over the last week), and no backup holds them. At that rate the free space was gone in about three weeks, and [staging](#staging)'s first [reset](#reset-the-data) needs about 22 GB free. The move frees about 17 GB at once.

With the bucket, these still stay on the local disk: `restores/`, `refused/`, `reports/`, `evidence/`, the review queue `shots/`, `images_dir`, `avatar_uploads_dir`, `mirror_dir`, the install and the claims archive.

Everything here is the operator's, by hand, on the live server, and the only step that deletes player files from the VPS is `--delete-local`. The commands run in `~/web` on the VPS as `deploy`; every `admin` command is a dry run until it has `--apply` ([server.md](server.md#picture-admin-commands)).

### Switch to the bucket

**1. The bucket** (Cloudflare dashboard, **R2 object storage**, **Create bucket**): the name `<bucket>` (3 to 63 lower-case letters, digits and `-`), **Location**: specify the jurisdiction **European Union (EU)**. Leave **Public access** off: do not enable the `r2.dev` address and do not connect a custom domain. A bucket made with a jurisdiction is reached only through its own endpoint, `https://<account>.eu.r2.cloudflarestorage.com`, where `<account>` is the Cloudflare account id (the dashboard shows it on the R2 overview and in the address of any dashboard page). The bucket's settings page must show no public development URL and no custom domain.

**2. The API token** (R2 overview, **Account Details**, **API Tokens**, **Manage**, **Create Account API token**; an account token does not stop working when a person leaves the account): permission **Object Read & Write**, **Specify bucket(s)**: `<bucket>` alone, **Client IP Address Filtering**: the VPS's address (`curl -4 -s https://cloudflare.com/cdn-cgi/trace` on the VPS prints it as `ip=`; add its IPv6 address too when the VPS connects over IPv6), and no end date (**TTL**: forever; the server has no way to renew a key by itself, so a token that ended would stop every picture). Copy the **Access Key ID** and the **Secret Access Key** at once: the dashboard shows the secret only on this page. Nothing else is needed: not the token's own value, not the "Admin" permissions (they would let a leaked key create and delete buckets).

**3. Deploy the server with the block unset.** The release that carries the picture store ([Deploys](#deploys)) with `settings.json` unchanged: the server still uses the disk. Check that it started as before: `docker compose logs --tail 50 server` shows the line `photo store: disk /data/photos` (the line `serve` prints at every start; it names the store in force and never a key). Then check that the tool knows nothing of a bucket yet:

```
cd ~/web && docker compose exec -T server dotnet server.dll admin photos-check
```

It prints that `settings.json` has no `photo_store` block, that the pictures are on the local disk, and exits 0.

**4. The block, and the check of the keys.** Keep the file as it was, then add the block (JSON: a comma after the entry before it):

```
cd ~/server && cp settings.json settings.json.bak-pre-r2 && nano settings.json
```

```
"photo_store": {
  "endpoint": "https://<account>.eu.r2.cloudflarestorage.com",
  "bucket": "<bucket>",
  "access_key_id": "<key id>",
  "secret_access_key": "<secret>"
}
```

All four are required, no other key is accepted, `endpoint` is an `https` address with a host and nothing after it, and an empty text counts as unset. The running server **ignores the block until it restarts** (it reads it at start only), so adding it changes nothing yet. Check the keys against the bucket from the running container, which is where the server will use them (and from the address the filter lists):

```
cd ~/web && docker compose exec -T server dotnet server.dll admin photos-check
```

It prints `photos-check: <account>.eu.r2.cloudflarestorage.com, bucket <bucket>`, then one line per step, each with its time: `put`, `stat` (and whether the ETag is the object's MD5: it must say `yes`, the move compares with it), `read`, `list`, `accounts`, `write-once` (the second write of the same name must be refused), `delete` and `delete-many` (the request an account's deletion sends), and ends `photos-check: ok` with exit code 0. The probe is the object `photos/0/check-<random>.jpg`, and it is removed even after a failure. A failure prints the step, the HTTP status and the S3 error code to stderr and exits 1; the usual causes are `403 AccessDenied` (the token is not scoped to this bucket, lacks Object Read & Write, or the VPS connects from an address the filter does not list), `404 NoSuchBucket` (a wrong bucket name, or an EU bucket reached through the default endpoint) and `403 SignatureDoesNotMatch` (a secret copied with a missing character). A mistake in the block itself stops the check with a message naming `photo_store.<key>`, never its value: the same mistake would stop `serve` at the restart of step 7, which is why this check comes first. Do not go on until it ends with `ok`.

**5. What the move would never see** (read-only). The picture store refuses some file names (one with `%`, `:`, `/` or `\`, over 255 bytes, or ending in `.tmp` or `.part`: [server.md](server.md#where-the-pictures-are-stored)), and the disk listing hides the files that end in `.tmp` or `.part` (a store's own temporary files) and everything that is not `photos/<account id>/<name>`. A file like that is never copied, never served by the bucket and never deleted by `--delete-local`, so it must be found before the move, not after it. Every name the server stores is made of digits, letters, `.`, `_`, `=` and `-`, so on a sound volume all of these are 0:

```
cd ~/web && docker compose exec -T server sh -c '
find /data/photos -type f \( -name "*.tmp" -o -name "*.part" -o -name "*%*" -o -name "*:*" -o -name "*\\\\*" \) | wc -l
find /data/photos -type f | grep -v -E "^/data/photos/[0-9]+/[^/]+$" | wc -l
find /data/photos ! -type f ! -type d | wc -l
find /data/photos -type f | wc -l'
```

The first line counts files with a refused or temporary name, the second files outside an account folder, the third links and special files; the fourth is about the number of files the dry run of step 6 reports as local (not exactly: the server still writes to the disk between the two, and the dry run's `total: local` leaves out the files the listing hides and the names the store refuses, which it reports on a line of their own). A `.tmp` or `.part` file is the leftover of a write that was cut off, so a few old ones are possible, and one of today is a write in progress: wait and count again. If a count is not 0, **list them** (the same `find` without `wc -l`), look at the names and the dates, and **ask before deleting or renaming anything**: a name with `%` or `:` was not made by the server and may have come from a restore or by hand, and the pictures of the other files cannot be recovered from the bucket afterwards. Go on when they are 0, or when each one is understood and accepted as left behind.

**6. A dry run, with the server still on the disk.** Counts only; nothing is written, and the server is not changed. The command reads the block you added in step 4:

```
cd ~/web && docker compose exec -T server dotnet server.dll admin photos-move 2>&1 | tee ~/photos-move-dry.txt
```

It prints a first line naming the mode (`photos-move: copy, dry run, nothing is written (add --apply), every account`), then one line per account, `account <id>: local <n> files <n> bytes, in the bucket as is <n>, superseded in the bucket <n>, missing <n>, different <n>, only in the bucket <n>`, then the totals: local files and bytes; `in the bucket with the same size and MD5`; `superseded in the bucket (other content, the bucket's object is newer)`; `missing in the bucket`; `different in the bucket (never overwritten)`; `only in the bucket`; `local names the store refuses (not touched)` when there are any (the names step 5 looks for); and `would copy: <n> files <n> bytes`. Expect about 295,000 files and 17 GB local (the figures of 2026-12-15, plus what came since), all of them missing, and nothing different, superseded or only in the bucket. Anything else is read before going on: a bucket that is not empty holds objects that something else wrote. The exit code is 0 unless something is different (behind `| tee` the status is tee's: look for the line `photos-move: problems found (see above); exit 2` instead).

**There is no copy pass before the switch.** The server still on the disk overwrites and deletes files there only, so a copy made now would be wrong as soon as a player's picture changes or is deleted, and the bucket would not hold what the disk holds. The copy comes after the switch, when every write and delete goes to the bucket.

**7. The switch.** Restart the server: it then reads the bucket first, the old folder second, writes only to the bucket and deletes from both, so no picture answers 404 while the copy runs:

```
cd ~/web && docker compose restart server
docker compose logs --tail 50 server
```

Check: the start has no error and prints `photo store: R2 bucket <bucket> at <account>.eu.r2.cloudflarestorage.com, local folder /data/photos as the fallback` (a `photo_store` mistake stops it with its message and the container restarts in a loop: put `settings.json.bak-pre-r2` back and restart; a line that still says `photo store: disk` means the block was not read, so the move has not begun); a picture that is not in the bucket yet still opens (`https://<web host>/photos/<account id>/<name>` signed in, or any display link on a profile); a new picture (a hunt with a trophy shot, or an avatar picture taken in game) opens and appears in the bucket (**Objects**, the prefix `photos/<account id>/`); and the dry run of step 6, run again, now lists it as in the bucket with no local file.

**8. The copy, then the proof.** Try one account first, then copy everything, then check. The copy takes a long time, so run it in `tmux` (the command is resumable, so running it again only does what is left), without `-T` so that Ctrl-C reaches it through the terminal of `docker compose exec`, keep its output and watch the server's log while it runs:

```
cd ~/web && docker compose exec server dotnet server.dll admin photos-move --apply --account <id>
cd ~/web && docker compose exec server dotnet server.dll admin photos-move --apply 2>&1 | tee ~/photos-move-copy.txt
journalctl CONTAINER_NAME=web-server-1 --since -1h -g 'write lock held'
```

It copies every local file the bucket lacks (never over an existing object), eight at once, prints `progress: copied <n> files, <n> bytes, <n> files/s, <n> MB/s` every 1,000 files and ends with the totals and `copied: <n> files <n> bytes in <n> s (...); already there: <n>; taken away meanwhile: <n>`. It skips `*.tmp` and `*.part` files, never deletes anything and is safe beside the running server. Reading 17 GB pushes `state.db` out of the host's page cache, which `server-warm` reads back ([The database in memory](#the-database-in-memory)): `write lock held` lines during the copy mean the disk is the bottleneck, so stop it with Ctrl-C (nothing is lost) and run it again at a quiet hour. Confirm that it stopped, because a copy that went on would load the disk twice with the next one: `docker top web-server-1` must list no `photos-move` process. If one is left (a dropped session, a closed `tmux`, is the same case), end it with SIGTERM, which touches nothing else in the container:

```
cd ~/web && docker compose exec -T server sh -c 'for p in /proc/[0-9]*; do tr "\0" " " < "$p/cmdline" 2>/dev/null | grep -q "admin [p]hotos-move" && kill "${p#/proc/}" && echo "stopped ${p#/proc/}"; done'
docker top web-server-1
```

It loses nothing: a cut-off upload leaves no object, the copy never overwrites, and the next run does what is left. `docker compose restart server` also ends it but drops every player, so it is the last resort, in a quiet hour. A picture that was changed or deleted since the switch is not copied back over its newer object: a bucket object newer than its local file with other content is counted as **superseded in the bucket** (correct, and its local file may be deleted in step 9; the first 20 are listed under `superseded:`), and any other mismatch is **different** (`different: <id>/<name>: local ... bucket ...: left alone`), which is not expected after the switch (nothing writes to the disk any more) and is a reason to stop and look (exit code 2). A picture the server deletes while it is being uploaded is taken back out of the bucket. Then check:

```
cd ~/web && docker compose exec -T server dotnet server.dll admin photos-move --verify 2>&1 | tee ~/photos-verify.txt
```

`--verify` compares every local file with the bucket read-only (it cannot be combined with `--apply`): present, same size and same MD5 (the listing's ETag; for an object whose ETag is not an MD5 it downloads the object and compares the bytes, and says how many in `the bucket's listing has no MD5`). It ends with `verify: ok <n>, superseded <n>, missing <n>, different <n>, only in the bucket <n>` and lists the first 20 problems, each missing file as `missing in the bucket: <id>/<name>` and each different one, under `problems: <n> (first 20):`. The exit code is 2 when missing or different is not 0 (the line `photos-move: problems found (see above); exit 2` says so behind `| tee`); superseded and only-in-the-bucket (the pictures made since the switch) are not problems. After the switch nothing writes the local folder, so a missing file means the copy did not finish: run the copy and the check again. Keep the outputs; they are the record of the move.

**9. A day of live traffic, then the deletion.** Leave the server on the bucket for **at least one day** and read its log for the bucket's errors (`journalctl CONTAINER_NAME=web-server-1 --since -1d -g 'R2 '`: a line names the operation, the HTTP status and the S3 error code, never a key or a name). A bucket that fails answers players a server error, never "not found", so a sound log is the check that the bucket is serving. Then, in one session, never without the check first:

```
cd ~/web && docker compose exec -T server dotnet server.dll admin photos-move --apply \
  && docker compose exec -T server dotnet server.dll admin photos-move --verify \
  && docker compose exec -T server dotnet server.dll admin photos-move --delete-local \
  && docker compose exec -T server dotnet server.dll admin photos-move --delete-local --apply 2>&1 | tee ~/photos-delete.txt
```

Without `--apply`, `--delete-local` prints `would delete: <n> files <n> bytes (of them superseded: <n>); kept, not verified: <n>`. With `--apply`, a local file goes only if this run's listing of the bucket, taken just before, has an object of the same name with the same size and MD5, or a newer object with other content (superseded: that is the current version), and the file is still as it was compared (nothing from an earlier run counts); it removes only account folders that are empty, never a folder with anything left in it, stops at the first unexpected error (`photos-move: stopped at the first error, nothing more was done`, exit 2), and ends with `deleted: <n> files <n> bytes (of them superseded: <n>) ...; kept, not verified: <n>; changed or gone meanwhile: <n>; empty folders removed: <n>` and `the local folder still holds <n> files <n> bytes`. A file not in the bucket, or different, stays and is counted in `kept, not verified`. **Read that last line with care:** it counts the pictures the store lists, which does not include `*.tmp` and `*.part` files, a folder that is not an account id or a loose file in `photos/`, so it can say 0 while the folder is not empty. Look at the folder itself before removing it, and never with `rm -rf`:

```
cd ~/web && docker compose exec -T server sh -c 'find /data/photos ! -type d | head -20; find /data/photos ! -type d | wc -l'
```

Everything that is not a directory is listed, whatever its name (`*.tmp`, `*.part`, a loose file, a link): the count must be 0. If it is not, stop and look at what is listed (the step 5 rules: ask before deleting anything). Only when it is 0, remove the empty folders and the folder itself, with commands that refuse a folder that holds anything:

```
cd ~/web && docker compose exec -T server sh -c 'find /data/photos -mindepth 1 -type d -empty -delete; rmdir /data/photos'
df -h /
docker compose exec -T server du -sh /data
```

`rmdir` fails on a folder that is not empty, and then the server keeps reading it as the fallback. The `find ... -empty -delete` removes only empty account folders: a restore that adopted another user id leaves its old `photos/<old id>/` folder empty on the disk, which is harmless (it holds nothing) and is no leftover, but it would stop the `rmdir`; `du` is the volume's size now. Expect about 30 GB free on the disk (16 GB before, plus the 17 GB freed, less what came since). Write the `df` lines in the closing comment of #1843. [Staging](#staging)'s first [reset](#reset-the-data) needs about 22 GB free (its scratch copies and the 10 GiB that `upload_min_free_bytes` keeps free for backup zip uploads): the [reset](#reset-the-data) can run now, and it checks the disk first and refuses, naming the bytes it needs and the free ones, when it does not fit.

**10. The usage alert.** Cloudflare dashboard, **Manage Account**, **Billing**, **Billable Usage**, **Create budget alert**: an account-wide alert at a dollar threshold, by email. The figures of [Cost of the bucket](#cost-of-the-bucket) are cents to a few dollars a month, so a threshold of 5 USD is a sign that something reads or writes far more than it should. The same page shows the daily cost of R2 afterwards.

### Rolling back the picture store

Before step 9's `--delete-local` the folder still holds every old picture, so a rollback is the block's removal. Pictures made since the switch exist **only in the bucket**, so bring them back first:

```
cd ~/web && docker compose exec -T server dotnet server.dll admin photos-move --pull --apply
docker compose stop server
docker compose run --rm --no-deps server admin photos-move --pull --apply
docker compose run --rm --no-deps server admin photos-move | tee ~/photos-rollback-dry.txt
cd ~/server && nano settings.json   # remove the photo_store block, or: cp settings.json.bak-pre-r2 settings.json when nothing else changed since
cd ~/web && docker compose up -d
docker compose logs --tail 50 server
```

The log must show `photo store: disk /data/photos`: that line, not the edit, is the proof that the server is on the disk alone again. The first `--pull` is the bulk, with the server still serving; the second runs with the server stopped, so no picture lands in the bucket between it and the restart; the dry run after it runs in the same stopped state, with the block still in `settings.json`, and compares the bucket with the disk as the rollback leaves it (run later, against the disk-only server, it would compare with a disk that has changed since). Only then the block comes out of the file: **never put the block back into a live `settings.json` to run a check**, because the next restart or deploy would switch the server back to a stale bucket. `--pull` copies the objects that are in the bucket and not on the disk, and nothing else, never over a local file. A picture that was changed since the switch has a newer object and an older file on the disk (the dry run's `superseded in the bucket` count), so after the rollback it goes back to its **old local version**, and the player's newer picture stays in the bucket only. Look at that count before the rollback and decide by hand about those few (the player re-takes the picture, or you accept the old one). Without the block the server uses the disk alone again. The bucket keeps its objects, and the server no longer deletes from it: a picture or an account deleted from now on stays there, which is personal data the server can no longer erase. **Emptying the bucket is the one step that cannot be undone, so it comes last:** only after `photos-move --pull --apply` has finished, and `~/photos-rollback-dry.txt` shows `only in the bucket: 0 files` in its totals, or you have decided by hand about each picture it lists (the superseded ones included). A rollback that is meant to last ends with the bucket emptied and deleted, and the token with it. To switch again later, empty the bucket first, in that order (the objects of a deleted picture or account would otherwise come back: the server reads the bucket first) and start again from step 6 (the dry run; the copy comes after the switch, as in the first time).

**After `--delete-local`** the disk holds none of the pictures, so the same rollback needs room for all of them, and the disk will not hold them for long: they were 17 GB on 2026-12-15 and grow about 20 GB a month, so the bucket holds about 17 GB + 20 GB × the months since (37 GB after one month, 77 GB after three) and the disk is 96 GB with everything else on it. Measure instead of counting: the dry run `admin photos-move --pull` prints `would pull: <n> files <n> bytes`, the bytes `--pull --apply` would write; the disk needs that much free **plus** what `upload_min_free_bytes` keeps free (10 GiB unless set, else backup zip uploads pause), plus the room of any deploy or reset that follows (`df -h /`). When it does not fit, pull one account at a time with `--account <id>`, or put a larger disk under the VPS first; do not unset the block on a disk that cannot hold what the bucket holds, because every picture that is not on the disk answers 404 from then on. The decision to go back after `--delete-local` is the operator's, once the numbers are in front of him.

**Rolling back to an image from before the picture store** (a rollback of the code, [Rollback](#rollback)): the older server ignores the `photo_store` block (and the folder logic) and reads the local folder only. Before `--delete-local` that works for every picture copied from the disk, but a picture made since the switch exists only in the bucket until it is pulled, and the older server deletes an account's folder on the disk alone: pull first (the newer image has `--pull`; the older has not) and expect the objects of an account deleted meanwhile to stay in the bucket. After `--delete-local` the older server has no pictures at all: pull everything back first (room as above) or do not roll back past it.

**Deletions made while the older image runs never reach the bucket.** The older server deletes files only, so keep such a rollback short and reconcile as soon as the newer image runs with the block again (it reads the bucket first, so what was deleted on the disk is read from the bucket again; a deleted account's objects have no database row, so no page or link names them, but they are still stored):

- **Accounts deleted meanwhile:** their objects stay under `photos/<id>/` (and the copies drawn for share links under `photos/-<id>/`: delete that prefix too). Right after rolling forward, list the account ids the bucket holds (the dry run of `admin photos-move` with the block set prints one line `account <id>: local ..., only in the bucket <n>` per account) and the ids the database has (read-only, so the server keeps running: `docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; print(*sorted(r[0] for r in sqlite3.connect('file:/data/state.db?mode=ro', uri=True).execute('SELECT id FROM accounts')))"`). Every id in the bucket and not in the database is a deleted account: remove its prefix as in [When a deletion leaves pictures behind](#when-a-deletion-leaves-pictures-behind). Do this the same day: it is personal data.
- **Single pictures deleted meanwhile** (a player deleting one from the gallery): the object stays in the bucket, with no database row, so no page or link lists it; it is deleted only with its account. There is no command to find them, so the gap is accepted and stated here; the privacy promise it touches is the player's own deletion of that picture, which stays unfulfilled in the bucket until the account is deleted. A rollback that is meant to last should not go back to the bucket at all: empty it first, as above.

### The pictures and the backups

The daily backup ([Backups](#backups)) copies the databases only: pictures were never in it, and now they are not on the volume either. The bucket is the copy: R2 stores each object redundantly, so it survives a disk failure of the VPS, which a folder on the VPS did not. What it does **not** protect against is deletion: R2 has no object versioning and no object lock here, so a deleted object is gone, whether a bug of the server or a leaked key did it. Two limits cut that risk: the token reaches one bucket and only from the VPS's address, and the server deletes objects only where it deleted files before (a player deleting a picture, an account's deletion, a restore that replaces pictures, an adoption of another user id). The local folder, while it still holds files, is a second copy of what was copied. The database's copies are in a bucket of their own, with the lock rule that this bucket does not have: [Backups in R2](#backups-in-r2).

A second copy of the bucket (a monthly `rclone sync` to the operator's own PC) is **not** part of this move; it is an optional step, and the maintainer decided it comes later. If it is wanted: create a second token with **Object Read only** on the one bucket, filtered to the PC's address, and keep its keys on the PC only. Then, once:

```
rclone config create r2 s3 provider Cloudflare access_key_id <key id> secret_access_key <secret> endpoint https://<account>.eu.r2.cloudflarestorage.com
rclone sync r2:<bucket>/photos <folder> --max-delete 5000 --dry-run
```

and without `--dry-run` when its list is right. `sync` follows deletions, so an account's deletion reaches the copy too (a copy that kept deleted pictures would contradict the privacy page's promise, `/your-data`), and `--max-delete` stops a bucket that was emptied by mistake from emptying the copy with it. One run reads every object once: about 295,000 reads, far inside the free reads of [Cost of the bucket](#cost-of-the-bucket).

### When a deletion leaves pictures behind

An account's deletion removes its pictures first and its rows after ([server.md](server/restore.md#what-a-delete-keeps)). Two failures are possible, and only the second needs the operator:

- **The pictures cannot be deleted** (the bucket is down, the key is refused): the deletion fails, the account and its rows stay, and the log says `pictures of account <id> not deleted, delete refused`. The server tries a player's deletion again by itself; run `admin revoke --delete` again yourself. Nothing to clean up.
- **The rows are gone and a second delete of the pictures fails** (a picture written between the two deletes, then the bucket failing): the account no longer exists, and `admin revoke --delete` ends its output with `WARNING: its pictures could not all be removed from the store: delete the objects under photos/<id>/ by hand.`; the log and the review alert say `account <id> deleted but its pictures remain` and `Account <id> was deleted but its pictures could not be: remove its objects under photos/<id>/ once the store is back`. A deleted player's pictures are personal data, so remove them the same day. Find the lines and the id:

```
journalctl CONTAINER_NAME=web-server-1 --since -7d -g 'but its pictures remain'
```

Then, with `<id>` from the line (check that the bucket answers first: `docker compose exec -T server dotnet server.dll admin photos-check`). **Before anything is deleted, check that `<id>` is a deleted account**: the deletion of the bucket's folder cannot be undone (there is no versioning and no second copy), and a mistyped id would delete a live player's pictures. The read-only query must print `0`; any other number, or an error, means stop:

```
docker run --rm --user 1654 -e ID=<id> -v web_serverdata:/data python:3.12-alpine python -c "import os, sqlite3; print(sqlite3.connect('file:/data/state.db?mode=ro', uri=True).execute('SELECT count(*) FROM accounts WHERE id = ?', (int(os.environ['ID']),)).fetchone()[0])"
```

1. **In the bucket**, in the Cloudflare dashboard: **R2 object storage**, `<bucket>`, **Objects**, the folder `photos/`, the folders `<id>/` and `-<id>/` (the drawn share-card copies, #1962; one of them may not exist): select each folder and delete it (the dashboard removes the objects under it). The server's key is limited to the VPS's address and is not for the PC, so this is done with the dashboard, not with a tool on the PC.
2. **On the disk**, if the folder still exists (the server deleted from the bucket first and so may not have reached it). Put the id in `ID=` by hand; the command refuses an empty or non-numeric one (an empty or mistyped id would otherwise point `rm` at all the pictures). First only count, which is read-only:

   ```
   cd ~/web && docker compose exec -T -e ID=<id> server sh -c 'case "$ID" in ""|*[!0-9]*) echo "bad id"; exit 1;; esac; ls "/data/photos/$ID" | wc -l'
   ```

   It prints the number of files in that one account's folder (an error says there is no such folder: nothing to do). When the number is what you expect, remove the folder:

   ```
   cd ~/web && docker compose exec -T -e ID=<id> server sh -c 'case "$ID" in ""|*[!0-9]*) echo "bad id"; exit 1;; esac; rm -rf -- "/data/photos/$ID"'
   ```

   Then the same for the card copies' folder, `-<id>` (the `--` after `rm -rf` is what lets a name that starts with `-` through):

   ```
   cd ~/web && docker compose exec -T -e ID=<id> server sh -c 'case "$ID" in ""|*[!0-9]*) echo "bad id"; exit 1;; esac; ls "/data/photos/-$ID" | wc -l'
   cd ~/web && docker compose exec -T -e ID=<id> server sh -c 'case "$ID" in ""|*[!0-9]*) echo "bad id"; exit 1;; esac; rm -rf -- "/data/photos/-$ID"'
   ```

   Only these two folders of the id, never `/data/photos` itself.
3. **Check that nothing is left.** The dashboard's folder `photos/` no longer lists `<id>/` nor `-<id>/` (reload the page). On the server, `cd ~/web && docker compose exec -T server dotnet server.dll admin photos-move --account <id>` must print `account <id>: local 0 files 0 bytes, in the bucket as is 0, superseded in the bucket 0, missing 0, different 0, only in the bucket 0`, and `docker compose exec -T server ls /data/photos/<id>` and `ls /data/photos/-<id>` must each say that it does not exist (`admin photos-move` does not look at the card folder).

**Do this before that id can be restored again.** An account's server id is never reused, but a restored user id is freed by the account's delete, and the community server clears `photos/<id>/` when a restore takes a free user id, so a later restore does not inherit leftovers. They still hold the deleted player's pictures: clear both (steps 1 and 2) the same day. A delete whose last picture pass failed leaves pictures behind (the account then shows `only in the bucket` in the next dry run); this by-hand cleanup is the safety net.

If `photos-check` fails at `delete-many` (the batch delete an account's deletion uses), fix that first (the token's permission or address filter) or the next deletion leaves objects behind again.

### Cost of the bucket

Cloudflare's price page of 2026-12: storage $0.015 per GB-month ($0.0185 from 2027-03-15 for an existing subscription; 10 GB a month are free); Class A operations (PUT, LIST, COPY) $4.50 per million (1 million free a month); Class B operations (GET, HEAD) $0.36 per million (10 million free a month); egress is free, and so are deletions. At 17 GB now and about 20 GB more a month that is about $0.1 a month today and about $1.2 a month after three months. The move itself is about 295,000 PUTs, inside the free Class A; the reads of the sampled traffic are about 1 million a month, inside the free Class B. The dashboard's R2 overview shows storage and the two classes of operations (with a delay of up to an hour), and **Billing**, **Billable Usage** the money; the alert of step 10 is the one that tells without looking.

### Security

- The key lives in `~/server/settings.json` on the VPS and nowhere else: not in the repository, a workflow, an issue, `.env` or a log (an error of the bucket names the operation, the HTTP status and the S3 error code, never a key, a name or a signature; the block is never printed). The server's other secrets are in the same file.
- The token's scope is the limit of a leak: Object Read & Write on one bucket, from the VPS's address. The bucket has no public address, so a picture is reachable only through the server, which applies the visibility rules per request (a banned owner's pictures answer 404 at once; a signed link would not). After a ban for a picture, also purge its URL in Cloudflare: a cached copy can stay reachable for up to 4 hours.
- **Never in staging.** The staging server refuses a file with a `photo_store` block, so a copy of production's data cannot delete real pictures ([The staging settings.json](#the-staging-settingsjson), [server.md](server.md#staging)). Staging has its own empty local folder.
- **Rotate the key** (a leaked or lost one): create a **new** token as in step 2, put its keys in `settings.json` (copy the file first), run `photos-check`, restart the server (step 7 of [Switch to the bucket](#switch-to-the-bucket)), check that a picture still opens, **then** delete the old token in the dashboard. The old key keeps working until it is deleted, so the order loses no picture. The restart is needed because the keys are read at start only.

## Backups in R2

The daily copies of `state.db` ([Backups](#backups)) can also go to a private Cloudflare R2 bucket of their own, so that a lost disk, a deleted VPS, a bad `rm` or a compromised host does not take the live database and every backup with it. Without the `backup_store` block of `settings.json` nothing changes (and in development, tests, the emulator and [staging](#staging), which never get the block). With it, `server-backup`'s daily run sends each new copy to the bucket, checks it there and only then lets older local copies go ([With the bucket](#backups-with-the-bucket)); players see nothing. The bucket is a **separate** bucket with a **separate** token, used only by this job: a leaked picture key cannot touch the backups and a leaked backup key cannot touch the pictures ([Picture storage (R2)](#picture-storage-r2)). The job **never deletes in the bucket**: a **lock rule** keeps every object from being deleted or overwritten for 7 days, by any key (the job's own included, so a bug or a stolen key cannot erase the history), and a **lifecycle rule** deletes it after 8 days. Expiry is Cloudflare's job.

Why: on 2026-12-15 the volume `serverbackups` held 19 GB of the VPS's 96 GB disk: seven daily copies of about 1.6 to 1.9 GB each and about 5.6 GB of pre-deploy copies, all on the disk of the database they protect. With the bucket the volume keeps the newest 2 daily copies (the pre-deploy copies have their own rule, [above](#pre-deploy-copies)), so the older daily copies, up to five of the seven, are freed. The commands run in `~/web` on the VPS as `deploy`, in the `server-backup` service (it mounts `/backups`); `admin backups-check`, `backups-list` and `backups-pull` are described in [server.md](server.md#backup-admin-commands).

What a run does, in order: it makes the local copy first, always (`state-<yyyymmdd>.db`, as before); then, for each daily copy of the volume that the bucket is not proven to hold (newest first), it reads the file once for its MD5, sends it as **one** `PUT` to `backups/state-<yyyymmdd>-<HHmmss>.db` (`<HHmmss>` is the UTC time of the file's last write; the PUT carries `Content-MD5`, so R2 refuses a corrupted body, and `If-None-Match: *`, so a key is written once), asks the bucket for the object's size and ETag (the ETag of a single PUT is its MD5) and compares both with the file, and writes the note `<copy>.offsite` beside the copy (JSON: the key, length, MD5, the copy's time and the upload's time); last, it prunes. A copy is **verified** when its note is readable, its length and time are the copy's and a fresh look at the bucket gives the same size and MD5: the prune never relies on an older answer. A PUT on R2 takes at most 5 GiB and multipart upload is not built, so a copy over 5 GiB is not uploaded ([below](#the-daily-backup-run-log-lines-and-alerts)).

### Switch on the upload

Everything here is the operator's, by hand. Steps 1 to 3 are in the Cloudflare dashboard, from step 4 on nothing is uploaded until the block is in `settings.json`.

**1. The bucket** (**R2 object storage**, **Create bucket**): the name `<backup bucket>` (3 to 63 lower-case letters, digits and `-`, not the picture bucket's), **Location**: specify the jurisdiction **European Union (EU)**. Leave **Public access** off: no `r2.dev` address, no custom domain. The endpoint is `https://<account>.eu.r2.cloudflarestorage.com`, as for the pictures (`<account>` is the Cloudflare account id). The bucket's settings page must show no public development URL and no custom domain.

**2. The lock rule and the lifecycle rule**, on the bucket, **Settings** tab. **Bucket lock rules**, **Add rule**: a name, **no prefix** (the whole bucket), retention **7 days**, **Save changes**. **Object lifecycle rules**, **Add rule**: a name, no prefix, delete uploaded objects after **8 days** (longer than the lock: the lock wins where they meet, an object is deleted only when its lock has ended), **Save changes**. The days count from the upload. With the lock a delete or an overwrite of a backup is refused by the bucket (HTTP `409` with the code `ObjectLockedByBucketPolicy`) for 7 days, whatever the key, and a mistake in the bucket is kept as well as a good copy: a damage or a deletion must be noticed within 7 days. A bucket with a lock rule cannot be emptied or deleted before the rule is removed. The maintainer's other option is a 30-day lock with a 35-day lifecycle ([How long a copy stays](#how-long-a-backup-copy-stays), [Cost](#cost-of-the-backup-bucket)); change the two days here and the text below follows.

**3. The API token** (R2 overview, **Account Details**, **API Tokens**, **Manage**, **Create Account API token**): a **second** token, not the picture bucket's. Permission **Object Read & Write**, **Specify bucket(s)**: `<backup bucket>` alone, **Client IP Address Filtering**: the VPS's address (`curl -4 -s https://cloudflare.com/cdn-cgi/trace` on the VPS prints it as `ip=`; add its IPv6 address too when it connects over IPv6), no end date. An object token cannot change the bucket's rules: only the dashboard and a token with bucket-configuration rights can, so a stolen job key cannot remove the lock. Copy the **Access Key ID** and the **Secret Access Key** at once and **keep both off the VPS too** (the operator's password manager): `settings.json` on the VPS is lost with the VPS, and [the disaster recovery](#disaster-recovery-on-a-new-vps-from-r2) needs them.

**4. Deploy the release that carries the upload** ([Deploys](#deploys)) with `settings.json` unchanged: nothing is uploaded and 7 copies are kept, as before. The deploy recreates `server-backup` on its new network. Check: `docker compose ps` shows `server-backup` running, and `docker compose logs --tail 50 server-backup` shows the line `backup: /backups/state-<yyyymmdd>.db` of its first run.

**5. The block, and the check of the keys.** Keep the file as it was, then add the block (JSON: a comma after the entry before it):

```
cd ~/server && cp settings.json settings.json.bak-pre-backup-r2 && nano settings.json
```

```
"backup_store": {
  "endpoint": "https://<account>.eu.r2.cloudflarestorage.com",
  "bucket": "<backup bucket>",
  "access_key_id": "<key id>",
  "secret_access_key": "<secret>",
  "keep_local": 2
}
```

The four texts are required, `keep_local` is optional (a whole number from 1 to 30, default 2: how many of the newest daily copies stay on the VPS), no other key is accepted, `endpoint` is an `https` address with a host and nothing after it, and an empty text counts as unset. A wrong key or value stops `serve` and every `admin` command with a message that names `backup_store.<key>` and never a value, and it stops the daily backup itself: `backup --offsite` then exits 3 before it makes any copy, so **no local copy is made that day and no alert is sent**; the only sign is the loop's line `backup failed` in `docker compose logs --tail 50 server-backup` (and the message above it). After every edit of the block run `admin backups-check` below, which prints the same message, and look at that log once after the next run. The job reads the block at the start of each run (a run is a new process); the running server ignores it until its next start, where a wrong block stops it. Check the keys against the bucket from the running container, which is where the job will use them (and from the address the filter lists):

```
cd ~/web && docker compose exec -T server-backup dotnet server.dll admin backups-check
```

It prints `backups-check: <account>.eu.r2.cloudflarestorage.com, bucket <backup bucket>`, then one line per step with its time, `put: ok`, `head: ok` (with `256 bytes, md5 equal`), `get: ok`, `list: ok`, and `delete: refused (the bucket lock is active), <n> ms`, and ends `backups-check: ok; the probe object stays in the bucket until the lifecycle rule expires it` with exit code 0. **`delete: refused` is the wanted answer**: the lock is on. The probe is the object `backups/check-<yyyymmdd>-<HHmmss>-<random>.txt` (256 bytes); `backups-list` does not show it and the lifecycle rule removes it. A failure prints `<step>: FAILED: ...` to stderr (the step, the HTTP status and the S3 error code, never a key) and exits 2; the usual causes are `403 AccessDenied` (the token is not scoped to this bucket, lacks Object Read & Write, or the VPS connects from an address the filter does not list) and `404 NoSuchBucket` (a wrong `bucket` or `endpoint`). If the delete is **accepted** it prints `WARNING: delete accepted: the bucket has no lock rule, a key can delete backups` and exits 2: the lock of step 2 is missing, fix it before going on. Without the block it says so and exits 1.

**6. The first upload.** First take the "before" figures for step 7: `cd ~/web && df -h / && docker compose exec -T server-backup ls -la /backups`. Then run the job now instead of waiting for its next turn (the restart ends the sleep of its loop) and follow its log until the run is over (the `backup prune:` lines, or `backup upload failed:` lines when something is wrong; Ctrl-C ends the follow, not the job):

```
cd ~/web && docker compose restart server-backup
docker compose logs -f --tail 50 server-backup
```

The log has `backup: /backups/state-<yyyymmdd>.db`, then a `backup upload: backups/state-<yyyymmdd>-<HHmmss>.db <bytes> bytes md5 ok` line for every daily copy of the volume, newest first: **the first run sends all of them** (up to seven, about 13 GB, each read twice), so watch the server's log for `write lock held` meanwhile ([The database in memory](#the-database-in-memory)) and move the job to a quiet hour if it appears. The older copies go up with their upload date, so they stay in the bucket 8 days from **now**, not from the day they were made. Then:

```
cd ~/web && docker compose exec -T server-backup dotnet server.dll admin backups-list
```

It prints one line per backup, `backups/state-<yyyymmdd>-<HHmmss>.db  <bytes> bytes  <yyyy-mm-ddTHH:mm:ssZ>  md5 <md5>`, in key order, and `<n> objects, <bytes> bytes`; the sizes are the local files' (`ls -la /backups`, where every copy now has its `.offsite` note). Then bring one back into a scratch folder and run the [restore drill](#restore-drill-from-a-pulled-copy) on it, once:

```
cd ~/web && docker compose exec -T server-backup sh -c 'mkdir -p /backups/drill'
docker compose exec -T server-backup dotnet server.dll admin backups-pull <yyyymmdd> --to /backups/drill
```

It prints `backups-pull: /backups/drill/state-<yyyymmdd>-<HHmmss>.db <bytes> bytes md5 ok`. The file is written as `<file>.<random>.part`, compared with the object's size and MD5 and renamed (the leftovers of an interrupted pull of the same file are deleted first); the folder must exist, and the pull needs the object's size **plus 1 GiB** free in the folder and refuses (exit 1) a name that exists, so it never overwrites. When several backups of that day exist the newest is pulled and the others are named in the output (`--key backups/<name>` pulls one). Run the drill (below), then `docker compose exec -T server-backup rm -r /backups/drill`.

**7. The first pruning**, in the same run as step 6, and in every run after it: with `keep_local` 2 every copy older than the newest 2 goes, each only because the bucket was just proven to hold it (`backup prune: removed state-<yyyymmdd>.db`; a copy it could not prove stays and the line is `backup prune: kept state-<yyyymmdd>.db: not verified in the bucket`). When step 6's log has ended (the last `backup prune:` line is there; the first run takes minutes, each copy is read twice), take the "after" figures and compare them with step 6's:

```
cd ~/web && docker compose exec -T server-backup ls -la /backups
df -h /
```

The volume holds the newest 2 daily copies (and their notes), the `pre-*` and `post-*` folders and nothing else. What comes back is the daily copies beyond those 2 (up to five, each about the size of one copy in the `ls` above). Write the two `df` lines in the closing comment of the issue.

**8. The pre-deploy copies** need no step: the job keeps [the 3 newest](#pre-deploy-copies).

**9. The usage alert.** The account-wide **Billing**, **Billable Usage** alert of step 10 of [Switch to the bucket](#switch-to-the-bucket) covers this bucket too (it is a dollar threshold on the account); make one if there is none. The bucket's storage and operations are in the dashboard's R2 overview ([Cost of the backup bucket](#cost-of-the-backup-bucket)).

**10. The alert's webhook.** Alerts go to the `review_webhook` of the same `settings.json`; without it a failed upload is only a line in the log (`backup alert not sent: review_webhook: not set`). Check that it is set ([server.md](server.md#run-it)).

### The daily backup run: log lines and alerts

The loop is `while true; do dotnet server.dll backup /backups 7 --offsite; case $? in 0) prune ;; 1) if dotnet server.dll backup /backups 7; then prune; else echo backup failed; fi ;; 2) prune; echo backup failed ;; *) echo backup failed ;; esac; sleep 86400; done` (`prune` keeps [the 3 newest pre-deploy copies](#pre-deploy-copies)): it runs at the container's start (so after every deploy) and every 24 hours, and `docker compose logs --tail 50 server-backup` shows it. A sound run prints:

```
backup: /backups/state-<yyyymmdd>.db
check-in backup ok: sent
backup upload: backups/state-<yyyymmdd>-<HHmmss>.db <bytes> bytes md5 ok
check-in backup-offsite ok: sent
backup prune: removed state-<yyyymmdd>.db
```

The `check-in` lines, only with `sentry_dsn`, say that the run told the error tracking service how it went ([Monitoring](#monitoring)). `backup prune: removed` appears once for each older copy that left the volume, and `backup prune: kept <file name>: not verified in the bucket` once for each older copy that stayed (so while a copy is unverified it is repeated in every run). The failure lines, on stderr:

| Line | Meaning |
|---|---|
| `backup upload failed: <file name>: <why>` | the copy stays on the volume, unverified; `<why>` is the exception type and message (at most 200 characters, never a key), such as `R2Exception: R2 PutObject: HTTP 403 AccessDenied` |
| `backup upload skipped: <file name>: <bytes> bytes is over the single-PUT limit (<limit> bytes)` | a copy over 5 GiB: not sent, kept |
| `backup alert not sent: <why>` | the alert could not be posted (`review_webhook: not set`, not an `https` URL, a failed post) |
| `backup failed` | the loop's own line: the run exited with 2, 3 or another code (a refused command line, exit 1, is not that: it makes the plain copy, below) |
| `check-in <monitor> <status> not sent: <why>` | 3 tries failed; `<why>` is the HTTP status or the exception type, never the address. The exit code is as it would be without it |

The command's exit codes: 0 done; 1 a wrong command line, or settings.json unreadable **without** `--offsite` (an image from before `--offsite` also answers 1, so the loop then makes the plain copy: the fallback of [Rollback](#rollback)); **2 the local copy exists but an upload failed**; **3 settings.json cannot be read with `--offsite`, nothing was done** (so the loop never takes it for the older image); any other code is a runtime error, such as a failed local copy. Only 0 and 1 leave the loop quiet. With `sentry_dsn` the run also checks in with the error tracking service ([Monitoring](#monitoring)): a check-in never changes the exit code. A `backup` check-in `error` can also mean that the copy was made and the rotation of the older ones failed (only without `backup_store`): the log then has `backup: <copy>` above the exception. A key that is already in the bucket (an upload that landed and was not noted, a run cut off between the PUT and the note, or a copy of the same second; with the lock on, R2 answers such a write `409 ObjectLockedByBucketPolicy`) is not an error: the job looks at the object (size and MD5) and notes the copy, and a different object under that key is a failure (`the key exists with other bytes`). A copy replaced the same day (a second run, a deploy) loses its `.offsite` note first, so the old proof never covers the new bytes; the new copy goes up under its own key.

**The alert**: one message per run, to `review_webhook`, one block per problem, in the layout of [Discord alerts](server.md#discord-alerts), at most about 1,900 characters (the rest is `and <n> more in the log`):

```text
💾 **Backup upload failed**
file: state-<yyyymmdd>.db
why: R2Exception: R2 PutObject: HTTP 403 AccessDenied
run: `docker compose logs --tail 50 server-backup`
```

The titles: `Backup upload failed` (`file`, `why`), `Backup too big for one upload` (`file`, `size`, `limit`) and `Backup near the upload limit` (`file`, `size`, `limit`: a copy of 4 GiB or more was sent, so about a fifth of the room is left). The alerts report upload problems only: a failed local copy and a job that does not run at all (the container is stopped) post nothing to the webhook. Those are what the monitors report ([Monitoring](#monitoring), with `sentry_dsn`); without them the operator's check is `admin backups-list` (the newest object is from today or yesterday).

<a id="a-failed-upload"></a>**A failed upload**: no daily copy that the bucket does not hold is deleted (the next run tries every one of them, and their pruning resumes when it works). The `pre-*` and `post-*` folders are still cut down to [the 3 newest](#pre-deploy-copies) of each. **Unverified copies are never deleted**, however old, and the keep-7 rotation does not run with the block: during an outage or a revoked or deleted key about 1.9 GB a day piles up on the disk that holds `state.db`, and the daily alert is the only warning of it (a stopped container posts none: only the [monitors](#monitoring) report the silence). Check the disk at every alert: `cd ~/web && docker compose exec -T server-backup ls -la /backups` and `df -h /`. When the cause cannot be fixed in time, the way out is **removing the `backup_store` block** ([Rolling back the upload](#rolling-back-the-upload)): the old keep-7 rotation returns at the next run and deletes the copies beyond the newest 7, unverified ones included, so pull what you still want from the bucket first. Read the log lines, run `admin backups-check` and fix what it names (a token that was rotated or deleted, a VPS address the filter does not list, a typo in the block, no network). To not wait for the next run: `cd ~/web && docker compose exec -T server-backup dotnet server.dll backup /backups --offsite` (it also makes a new copy of today). **A copy over the limit**: the alert `Backup near the upload limit` is the time to file the issue for the multipart upload; `Backup too big for one upload` means the copy stays on the volume (never pruned) until that is built, so free space meanwhile (the pre-deploy copies first, [above](#pre-deploy-copies)).

### Restore drill from a pulled copy

The drill of [Backups](#backups) with the pulled file: the same block, the file name in the `cp`, on a scratch volume:

```
cd ~/web && set -a && . ./.env && set +a
docker volume create drill
docker run --rm --user 0 -v drill:/data -v web_serverbackups:/backups:ro -v "$SERVER_DIR:/srv:ro" --entrypoint sh $SERVER_IMAGE:$SERVER_TAG -c 'cp /backups/drill/state-<yyyymmdd>-<HHmmss>.db /data/state.db && dotnet server.dll backup /tmp/check 1'
docker volume rm drill
```

It prints `backup: …` when the pulled file is sound. A pulled file is not a daily copy (its name has the time), so no rotation counts or deletes it and [staging's reset](#reset-the-data) never reads it: delete the scratch folder when the drill is done.

### Rolling back the upload

Remove the block (`cd ~/server && nano settings.json`, or `cp settings.json.bak-pre-backup-r2 settings.json` when nothing else changed since) and `cd ~/web && docker compose restart server-backup`: the run is the old one again, nothing is uploaded and the newest 7 copies are kept (the volume has 2 until the days make up the rest). Mute or delete the `backup-offsite` monitor first ([Monitoring](#monitoring)): a run without the block sends it nothing. **Before removing the block, copy off the VPS the copies the bucket does not hold**: they are exactly the unverified ones (no `.offsite` note beside them in `ls -la /backups`, or absent from `admin backups-list`), and the keep-7 rotation deletes the ones beyond the newest 7: `cd ~/web && docker compose cp server-backup:/backups/state-<yyyymmdd>.db .`, then `scp` it away. What the bucket holds can still be pulled afterwards only with the block (the commands need it), so pull first what you want from there. The notes `<copy>.offsite` beside the kept copies are harmless and leave with their copies. The bucket keeps what it holds until the lifecycle rule expires it (8 days, and no key can delete it earlier); delete the token in the dashboard when the block is gone, and, to delete the bucket, remove its lock rule first. A rollback of the **image** to one from before this is in [Rollback](#rollback).

### Disaster recovery on a new VPS from R2

What a backup holds is `state.db` and nothing else: the players' progress, as of the newest copy (the hours since it was made are gone, at most a day). What it does not hold, and what each costs:

| Not in the backup | Where it is, and what its loss costs |
|---|---|
| `settings.json` of `SERVER_DIR`, with both blocks (`photo_store` and `backup_store`) and every other secret | on the VPS only: the **first** thing to have, **the one thing the bucket cannot give back**. The keys of the two buckets are also in the operator's password manager (step 3); a lost token can be made again in the dashboard, the bucket does not change |
| `state.db.jwtkey` in the volume `serverdata` | the key of the signed tokens, the sealed Discord tokens and the reward ledger's hashes ([the key file](#discord-linked-roles)); lost, the server makes a new one at its first start: players sign in again, linked players link Discord again, the ledger matches nothing (a reward could be paid a second time) and the stored pictures' links cannot be made again. Copy it off the VPS once (`cd ~/web && docker compose cp server:/data/state.db.jwtkey ./state.db.jwtkey`, then to the password manager) |
| the data files `catalogue.json`, `avatars.json`, `challenges.json`, `mission_rules.json`, `mission_areas.json`, and `spawn.json`, `named_animals.json` | in `/data` and `~/server/data-files/` on the VPS ([Data files](#data-files-of-the-community-server)): the operator's PC copy puts them back; the server warns at start for each missing one, and without `named_animals.json` ids given again could make a stored harvest count for another animal |
| `restores/` and `refused/` | the players' backup zips kept for the operator: lost, what the operator's commands read from them is gone (a player can upload the zip again) |
| `evidence/` | the archives of deleted held or banned accounts: the volume holds the only copy, so this is gone for good |
| the claims archive `/data/archive/archive.db` | made on the operator's PC, which keeps the copy that counts: copy it back |
| `reports/` | the players' problem reports: at most the last 30 days, deleted after that anyway |
| the pictures | not on the volume: they are in their own bucket (`photo_store`, [Picture storage (R2)](#picture-storage-r2)) and survive the VPS; the new VPS needs the same block |

The steps, in order:

1. **Have the operator's copy of `settings.json`** and the two token keys. Make the new VPS as in [VPS prerequisites](#vps-prerequisites) and steps 1 and 2 of [First start](#first-start) (`~/web/`, `.env`, `certs/`, `sites/`, `~/server/` with `settings.json`, `install/` and `images/`, the firewall and the DNS of the new address), and **stop there: no `docker compose up`** (step 3 of First start comes last, in step 5 below). **The new VPS has another address, and both tokens are filtered to the old one**: in the dashboard add the new address to each token's **Client IP Address Filtering** (or make new tokens and put their keys in `settings.json`), or every request answers `403 AccessDenied`.
2. **Put `state.db.jwtkey` and the data files back before any server starts** (else the first start makes a new key): copy them from the operator's copies into `~/server/` (`state.db.jwtkey`, `data-files/`; `chmod 644` them for now), then, as the server's own user (so the files belong to it; compose makes the volume with the image's ownership of `/data`, user 1654, the `APP_UID` of the base image that the `Dockerfile` and every command of this page use):

   ```
   cd ~/web && docker compose run --rm --no-deps --entrypoint sh server-backup -c 'cp /srv/state.db.jwtkey /data/ && chmod 600 /data/state.db.jwtkey && cp /srv/data-files/*.json /data/'
   ```

   Then `rm ~/server/state.db.jwtkey` (the key stays only in the volume and the password manager). A volume that was made by hand (`docker volume create`) or by a root container is owned by root, and Docker does not change the owner of a volume that already holds files: fix it once with `docker run --rm --user 0 -v web_serverdata:/data alpine chown -R 1654:1654 /data` or the first write of the server fails.
3. **Start nothing yet.** A server started now would run on an empty database: its first pass of the IP bans would delete every Cloudflare IP Access rule of ours, the site would serve an empty database and hand out new account ids that the restore then reuses, and `server-backup`'s first run would send an empty copy of today to the bucket. The `docker compose run --rm --no-deps` of the next steps creates the volumes and the network `egress` itself and starts nothing else.
4. **List and pull** (the image is the server's; `run` starts a container of the `server-backup` service, so the volume `/backups` and the network `egress` are the service's, and `--no-deps` starts nothing else):

   ```
   cd ~/web && docker compose run --rm --no-deps --entrypoint dotnet server-backup server.dll admin backups-list
   docker compose run --rm --no-deps --entrypoint dotnet server-backup server.dll admin backups-pull <yyyymmdd>
   ```

   Take the newest date of the list (the last backup line, above the `<n> objects` total), or the one before a damage you found late; of several copies of a day the newest is pulled and the others are named in the output (`--key backups/<name>` picks one). The file is `/backups/state-<yyyymmdd>-<HHmmss>.db`, verified.
5. **The restore drill** on it, if there is time ([above](#restore-drill-from-a-pulled-copy), with `/backups/` and no `drill/`), then **[Restore for real](#backups)** with that file as the copy (nothing runs yet, so its `docker compose stop` has nothing to stop), including the check of the IP bans before `up -d`. That `docker compose up -d`, its own step, is the first start of the stack (step 3 of [First start](#first-start)): the server starts on the restored database, and `server-backup`'s first run makes today's copy of it and sends it (`backup upload:` in its log).
6. **Put the rest back**: the claims archive, `evidence/` and the other files of the table from the operator's copies; check the log of the server's start for the data files; sign in, open a profile and a picture. Check the recovered server with `curl -s https://<domain>/stats/game`, or on the VPS `curl -ks -w '%{http_code}\n' --resolve <domain>:443:127.0.0.1 https://<domain>/stats/game` (`-k` because Caddy serves the Cloudflare origin certificate, which `curl` does not trust: without it the call fails with exit 60 and `-s` prints nothing): the route answers only for the website's host, so the container's port or the VPS address with another `Host` gives 404 even when all is right. It answers only when `offline_mode` is `false` in `settings.json` and `install/` holds the connect sample (`game/json_connect_results.json`); without either it answers 404, which means `settings.json` or `install/` is not the operator's copy: fix that before players come back. The rollout's health probe counts a 404 as an answer, so it does not catch this.

**Without the server image** (it cannot be pulled): any machine with `curl` 7.75 or later reaches the bucket with the key. The listing is XML, the object's ETag is its MD5:

```
curl -f --aws-sigv4 "aws:amz:auto:s3" --user "<key id>:<secret>" "https://<account>.eu.r2.cloudflarestorage.com/<backup bucket>?list-type=2&prefix=backups/state-"
curl -f --aws-sigv4 "aws:amz:auto:s3" --user "<key id>:<secret>" -o <file> https://<account>.eu.r2.cloudflarestorage.com/<backup bucket>/<key>
curl -sI --aws-sigv4 "aws:amz:auto:s3" --user "<key id>:<secret>" https://<account>.eu.r2.cloudflarestorage.com/<backup bucket>/<key> | grep -i '^etag'
md5sum <file>
```

The two must be the same 32 digits. Put the file in the volume (`docker run --rm --user 0 -v web_serverbackups:/backups -v <folder>:/in:ro --entrypoint sh alpine -c 'cp /in/<file> /backups/'`) and go on from step 5. The secret is then in that shell's history: clear it.

### How long a backup copy stays

A daily copy holds what the database held: among it the hunts' IP addresses (cleared from the database after 14 days) and the accounts that are deleted afterwards (a deletion does not reach a copy). With the default rules (7-day lock, 8-day lifecycle) a copy leaves the bucket 8 days after its upload (Cloudflare removes an expired object typically within 24 hours of its expiry), and no key can remove it earlier; locally only the newest `keep_local` stay once uploaded. So a deleted account's data leaves the backups within about a week and a day, the same week as the seven local copies before, and an address stays in the backups up to about 22 days (14 in the database plus 8; about 21 before) **while the uploads work**. The 8 days count from the **upload**, not from the copy's day: a copy uploaded late (after an outage, or the older copies of the first run, step 6) stays 8 days from that upload. And a copy the bucket could not be proven to hold is never deleted from the volume, so during an outage or with a revoked key the bound is the outage's length plus the days until the next verified run, then the 8 days in the bucket; removing the block ends it ([A failed upload](#a-failed-upload)). The privacy page says that backups and test copies hold a deleted account's data until they are replaced or deleted (`Data.Delete.Records`), names no provider for the backups beyond "storage" (`Data.Helpers.Text`) and names one period, three months at most after their last use, for IP addresses, sign-in data and error data (`Data.Keep.Text`). In the daily copies an address is at most about 22 days old (14 in the database plus 8 in the bucket), inside that while the uploads work, and the backup sentence names no period, so the page needs no change. With the maintainer's other option (a 30-day lock and a 35-day lifecycle) a copy stays about five weeks and no key can delete one earlier, an address about 49 days and a deleted account's data about 35 days: the page's sentence and its translations must then be read again in all 19 languages before the lock is set, and the provider named as the backup storage, as the pictures' was. The three months cover the `pre-*` and `post-*` copies too, which stay until 3 newer ones replace them, not for a number of days: [remove the old ones by hand](#old-copies).

### Cost of the backup bucket

Cloudflare's price page of 2026-12 ([the pictures' bucket](#cost-of-the-bucket) has the rates): storage $0.015 per GB-month ($0.0185 from 2027-03-15 for an existing subscription; the first 10 GB a month are free), Class A operations (PUT, LIST) $4.50 per million, Class B (GET, HEAD) $0.36 per million, with 1 million and 10 million free a month; egress and deletions are free. With the default rules the bucket holds about 8 days of copies, one or two a day (a deploy day makes a second) of about 1.9 GB: **15 to 30 GB, $0.1 to $0.4 a month**. The operations are a handful a day and far inside the free ones; the first run reads each local copy twice on the VPS, which costs time, not money. The 30-day lock and 35-day lifecycle would hold about 66 GB or more, **$0.8 to $1.5 a month**, rising with the database. The dashboard's R2 overview shows the bucket's storage and operations.

### Security of the backup bucket

- The key lives in `~/server/settings.json` on the VPS and in the operator's password manager, nowhere else: not in the repository, a workflow, an issue, `.env` or a log (an error names the operation, the HTTP status and the S3 error code, never a key, a name or a signature; the block is never printed).
- The token's scope is the limit of a leak: Object Read & Write on this one bucket, from the VPS's address; the job's code never deletes in the bucket (`admin backups-check` is the only code that tries a delete, to prove the lock), and the lock refuses it anyway.
- **`server-backup` is the one container with a way out**, used for the bucket, the alert webhook and the check-ins to the error tracking service ([Monitoring](#monitoring)): it is alone on the plain network `egress` (an outbound bridge with no destination allowlist: those three are what it uses, but the network does not limit it to them; not `internal`, no fixed address, nothing else on it), so it reaches neither `web` nor `server`, and its hardening stays (`cap_drop: [ALL]`, `no-new-privileges`, `init: true`).
- **Never in staging.** The staging server refuses a file with a `backup_store` block: a staging copy with the key could read every player's data from the bucket ([The staging settings.json](#the-staging-settingsjson), [server.md](server.md#staging)). The staging reset reads the newest **local** copy and refuses one more than a day old, as before.
- **Rotate the key** (a leaked or lost one): make a **new** token as in step 3, put its keys in `settings.json` (copy the file first), run `admin backups-check`, and the next run uses it; **then** delete the old token in the dashboard. The old key keeps working until it is deleted, so the order loses no copy.
- The lock cannot be undone by a mistake: a wrong copy stays in the bucket until its lock ends. That is the point; the 7 days are the time to notice a fault.

## The database in memory

A write transaction that reads a page of `state.db` the host no longer holds in memory waits for the disk while it holds the write lock, and every heartbeat waits behind it (`write lock held` in the log, [server.md](server.md#accounts)). Anything that reads gigabytes on the VPS pushes the database out of the host's page cache: a copy of `/data` taken from outside (the restores folder, and the photos folder until [the pictures are in the bucket](#picture-storage-r2), are tens of GB), the daily backup and, with the `backup_store` block, its upload (each copy is read twice, once for its MD5 and once to send it, and the first run after the block is set sends every copy on the volume: up to seven, about 13 GB; [Backups in R2](#backups-in-r2)), a search through weeks of the journal. In December 2026, after the disk's latency rose from under 1 ms to 2 to 12 ms per request, a database a third in memory held the lock 0.5 to 6 s several times an hour, and one fully in memory held it at most once in half an hour, under 1 s, at the same load (#1785).

A start (or `admin migrate`) that has to fill a table from every account's data reads the database itself first, once from front to back (`read ahead: ... of the database in ... s` in the log): the fill reads pages all over the file under the write lock, several times slower from the disk than from memory. It reads nothing when the file is larger than the free memory, and stops after 30 s.

`server-warm` reads `state.db` once a minute (read-only, no network), which keeps it in memory: a pass over the 2 GB file takes about 1.4 s, 0.7 s of it CPU, when it is there, and reads back what was pushed out when it is not. Check: no `write lock held` line during and after a large copy. `docker stats` may show about 2 GB of memory for `server-warm`: the page cache it reads is counted against its container. Never give it a memory limit below the size of the database, or the cache it keeps is dropped.

## Missions audit

Once a day a cron line of the `deploy` user writes the server's `admin missions-stuck` ([server.md](server.md#missions)) to a file on the VPS: `~/web/reports/missions-stuck-<date>.txt` (the objectives players attempt and nobody completes), the date in UTC, kept 30 days. `admin missions-audit` is run by hand. The daily files are read on demand: when a player says a mission does not complete, grep the newest stuck file for its mission id to see which condition refused the attempts and the values it saw; compare the two newest files to see what is new. The script, `~/web/missions-audit.sh`:

```
#!/bin/sh
# Daily: the disk, then the stuck report as ~/web/reports/missions-stuck-<UTC date>.txt (kept 30 days). Each tells its monitor (docs/deploy.md#monitoring).
cd ~/web || exit 1
check_in() {
  docker compose exec -T server-backup dotnet server.dll check-in "$1" "$2" </dev/null ||
    docker compose run --rm --no-deps -T --entrypoint dotnet server-backup server.dll check-in "$1" "$2" </dev/null
}
used=$(df -P / | awk 'NR == 2 { print $5 + 0 }')
if [ "${used:-100}" -le 85 ]; then check_in disk ok; else check_in disk error; fi
mkdir -p reports && d=$(date -u +%F) || exit 1
status=ok
timeout 52m docker compose exec -T server timeout -k 30 50m dotnet server.dll admin missions-stuck </dev/null > reports/missions-stuck-$d.txt 2>&1 || status=error
check_in missions-stuck $status
find reports -name 'missions-*.txt' -mtime +30 -delete
```

The crontab line (`crontab -e` as `deploy`):

```
0 6 * * * sh ~/web/missions-audit.sh >> ~/web/missions-audit.log 2>&1
```

The script checks in for two [monitors](#monitoring): `disk`, `ok` while `/` is at most 85% full, sent first so that nothing later can hold it back; and `missions-stuck`, `ok` when the command ended with 0 within 50 minutes (the inner `timeout` ends the command in the container, the outer one a Docker client that hangs). It sends from `server-backup`, the container with a way out; when `exec` fails (the container is down), from a one-off container of that service.

`sh ~/web/missions-audit.sh` by hand writes today's file and checks in at once (26 minutes on 2026-12-25; the time grows until [#2425](https://github.com/Hunter-Resurgence/hunter-resurgence/issues/2425) is done). The report only reads the database, so it runs in the live container. The stuck file uses the command's defaults (5 candidates), so it lists every objective worth looking up; the daily Discord post this replaced asked for 50 and was read by nobody.

## Logs

Every service logs to the host journal (`logging: *logging` in `compose.yml`, Docker's `journald` driver), so a deploy that recreates a container keeps its logs; the default `json-file` driver deletes them with the container. Read them on the VPS, as root or a member of `systemd-journal`:

```
journalctl CONTAINER_NAME=web-server-1 --since -2h        # the server; web-web-1, web-caddy-1, web-server-backup-1 likewise
journalctl CONTAINER_NAME=web-server-1 -g 'upload of account'   # every upload outcome (server.md, "Upload a backup zip")
docker compose logs server                                # the current container only
journalctl CONTAINER_NAME=web-web-1 | grep 'reported a failed render'   # browsers that could not draw a page, with their user agent
```

The lines hold client addresses and handles, so the journal keeps them at most 30 days and 5 GB in all (the drop-in of [VPS prerequisites](#vps-prerequisites)); `journalctl --disk-usage` shows the size, `journalctl | head -1` the oldest line. An entry takes about 1 KB on disk and the server writes one per request, except the successful polls of the launcher and the website ([server.md](server.md#how-a-request-is-answered)). Estimated from a 5-minute sample of live traffic on 2026-12-16 (not measured): about 16,000 lines an hour (more than 36,000 with the polls), about 0.35 GB a day, so 5 GB holds about two weeks; the size cap ends it before the 30 days. The website logs only warnings and errors of the framework's request, routing, static-file and HTTP-client categories (`src/Web/Program.cs`): at Info level they wrote about six lines per request, ten times the server's, and filled 2 GB in 10 hours. Caddy writes no access log.

## Error tracking

The website and the server can report their errors, and the server its review alerts (read limits hit, held accounts, banned sign-ins, [server.md](server.md#error-tracking)), to a Sentry project: sentry.io in its EU region, or a service that takes Sentry's events, such as a self-hosted GlitchTip. Both are off until a DSN is set, and then send no IP address, cookie, query string, request body, request header, browser type or language, exception message or trace, and an account only by its numeric id; of an alert only its kind and the account's number leave the review channel. The game's crash reports are never sent there. The Your data page tells the players, in general terms, who receives this and for how long (`Data.Helpers.Text`: the error-tracking providers; `Data.Keep.Text`: at most three months), so the project has to be set up as the text says before the DSN goes in. The operator's steps, once:

1. Create two projects (platform ASP.NET Core), one for the website and one for the server, in sentry.io's **EU** data region (chosen when the organization is created) or in a compatible service (such as GlitchTip) on the operator's own server. Copy the DSN of each (`https://<key>@<sentry-host>/<project id>`; in Sentry under **Settings** > **Projects** > the project > **Client Keys (DSN)**). A DSN is a secret of the operator's: never in the repository, a workflow or an issue; the server accepts `https` only.
2. In each project, under **Settings** > **Security & Privacy**: turn on **Prevent Storing of IP Addresses**, and keep **Data Scrubber** and **Use Default Scrubbers** on (server-side scrubbing, on top of the apps' own).
3. Retention of at most 90 days, the text's promise: in sentry.io the organization's plan sets it (check it under **Settings** > **Subscription** before turning the reports on; a plan that keeps events longer is not used); in a self-hosted Sentry `SENTRY_EVENT_RETENTION_DAYS`, in GlitchTip `GLITCHTIP_EVENT_RETENTION_DAYS` (default 90; GlitchTip v7 ignores the older `GLITCHTIP_MAX_EVENT_LIFE_DAYS`), both at most 90. A longer retention means changing `Data.Keep.Text` in the 19 languages first.
4. The website: in `~/web/.env`, `SENTRY_DSN=<website DSN>` (and `SENTRY_ENVIRONMENT=<name>` for another environment than `production`). Deploys keep the line. `docker compose up -d web` recreates the container with it. A DSN that is not of the form of step 1 (an `http` one included) stops the website's start with `SENTRY_DSN: ...`, like the server's.
5. The server: in `SERVER_DIR/settings.json`, `"sentry_dsn": "<server DSN>"` (and `"sentry_environment"`, the environment name on Sentry's events; unset: `production`). The server reads the file at start: `docker compose restart server`. A DSN that is not of that form (an `http` one included) stops the start with `sentry_dsn: ...`.
6. Check: the next failure or review alert shows as an issue of its project; a review alert is a warning named by its title (`Read limit hit`, `Held account`, ...), tagged `alert`, with the account as its user, and no request, header or context at all. An event with an IP address, a browser type or a handle in it is a bug: turn the reports off and file an issue.

`compose.yml` sets `SENTRY_RELEASE` of each container to the commit it runs (`WEB_TAG`, `SERVER_TAG`), so an issue names the deploy it started with. To turn it off, empty the line or remove the key and recreate or restart the container.

### Monitoring

The daily jobs can stop without a word, so each tells the server's error tracking project that it ran (a "check-in" of Sentry's cron monitors). The service alerts the operator when a job reports a failure or reports nothing. The code only sends: the operator creates the four monitors by hand in the project of `sentry_dsn` and sets their alerts. Without `sentry_dsn` nothing is sent.

| Monitor | Schedule | Grace | `ok` | `error` |
|---|---|---|---|---|
| `backup` | interval: every 1 day | 180 minutes | at least one copy written | the copy failed, there was no database, or (without `backup_store`) the [rotation](#the-daily-backup-run-log-lines-and-alerts) failed after the copy: the log then has `backup: <copy>` |
| `backup-offsite` (only with `backup_store`) | interval: every 1 day | 180 minutes | this run made its copy and every upload is done | an upload failed or was too big, or `backup` is `error` |
| `missions-stuck` | `0 6 * * *`, the host's time zone | 60 minutes | the [stuck report](#missions-audit) ended with 0 | it did not, or ran over 50 minutes |
| `disk` | `0 6 * * *`, the host's time zone | 60 minutes | `/` at most 85% full | above 85% |

The schedule of `backup` and `backup-offsite` is an interval, not a crontab: the loop runs every 24 hours from the container's start, so every deploy moves the hour. `missions-stuck` and `disk` run from cron and take a crontab schedule.

A run that cannot report sends nothing and shows as missed: the backup exiting 3 (unreadable `settings.json`), a killed or stopped container, a dead cron or host, an image from before the check-ins. A backup refused because another run holds the folder's lock sends nothing either: the running one reports if it was started with `--offsite`, else the day shows as missed.

- **The monitors must exist before the deploy that sends to them**: the service answers 202 to a check-in for an unknown monitor and drops it.
- Pause the monitors for a planned stop of the server or the host, and mute them before [a rollback](#rollback) to an image without check-ins.
- Do not deploy between 06:00 and 07:00: a deploy recreates the containers and ends a running stuck report. After one that did, run `sh ~/web/missions-audit.sh` again.
- A `backup --offsite` run by hand checks in like the daily one.
- The service mutes a monitor that stayed broken for 28 days: unmute it after the fix.

## Adding another site

- **Another Compose project on the same VPS:** its public service joins the external network `edge` with a unique alias, and it gets a site file in `~/web/sites/`, for example `sites/other.caddy`:

```
<other-domain> {
	tls /certs/<other-domain>.pem /certs/<other-domain>.key
	reverse_proxy other-web:3000
}
```

Its certificate files go in the same `certs/` folder, named per site. Then `docker compose exec caddy caddy reload --config /etc/caddy/Caddyfile`. An empty `sites/` folder is fine.

The `Caddyfile`'s global `servers` option applies to these sites too: for a peer in Cloudflare's ranges, `{client_ip}` is its `CF-Connecting-IP`, and `reverse_proxy` passes on that peer's `X-Forwarded-*` headers (a visitor's `X-Forwarded-Host` among them). A site that needs the client's address or a trustworthy host sets them as `(upstream)` does: `header_up X-Forwarded-For {client_ip}`, `header_up X-Forwarded-Proto {scheme}`, `header_up X-Forwarded-Host {hostport}`.

**Before the `server-X.Y.Z` deploy that ships this `Caddyfile`:** `rollout.sh` copies it and reloads Caddy with no other step, and from then on the sites in `~/web/sites/*.caddy` get a forwarded chain whose left part a visitor controls and a visitor's own `X-Forwarded-Host`. The site edits and the new global block must load together: a site that sends `X-Forwarded-For {client_ip}` and is reloaded under the old global block (no `trusted_proxies`) sends the Cloudflare edge's address for every visitor, for as long as the new block is not loaded (for good if the deploy stops early). In `~/web`:

1. Save the pair that runs now, outside `sites/` (Caddy imports every `sites/*.caddy`): `cp Caddyfile Caddyfile.before && cp -a sites sites.before`.
2. Overwrite `Caddyfile` in place (`cp`, not `mv`: the container mounts the file) with the `deploy/Caddyfile` of the commit to deploy. Edit each file of `sites/`: where its upstream reads `X-Forwarded-For`, `X-Forwarded-Proto` or `X-Forwarded-Host`, add the three `header_up` lines above to its `reverse_proxy`. Reload nothing yet.
3. `docker compose exec caddy caddy validate --config /etc/caddy/Caddyfile`, and when it passes, `docker compose exec caddy caddy reload --config /etc/caddy/Caddyfile`: the global block and the sites load as one configuration. After a failed validation the running Caddy still has the old pair.
4. Push the tag. The deploy copies the same `Caddyfile` and reloads again, which changes nothing.

## Staging

A private copy of the stack on the production VPS, where the operator tries any commit on a scrubbed copy of the live data before a `server-X.Y.Z` tag ([Deploys](#deploys)) puts it in front of players. `ci` and the local checks do not cover Cloudflare, Caddy, the game's direct host, multiplayer, the launcher against a real server or a migration on real data; staging does. It is the operator's: nobody else can reach it, and only a commit the operator trusts is staged, because the candidate's code runs on the copy of the players' data.

[server.md](server.md#staging) says what the staging server refuses and how it expires, [launcher.md](launcher.md#the-staging-profile) how to build a launcher that plays on it.

### How it is used

1. The operator starts `deploy-staging` by hand with a commit sha: a pull request's head (`gh pr view <n> --json headRefOid -q .headRefOid`) or `main` before a release. Actions, deploy-staging, Run workflow, branch `main`, the `sha` field; or `gh workflow run deploy-staging.yml --ref main -f sha=<sha>`.
2. The workflow checks that the sha has a successful `ci` run and contains the staging guard, builds the images, rolls them out to `~/staging` and, when the probes pass, records the sha on the `staging` branch ([Stage a commit](#stage-a-commit)).
3. Production is unchanged: a `server-X.Y.Z` tag on `main`, `deploy.yml`, `rollout.sh`, its `compose.yml`, `.env` and `settings.json` and its images. The one change on the production side is that Caddy joins the network `staging-edge` ([setup](#set-it-up), step 4).

`main` takes squash merges only, so a pull request's head tested on staging is never the commit that deploys. For a change that migrates data: merge it, [reset](#reset-the-data), stage `main`'s sha, then tag. The staged commit migrates the copy at its first start, and an older server refuses a newer schema: stage an older commit after a newer one only after a reset.

### What it is

- **The stack.** The compose project `staging` in `~/staging/` (`compose.yml` is `deploy/compose.staging.yml`): `staging-web` (0.5 CPU, 1 GB) and `staging-server` (1 CPU, 2 GB), on the external network `staging-edge` and nowhere else (unless the host switches on the [anti-cheat network](#the-anti-cheat-service-network)), with no published port. Caddy of the production stack reaches them there; nothing on production's `edge` or `internal` can. There is no `natpt`, no `server-backup` and no `server-warm`: multiplayer uses production's punch-through server (below), and nothing is backed up. `SENTRY_DSN` is not set, so a staging error never reaches production's error tracking.
- **The hosts.** `staging.<domain>` (the website, and the server's paths as [routing](#the-community-server) lists them) and `play-staging.<domain>` (the game's direct host, [The game's direct host](#the-games-direct-host)), served by `sites/staging.caddy` of the production Caddy with the same origin certificate. Two gates, so that neither is the only one: a Cloudflare WAF rule blocks both hosts unless the visitor's address is in the operator's list, and the site file's `staging_gate` answers 403 to every other address before anything is proxied (an unedited copy lets nobody in). Cloudflare Access is not used: the game's own HTTP requests cannot do its login.
- **What it reads of production**, all read-only:

| Mount in `staging-server` | Source |
|---|---|
| `/srv/install`, `/srv/mirror`, `/srv/images`, `/srv/avatar-uploads`, `/srv/geoip.mmdb` | the same names in production's `SERVER_DIR`, each on its own (never the folder: it holds production's `settings.json`, which the image loads by default). `staging-web` mounts `SERVER_DIR/images` at `/images` |
| `/srv/config` | `~/staging/config/`, the staging `settings.json` |
| `/natpt` | production's volume `web_natptstate`: the punch-through server's list of clients, for `natpt_clients_file` |

  Its own, read-write: `/data` (the volume `staging_serverdata`, the copy) and `staging-web`'s `dataprotection` volume (the cookie-signing keys). A path of `SERVER_DIR` that does not exist on the host makes `up` fail (`create_host_path: false`): it is never created as an empty folder owned by root.
- **The copy.** [Reset the data](#reset-the-data) fills `/data` from production's newest database backup, scrubbed, and stamps it with an expiry. The server refuses to start without a stamp in the future, and the [wipe](#wipe) empties the volume when the stamp has passed.
- **What the copy holds.** `state.db` of the backup, with these emptied: the website sessions, the launcher tokens, the device keys, the stored addresses and banned addresses, the crash reports, the read counts, the private messages with their reports and blocks, the anti-cheat service's decision tables (solo-only limits, brought harvests and their decisions, the times of deleted accounts) and what the decisions leave out of the boards, and the chat conversations kept with restored profiles; the Discord tokens and the address, network, country and anti-cheat mark of the hunts are cleared. The accounts, handles, Steam and Discord ids, inventories, wallets, hunts and moderation records stay: it is real player data, which is why the hosts are closed and the copy lives 7 days at most (the privacy page says that backups and test copies hold a deleted account's data until they are replaced or deleted). The data files `catalogue.json`, `avatars.json`, `challenges.json` and, as far as production has them, `mission_rules.json`, `named_animals.json`, `spawn.json`, `mission-texts/`, `item-texts/`, `page-texts/`, `news/` and `archive/archive.db` are copied. Never copied: `games.json` (the multiplayer lobbies' passwords), `telemetry.jsonl`, `misses.jsonl`, `photos/`, `reports/`, `restores/`, `evidence/` and the server's key file (the staging server makes its own). Staging has no `photo_store` (the guard refuses it): its pictures come from its own empty local `photos/` folder, so its profile pages show no player pictures; a staging upload writes to the staging volume and is wiped with it. The staging containers log to the host's journal, which keeps up to 30 days ([Logs](#logs)): the server's lines about the copy (accounts and handles in a request line) outlive the 7-day copy, within the 30-day log limit. A table added to `server/Server/Store.cs` that holds personal data must be added to the scrub of `staging-reset.sh` in the same change.
- **The copy expires.** The stamp `/data/expires-at` is the backup's UTC date plus 7 days minus 1 hour (the backup `state-20261214.db` gives `2026-12-20T23:00:00Z`), never the time of the reset. The server reads it only when it starts: a server already running keeps serving past the stamp until the hourly [wipe](#wipe) stops it. The expiry is a promise of the wipe, not of the server.
- **Disk.** About 7 GB at rest (the database copy, the data files and the archive; pictures and the install are mounted, not copied: the first copy, on 2026-12-16, was 6.7 GiB in the volume). A reset needs more while it runs: twice the database for its scratch copy plus twice the database and the data files in the volume, all on the same disk, and it must leave free what production's `upload_min_free_bytes` asks (10 GiB unless set). It refuses when the disk cannot hold that.

### Shared names

The compose file, the scripts, the workflow and the launcher use these exactly.

| Thing | Name |
|---|---|
| Compose project, folder on the VPS | `staging`, `~/staging/` |
| Services | `staging-web`, `staging-server` |
| Data volume | `staging_serverdata` (mounted at `/data`) |
| Network shared with Caddy | external bridge `staging-edge`, subnet `172.30.20.0/24`: Caddy `172.30.20.2`, `staging-web` `172.30.20.3`, `staging-server` `172.30.20.4` |
| Image variables in `~/staging/.env` | `WEB_IMAGE`, `SERVER_IMAGE`: full `ghcr.io/…@sha256:…` references, written by every roll-out |
| Image tags in GHCR | `-web:staging`, `-server:staging` |
| Settings | `~/staging/config/settings.json`, mounted at `/srv/config`, `SERVER_SETTINGS=/srv/config/settings.json`, key `"staging": true` |
| Guard variable | `SERVER_STAGING=1` on `staging-server` |
| Host lock | `flock ~/staging/.lock` (the reset, the wipe and the roll-out) |
| Expiry stamp | `/data/expires-at`: one line, UTC, `YYYY-MM-DDTHH:MM:SSZ` = the source backup's date + 7 days − 1 hour |
| Optional network of the anti-cheat service | external `anticheat`, the service on it as `anticheat-service`; switch `JOIN_ANTICHEAT=1` in `~/staging/.env` ([The anti-cheat service network](#the-anti-cheat-service-network)) |
| Hosts | `staging.<domain>`, `play-staging.<domain>` |
| Launcher profile | `settings.json` key `profile`, value `staging` |

### The staging settings.json

The server is fail-closed ([server.md](server.md#staging)): with `SERVER_STAGING=1` it refuses a file without `"staging": true`, and a staging file that holds a key reaching the real world (Cloudflare, Discord, GitHub, Sentry, Steam: the list is in server.md) or a `bug_bounty`, `photo_store` or `backup_store` block, or whose `offline_mode` is not `false`. So a production file copied here by mistake stops the start instead of acting.

Start from production's `settings.json` and change these; everything else (the game's host names, `host_header`, `listeners`, `nat_host`, the bonuses, the store's sales) stays as it is:

- remove every refused key and the `bug_bounty`, `photo_store` and `backup_store` blocks;
- `"staging": true`, `"offline_mode": false`;
- `web_host`: `staging.<domain>`; `game_direct_host`: `play-staging.<domain>`; **`game_direct`: `true`**: without it the server announces no direct host and every direct start of the staging launcher fails with `Launch.NoDirect`;
- `trusted_proxies`: `["172.30.20.2", "172.30.20.3"]` (Caddy and the website); `website_peers`: `["172.30.20.3"]`; they repeat the fixed addresses of `deploy/compose.staging.yml`, change them together;
- `natpt_clients_file`: `/natpt/clients`;
- **absolute paths**, as the container sees them: `install_dir` `/srv/install`, `mirror_dir` `/srv/mirror`, `images_dir` `/srv/images`, `avatar_uploads_dir` `/srv/avatar-uploads`, `geoip_file` `/srv/geoip.mmdb`, `data_dir` `/data`, `archive_db` `/data/archive/archive.db`, and any other setting that names a path. A relative path is taken from the folder of the file, `/srv/config`, where none of these is;
- leave `min_launcher` and `game_direct_min_launcher` unset: the staging launcher is built from any version, and a minimum would refuse it.

### Set it up

Once, from an empty VPS that already runs production ([VPS prerequisites](#vps-prerequisites), [First start](#first-start)): `web_natptstate` exists, the daily backup has run (`docker compose exec -T server-backup ls /backups` in `~/web`), `SERVER_DIR` holds `install/`, `mirror/`, `images/`, `avatar-uploads/` and `geoip.mmdb` (production treats the last two as optional, staging's mounts need them: an empty `avatar-uploads/` folder and an empty `geoip.mmdb`, which the server reads as no distance dots, do), and the `*.<domain>` origin certificate of [Cloudflare](#cloudflare) is in `certs/` (it covers both staging hosts). There is **no new GitHub secret and no GitHub environment**: the workflow uses `DEPLOY_HOST`, `DEPLOY_USER` and `DEPLOY_KEY` of [Deploys](#deploys), and `GITHUB_TOKEN` pushes the images and the `staging` branch. The packages `<repo>-web` and `<repo>-server` are public already ([First start](#first-start), step 2), so the VPS pulls the `staging` images without a login.

1. **Cloudflare, the rule first,** so that the hosts are never open: Security, WAF, Custom rules, one rule named `Staging: operator only`, expression `(http.host in {"staging.<domain>" "play-staging.<domain>"} and not ip.src in {<operator address> <operator address>})`, action Block. An IPv6 operator lists the prefix (`<prefix>/64`), not one address of it. **Never add the VPS's own address**: the roll-out's probes go straight to the services on `staging-edge`, not through Cloudflare, so nothing on the VPS needs to be let in.
2. **Cloudflare, DNS:** proxied (orange cloud) `A` records `staging` and `play-staging` pointing at the VPS, as for `play` ([The game's direct host](#the-games-direct-host), step 1); no `AAAA` record ([Cloudflare](#cloudflare)).
3. **The network.** Check that the subnet is free, then create it. It must exist **before** step 4: Caddy cannot start while the override names a missing external network.

   ```
   docker network ls -q | xargs docker network inspect -f '{{.Name}} {{range .IPAM.Config}}{{.Subnet}} {{end}}'
   docker network create --subnet 172.30.20.0/24 staging-edge
   ```

   Docker refuses fixed addresses on a network without a subnet, and the create fails with an overlap error when another network holds `172.30.20.0/24`. Another `/24` is a change merged to `main`, not a local edit: every roll-out copies `main`'s `deploy/compose.staging.yml` over `~/staging/compose.yml`, and `ci` tests the fixed addresses. Change them together in one pull request: in `deploy/compose.staging.yml` the comment of the create command, `FORWARDED_TRUSTED`, `SERVER_URL` and both `ipv4_address` values; every address in `deploy/sites/staging.caddy.example`, the `ci` steps that name the addresses (`.github/workflows/ci.yml`, "Staging proxy routes") and this section; and on the VPS the override and the staging `settings.json` (`trusted_proxies`, `website_peers`).
4. **Caddy joins it,** with its fixed address, in `~/web/compose.override.yml` (host-only, [VPS prerequisites](#vps-prerequisites); when the file exists, add these keys to it):

   ```yaml
   services:
     caddy:
       networks:
         staging-edge: { ipv4_address: 172.30.20.2 }
   networks:
     staging-edge:
       external: true
       name: staging-edge
   ```

   Then, once, `cd ~/web && docker compose up -d caddy`. It recreates Caddy alone, so production is unanswered for a second or two: choose the moment. Check: `docker inspect -f '{{(index .NetworkSettings.Networks "staging-edge").IPAddress}}' $(docker compose ps -q caddy)` prints `172.30.20.2`. Every later deploy and `docker compose up` in `~/web` reads the override too.
5. **`~/staging/`,** as `deploy`, from a checkout of `main` on the operator's PC:

   ```
   ssh deploy@<vps> "mkdir -p ~/staging/config"
   scp deploy/compose.staging.yml deploy@<vps>:staging/compose.yml
   scp deploy/staging-reset.sh deploy/staging-wipe.sh deploy@<vps>:staging/
   ```

   and `~/staging/.env`:

   ```
   SERVER_DIR=/home/deploy/server
   SITE_DOMAIN=<domain>
   ```

   `SERVER_DIR` is production's server folder, the one `~/web/.env` names, as an absolute path (no `~`, no relative path: the reset and compose both read it from this file). `SITE_DOMAIN` is optional: the workflow takes the domain of the staging hosts from this file, else from `~/web/.env`. `WEB_IMAGE` and `SERVER_IMAGE` are not written by hand: every roll-out rewrites both lines. Every roll-out also copies `deploy/compose.staging.yml` of `main` over `compose.yml`; the two scripts are not copied by it, so copy them again after a change to them.
6. **`~/staging/config/settings.json`,** written as [above](#the-staging-settingsjson). It holds no secret; it has to be readable by the server's user (mode 644).
7. **The Caddy site.** On the operator's PC, in the checkout: `cp deploy/sites/staging.caddy.example deploy/sites/staging.caddy` (`.gitignore` ignores `deploy/sites/*.caddy`; the edited file holds the operator's own addresses and is **never committed**, and not kept anywhere else in the checkout). Put the operator's addresses in `staging_gate` (the line `not client_ip 203.0.113.7`: one or more addresses or prefixes, an IPv6 one as a prefix, the same list as the WAF rule), then copy it to the VPS (on the PC):

   ```
   scp deploy/sites/staging.caddy deploy@<vps>:web/sites/staging.caddy
   ```

   and load it (on the VPS, as `deploy`):

   ```
   cd ~/web && docker compose exec caddy caddy validate --config /etc/caddy/Caddyfile
   docker compose exec caddy caddy reload --config /etc/caddy/Caddyfile
   ```

   Validate first and remove the file when it fails: every production deploy reloads Caddy with every file of `sites/`, so a bad one would break the next production deploy. The file is the operator's and no deploy writes it. The site names the origin certificate `origin.pem` and `origin.key` of `certs/`; a certificate by another name needs its two `tls` lines changed.
8. **The wipe,** in the crontab of `deploy` (`crontab -e`): hourly, and once at boot, which waits up to 10 minutes for the Docker daemon.

   ```
   @reboot timeout 600 sh -c 'until docker info >/dev/null 2>&1; do sleep 5; done' && sh ~/staging/staging-wipe.sh
   0 * * * * sh ~/staging/staging-wipe.sh
   ```

   A run prints nothing while the copy is valid or the volume is empty; cron mails the output of a failed one.
9. **First data and first roll-out:** `sh ~/staging/staging-reset.sh` ([Reset the data](#reset-the-data); it creates the volume `staging_serverdata`), then [stage a commit](#stage-a-commit), for example `main`'s head.
10. **`check-hosts` for the staging host,** once the first roll-out is done and before the first game start: `cd ~/staging && docker compose exec -T staging-server dotnet server.dll check-hosts`. It reads the staging server's own settings, so it checks `play-staging.<domain>`. It must exit 0; decide every name and source it lists as in [The game's direct host](#the-games-direct-host), step 3, and pass the fine ones with `--allow` (the decisions made for production hold here too).
11. **The path, once from an allowed operator PC,** after the setup and again after every change to `sites/staging.caddy`, the Cloudflare rule or the override:
    - `curl -s https://staging.<domain>/stats/game` names `"direct_host":"play-staging.<domain>"`, and `curl -s https://play-staging.<domain>/client | grep -c play-staging.<domain>` is more than 0 (Cloudflare, Caddy's gate and the services answer);
    - sign in on `https://staging.<domain>/` with an account of the copy and open a page that is the server's, such as the wallet: the website reaches the server. Then `cd ~/staging && docker compose exec -T staging-server dotnet server.dll review diagnostics <account>`: the account's second list holds your address, with a `last` time after the one you noted before signing in (`date -u`), as in the address check of [Cloudflare](#cloudflare): the chain of `trusted_proxies` and `website_peers` carries the visitor's address;
    - from a network that is not in the list (a phone on mobile data), both hosts answer 403.

    Then the game: build the staging launcher ([launcher.md](launcher.md#the-staging-profile): `server_url` `https://staging.<domain>`) and hunt with it beside the real one; the hunt shows in `docker compose logs staging-server` and in the copy.

### The anti-cheat service network

Optional, and off until the host switches it on. An anti-cheat service runs as its own compose project on the same host and publishes no port; `staging-server`, never `staging-web`, can join the external network `anticheat`, on which the service answers as `anticheat-service`. The switch is the line `JOIN_ANTICHEAT=1` in `~/staging/.env`: with it, a roll-out sends `main`'s `deploy/compose.staging.anticheat.yml` to `~/staging/compose.anticheat.yml` and runs compose with both files. Without the line (or with `0`) the composed project is `compose.yml` alone.

- **The network,** once per host: `docker network create --internal anticheat`.
- **The service,** in its own compose project, joins it (`external: true`) under the name `anticheat-service` and has no `ports:`. The network is internal: a service that has to reach something outside also joins a network of its own project.
- **The secret** is one line of at least 32 random bytes in base64 (two during a [rotation](#anti-cheat-service)), readable only by the server's user (uid 1654) with mode 0400; the service gets its own copy, readable by its user:

  ```
  cd ~/staging/config && (umask 077; openssl rand -base64 32 > anticheat.secret)
  docker run --rm -v "$PWD":/s alpine sh -c 'chown 1654 /s/anticheat.secret && chmod 400 /s/anticheat.secret'
  ```

- **On.** The network must exist and the service be on it. Add the line to `~/staging/.env` and [stage a commit](#stage-a-commit) (the one already there is fine). A roll-out with the line and no such network fails before anything is changed or stopped.
- **The server's settings** are keys of the staging `~/staging/config/settings.json`, with the port the service listens on and the secret by the container's path:

  ```json
  "attestation": "observe",
  "attestation_service": "http://anticheat-service:8080",
  "attestation_service_secret_file": "/srv/config/anticheat.secret"
  ```

  They are read at start only: after a change, `cd ~/staging && docker compose restart staging-server`.
- **Check.** `cd ~/staging && docker compose logs staging-server | grep seam:` shows `effective observe, address set, client yes`; the counts in later hourly lines show whether calls fail. `docker ps` shows no published port for the service.
- **Off.** Remove the line and the service's keys from the staging `settings.json`, and stage a commit again. Do this before the network is removed: a container whose network is gone does not start.
- **By hand.** With the switch on, a `docker compose up` in `~/staging` needs `-f compose.yml -f compose.anticheat.yml`, or it takes `staging-server` off the network. `ps`, `logs`, `exec` and `restart` need no `-f`.
- **Staging only.** Production's `server` never joins `anticheat`: the staged commit could reach it over that network.

### Reset the data

`sh ~/staging/staging-reset.sh`, on the VPS, as `deploy`. Run it for the first setup, after every [wipe](#wipe) and to start again from the live data, and right before staging a commit that migrates the data, so that the migration runs on a fresh copy. It takes `~/staging/.lock` (it waits for a roll-out, a wipe or another reset, for an hour at most, and says so when it gives up). It:

1. stops the containers of the project `staging` (by their label: `compose.yml` and `.env` need not load) and checks the disk;
2. in one `python:3.12-alpine` container that mounts production's backups, data volume and `settings.json` **read-only**: copies the newest `state-<yyyymmdd>.db` into a scratch folder (`~/staging/scratch`), scrubs it, checks that nothing of the scrubbed data is left, empties `staging_serverdata`, publishes the copy with `VACUUM INTO` (deleted rows do not survive in free pages), copies the data files, writes `/data/expires-at` and deletes the scratch folder.

It **refuses a backup more than one day old** (its date is in its name), or one dated in the future. The daily backup is current in the normal case; after a missed day make a copy now (`cd ~/web && docker compose exec -T server-backup dotnet server.dll backup /backups 7 --offsite`: with the `backup_store` block it also uploads and prunes by `keep_local`, never deleting an unverified copy; without the block it is the plain 7-copy run; never the command without `--offsite` on a server with the block, whose keep-7 rotation would delete unverified copies) and run the reset again. On any failure the scratch folder is deleted, the volume is left empty and both services stay stopped. On success they stay stopped too: only the roll-out starts them. `sh ~/staging/staging-reset.sh --selftest` checks the script on a synthetic database without docker.

### Stage a commit

`deploy-staging` (`.github/workflows/deploy-staging.yml`) runs by hand only, on `main`, with one input: `sha`, the 40 lowercase hex digits of the commit. It never runs on a push and never waits for or cancels a production deploy (its own concurrency group: two staging runs go one after the other).

1. **Checks** (nothing is built before they pass): the run is on `main` (the workflow file that runs is `main`'s, so a pushed commit's own workflow files never get the deploy key); `sha` is 40 lowercase hex digits; the commit contains the staging guard (`git merge-base --is-ancestor`, the merge commit of the server's guard); and `ci` has a successful run of that exact sha (any event: a pull request's head counts).
2. **Build:** the two images are built from the commit and pushed as `-web:staging` and `-server:staging` (never `:latest`; the layer cache is only read, `buildcache` is written by pushes to `main`), and the roll-out uses their digests, so a re-run of an old roll-out deploys the old images and never a newer build.
3. **Roll-out,** on the VPS under `flock ~/staging/.lock` (it waits up to 10 minutes): reads the domain, checks that `staging_serverdata` exists and that `/data/expires-at` is a valid stamp in the future (read by a trusted image, never the candidate's), writes the new `compose.yml` and `.env` (and `compose.anticheat.yml`, with the [switch](#the-anti-cheat-service-network) on) as complete files beside the old ones and validates them, pulls the images, renames the files into place, runs `docker compose up -d --wait` (up to 360 s), checks that the running containers hold exactly this build's images and probes both services on their fixed addresses on `staging-edge` (not through Cloudflare): `staging-web` `/` and `staging-server` `/stats/game`, whose `direct_host` must be `play-staging.<domain>`. It removes no image. The log of the job names no host, no address and no service output; the logs stay on the VPS.
4. **Record:** the sha goes to `~/staging/deployed-sha` and to the `staging` branch of the repository (created at the first run). When GitHub refuses to move the branch (a change under `.github/workflows` can be refused for `GITHUB_TOKEN`), the run only warns and goes on: the sha is in `~/staging/deployed-sha`.

The probes check the start only. A change that migrates data is checked in the staging server's log: `cd ~/staging && docker compose logs staging-server`. The summary of the run lists both images. The roll-out has no rollback: after a failure the new files are in place and the containers may be unhealthy; fix the cause and run the workflow again (the same sha is fine), or stage another commit.

### Verify a run

- The summary of the run lists the two image references; `cat ~/staging/deployed-sha` and `git ls-remote origin refs/heads/staging` show the sha.
- `cd ~/staging && docker compose ps`: both services healthy.
- `docker compose logs --tail 100 staging-server`: the start (and a migration) without an error.
- `docker compose exec -T staging-server cat /data/expires-at`: the stamp the [wipe](#wipe) goes by.
- The path check of [Set it up](#set-it-up), step 11, from an allowed PC, and the staging launcher for a hunt.

### Wipe

`sh ~/staging/staging-wipe.sh`, run hourly and at boot by the crontab of the setup. When `/data/expires-at` is not in the future, or the volume holds data but no valid stamp, it stops `staging-server` and `staging-web` (by label) and empties the volume, then says `staging data wiped`. An empty volume, a copy with a future stamp and a missing volume (nothing was ever reset) are left alone, and it never creates the volume. A stop that fails does not keep the data: the volume is emptied anyway and the script exits non-zero. It also deletes the scratch folder an interrupted reset left. It takes `~/staging/.lock` and **waits for it** (an hour at most, then fails loudly) rather than skipping, so a roll-out in progress delays the wipe, never cancels it.

The copy is therefore gone within the hour after its stamp: the backup's date + 7 days − 1 hour, plus at most the hour between two runs and the time a roll-out holds the lock. After a wipe the next roll-out is refused until a [reset](#reset-the-data).

To wipe sooner, put a past stamp on the volume and run the script (it stops the services itself):

```
docker run --rm --user 1654 -v staging_serverdata:/data python:3.12-alpine sh -c 'echo 2000-01-01T00:00:00Z > /data/expires-at'
sh ~/staging/staging-wipe.sh
```

### Clean up images

Every roll-out pulls two images by digest. `deploy-staging` removes none: a removal by digest can also drop a production tag on Docker's containerd image store, so it is a manual step, and a careful one. Not all of it is the operator's: `rollout.sh` of a production deploy runs `docker image prune -f`, and on the classic image store an image that has only a digest reference and no container is dangling, so superseded staging images go at the next production deploy anyway (the current ones keep their containers). What stays for the operator: the images on a host with the containerd store, where that prune leaves them, and any between two production deploys.

```
cd ~/staging
docker inspect -f '{{.Image}}' $(docker compose ps -q)    # the IDs staging runs now
docker image ls --no-trunc --digests --format '{{.ID}} {{.Repository}} {{.Tag}} {{.Digest}} {{.CreatedSince}}' | grep -E -- '-(web|server) '
```

An image is superseded when no staging container uses it **and** no production tag names the same ID: every line of that ID shows the tag `<none>` (a digest reference), none shows `latest` or a commit sha (`docker image ls --no-trunc` prints one line per name). Check production too: `cd ~/web && docker inspect -f '{{.Image}}' $(docker compose ps -q)` and the `WEB_TAG` and `SERVER_TAG` of its `.env`, which stay with the images of [Rollback](#rollback). Then remove it by its digest reference, never with `-f`:

```
docker image rm ghcr.io/<owner>/<repo>-web@sha256:<digest>
```

Never `docker image prune -a` or `docker system prune` on this host: they remove every image no container uses, production's rollback images included. In GHCR, `ghcr-retention` keeps the `staging` tag of each package and removes superseded versions after a week ([Rollback](#rollback)).

### Tear staging down

In this order. The data goes first, with the scripts that are still there and no compose file or `.env` (which fail to load when no roll-out ever got past its pull); the cron and `~/staging` go only when the volumes are gone, so a copy of the players' data is never left with nothing to wipe it. The network goes last, because Caddy cannot start while the override names a missing network.

1. Empty the data: put a past stamp on the volume and run the wipe, as in [Wipe](#wipe):

   ```
   docker run --rm --user 1654 -v staging_serverdata:/data python:3.12-alpine sh -c 'echo 2000-01-01T00:00:00Z > /data/expires-at'
   sh ~/staging/staging-wipe.sh
   ```

2. Remove the containers by their label, then the two volumes by name (production's `web_natptstate` is external and stays):

   ```
   docker ps -aq --filter label=com.docker.compose.project=staging | xargs -r docker rm -f
   docker volume rm staging_serverdata staging_dataprotection
   ```

   (`dataprotection` of the compose file is `staging_dataprotection` for the project; a name that does not exist is only reported.)
3. Check: `docker volume ls -q --filter name=staging_` prints nothing. If it prints a name, deal with it before going on.
4. `crontab -e`: remove the two wipe lines.
5. `rm ~/web/sites/staging.caddy`, then `cd ~/web && docker compose exec caddy caddy reload --config /etc/caddy/Caddyfile`.
6. Remove the `staging-edge` keys from `~/web/compose.override.yml` (the file itself when nothing else is in it), then `cd ~/web && docker compose up -d caddy` (a second of downtime, as in the setup): Caddy leaves the network.
7. `docker network rm staging-edge`; `rm -r ~/staging`; remove its images ([Clean up images](#clean-up-images)).
8. Cloudflare: delete the WAF rule and the two DNS records. On GitHub, if wanted: `git push origin --delete staging` and the `staging` tags of the two packages. Nothing runs the workflow but a person; a run after the tear-down builds and pushes the images, moves `:staging`, then fails at `cd ~/staging` on the VPS.

### When the workflow refuses

The log line names the reason. The first four rows (up to `no successful ci run`) stop before anything is built; from the `DEPLOY_HOST` row on, the images are built and GHCR's `:staging` tags have moved, though nothing on the VPS has changed until the roll-out reaches its own steps (the compose file and `.env` are replaced only after the pull; the rows from `cannot pull` on say what is in place).

| Message | Cause and fix |
|---|---|
| jobs skipped, or `this workflow runs from refs/heads/main only` | it was started on another branch. Run it on `main`; the commit to stage is the `sha` input. |
| `sha is not 40 lowercase hex digits` | a short sha or one with capitals: `git rev-parse <ref>`. |
| `<sha> does not contain the staging guard ...: merge main into it first` | the commit is older than the server's staging guard, which a build without would run with a real server's settings. Merge `main` into the branch, wait for `ci`, stage the new head. |
| `no successful ci run of <sha>: nothing built` | `ci` is still running, failed, or never ran on that exact sha (a new push is a new sha). Wait, fix, or run `ci` by hand on the branch. |
| `DEPLOY_HOST, DEPLOY_USER or DEPLOY_KEY is not set` | the `deploy` environment's secrets of [Deploys](#deploys). |
| `~/staging/.env is missing` | step 5 of [Set it up](#set-it-up). |
| `SITE_DOMAIN is missing or malformed in ~/staging/.env and ~/web/.env` | put `SITE_DOMAIN=<domain>` in `~/staging/.env`. |
| `JOIN_ANTICHEAT=1 in ~/staging/.env, but there is no Docker network anticheat ...` or `JOIN_ANTICHEAT in ~/staging/.env is neither 1 nor 0` | [The anti-cheat service network](#the-anti-cheat-service-network): create the network, or correct or remove the line. Nothing changed. |
| `no staging_serverdata volume: reset staging first` and `/data/expires-at of the staging volume is missing, invalid or past: reset staging first` | the copy was never made, was wiped, or has expired: [reset](#reset-the-data), then run again. |
| `the compose file of main does not validate with the new .env` | `~/staging/.env` lacks `SERVER_DIR` or holds a malformed line. |
| `cannot pull the images of <sha>: nothing changed` | the VPS cannot reach GHCR, or the package is not public ([First start](#first-start), step 2). |
| `docker compose up` fails or does not become healthy in 360 s | the new `compose.yml` and `.env` are already in place. `cd ~/staging && docker compose ps && docker compose logs --tail 100 staging-server`: a mounted path of `SERVER_DIR` is missing on the host; or the server refused its start (a refused key in the settings, a missing or expired stamp, a path that is not absolute). Fix it and run again. |
| `<service> does not run this build's image` | a container was not recreated; run the workflow again. |
| `probe of <service> <path> failed (...)` | `status <code>`, `unexpected content`, `no complete answer` or `unreachable`. For `staging-server /stats/game`, `unexpected content` means the direct host is not announced: `game_direct` is not `true` or `game_direct_host` is not `play-staging.<domain>` in the staging settings. The reason is in the logs on the VPS. |
| `~/staging/.lock is still held after 10 minutes` | a reset or a wipe is running (a reset can take long on a large database). Wait for it and run again. |
| warning `the staging branch was not moved` | GitHub refused the push of the branch: the run went on, the sha is in `~/staging/deployed-sha`. |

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
| `server/`, `src/Web/`, `src/Shared/` (the server's and the website's), `deploy/` | server | "✅ Fixed, it's live now. Nothing to install." |
| `src/Launcher/`, `tools/backup/` | launcher | "✅ Fixed in the launcher (vX.Y.Z). It updates itself the next time you open it." |
| `src/Ui/`, `src/Services/`, `src/Restore/` (shipped in both), or files of both sides | both | each reply, when its side is out |
| anything else (docs, tests, workflows) | none | none: the link is skipped |

`ideas` threads get "✅ Done" in place of "✅ Fixed". A run only touches the threads of a pull request of its own side; the version stays as plain text, and the reply has no link and no preview.

The links are deduplicated. For each one the script checks that the server is the secret's one and that the channel is a thread of a forum named `bug-reports` or `ideas`, with or without an emoji in front (`🐞-bug-reports`); any other link (another server, `#announcements`, a normal channel) is logged and skipped. Then, unless the thread already has the tag:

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

The `release` workflow signs the Setup and every exe and DLL it ships (the launcher exe, `hr_core.dll`, `hr_dump.exe`, Velopack's Update and the update stub) with one code signing certificate, issued to the maintainer as a person by Certum ("Open Source Code Signing in the Cloud"; Windows shows "Open Source Developer, <the maintainer's name>" as the publisher). Signed releases share the publisher's reputation with Windows SmartScreen and the antivirus engines, where every unsigned file starts from zero; a new certificate still has to earn that reputation, so the first signed releases can show the SmartScreen warning.

**How it works.** The private key never leaves the certificate authority's cloud and is in no file, secret or log. The job installs the authority's desktop client (SimplySign Desktop, pinned by version and SHA-256) and logs in with the account name and a one-time code computed from the enrolment secret (the action `learn-more/certum-signing`, stage `setup`, pinned to a commit); the client then shows the certificate in the runner's store, and each signature is made in the cloud. `src\Launcher\publish.cmd` passes `SIGN_PARAMS` to `.github/scripts/sign-file.ps1`, which vpk runs for each file (`--signTemplate`; vpk 1.2.161 has no signing exclude option) and which signs all of them but DXVK's `dxvk\d3d9.dll` (a signature would change the file the launcher recognises by the SHA-256 of the official release; `check-dxvk.ps1` checks that hash in the package and in the install, in CI and in the release), with SHA-256, the timestamp of `http://time.certum.pl` (a timestamped signature stays valid after the certificate expires) and the authority's intermediate certificate. Before the release is created, `.github/scripts/verify-signatures.ps1` runs `signtool verify /pa` on the Setup, on every exe and dll of the full package and, after a silent install on the runner, on the installed ones, and requires a timestamp on each; `hr_core.dll` must be in the package and in the install (the game loads it from the launcher's folder, so an unsigned or missing one is a failed release): one failure and nothing is published. The attested launcher exe is the signed one from the package.

| Where | Name | Value |
|---|---|---|
| Repository variable | `CERTUM_CERTIFICATE_SHA1` | the certificate's SHA-1 thumbprint (40 hex digits; public, printed in the log) |
| Secret of the `signing` environment | `CERTUM_USERNAME` | the SimplySign account name |
| Secret of the `signing` environment | `CERTUM_OTP_URI` | the whole `otpauth://totp/...` text of the QR code shown when the SimplySign account is activated (read it with a QR reader before or while adding it to the phone app) |

Whoever holds the two secrets can sign as the maintainer, so they are environment secrets, not repository secrets: the `signing` environment accepts only `v*` tags, so no pull request, branch or other workflow can read them. It has no required reviewer, so that a release runs unattended: whoever can push a `v*` tag can run a workflow that reads them, which is why write access to the repository stays with the maintainer. Without the variable the release is built unsigned, as before, and its notes say so; with it, a missing secret or a failed login fails the release.

**Limits.** The authority documents only a login by hand; the unattended login relies on its client's `/autologin` switch and may need a new action version when the client changes. One login covers a release. The login can only be tried with the real account, so `ci` proves the rest: it packs with a throwaway certificate made and trusted on its runner and runs the same verification, without the timestamp.

**Renewal.** Renew the certificate in the authority's shop under the same name before it expires, so the publisher stays the same for SmartScreen, then set `CERTUM_CERTIFICATE_SHA1` to the new thumbprint; the secrets stay. Releases signed before stay valid (timestamps).

**Replacing the secrets.** If the enrolment secret may have leaked, have the authority reset the SimplySign account's second factor (a new QR code) and store the new text as `CERTUM_OTP_URI`; ask for the certificate's revocation if something was signed with it that no release explains.

## The payload key

The release builds into `hr_core.dll` which signed payload it accepts ([hr-core.md](hr-core.md#the-payload)), from two repository variables (Settings, Secrets and variables, Actions, Variables). They are variables, not secrets: the key is a public key. Every build of the release job (build, test, publish) gets the same two, so the tested DLL is the shipped one.

| Repository variable | Value |
|---|---|
| `HR_CORE_PAYLOAD_KEY` | the Ed25519 public key payloads are signed with, 64 hex digits |
| `HR_CORE_MIN_PAYLOAD` | the lowest payload version accepted, a whole number from 0 to 4294967295; unset or empty: 0 |

Without `HR_CORE_PAYLOAD_KEY` (a fork, `ci`, a local build) the DLL accepts no payload and the game starts with the fixes alone: it exports no `payload_keyed`, so the launcher never fetches a payload, starts the game with the seed and launch id only and logs `The server named a payload, but hr_core.dll accepts none: the game starts without it` when the server names one. A value that does not parse fails the release's build. Raising `HR_CORE_MIN_PAYLOAD` makes the next release refuse the payloads below it. The release never needs the private key: it stays out of the repository, its workflows and its secrets.

## The content packages

The launcher keeps a folder of archive pairs equal to a list the operator signs on his own PC ([launcher.md](launcher.md#content-packages), [server.md](server.md#content-packages)). The private key never leaves that PC: not the VPS, not the repository, not its workflows.

**Once: the key.** Make the key pair and put the public half into the repository variable `CONTENT_KEY` (Settings, Secrets and variables, Actions, Variables); the next launcher release writes it into `settings.json` as `content_key`. A launcher built without it (a fork, `ci`, an older release) downloads no content. A value that is not the whole P-256 public key (the 91-byte SubjectPublicKeyInfo of the command below, nothing after it; a private key or another curve is refused) fails the release.

```
openssl ecparam -genkey -name prime256v1 -noout -out content-key.pem
openssl ec -in content-key.pem -pubout -outform DER | base64 -w0     # the value of CONTENT_KEY
openssl ec -in content-key.pem -pubout -out content-key.pub          # for the check below
```

**Each update.** Put the package files (`<name>_v<N>.arc` and `.tab`, a new `v` for a changed package) in a folder with a `list.json` and sign it (`list.json` is plain UTF-8, a byte order mark in front is accepted):

```
{"packages": [{"name": "pack", "version": 1, "files": [
  {"name": "pack_v1.arc", "size": 25000000, "sha256": "<64 hex digits>"},
  {"name": "pack_v1.tab", "size": 4000,     "sha256": "<64 hex digits>"}]}]}
```
```
openssl dgst -sha256 -sign content-key.pem -out list.sig list.json
```

Then write the block lists, so that a launcher downloads only what changed ([launcher.md](launcher.md#content-packages)): beside each `<name>.arc` a `<name>.blocks` with the first 8 bytes of the SHA-256 of every 2,048 bytes of the archive. They are not part of the list and are not signed (a launcher checks the finished file against the list). Without one, or with one of another file, launchers download the whole archive; one can be added for a published file at any time.

```
for f in *.arc; do python3 -c 'import hashlib, sys; d = open(sys.argv[1], "rb").read(); open(sys.argv[1][:-4] + ".blocks", "wb").write(b"".join(hashlib.sha256(d[i:i+2048]).digest()[:8] for i in range(0, len(d), 2048)))' "$f"; done
```

A launcher reuses the bytes that stayed the same, at whole multiples of 2,048: keep the bytes of an archive's unchanged entries as they were (compressed entries with the same compression level).

`size` is the file's length in bytes and `sha256` the hash of its exact bytes (`sha256sum`). A file may be up to 4 GiB, but launchers released before the block lists refuse the **whole list** when it names a file above 512 MiB: keep every file below that while such launchers are around. At most 32 packages; a package that is not in the list is gone from every launcher after its next start (with anything else in its content folder, subfolders included: the launcher swaps in a complete new folder), an old version of a package too, so list only the version that is wanted. Every launcher hashes the listed files in full at every start and keeps names exactly as listed (lower case). The list must have exactly the members shown (a member twice, in another case or unknown, or one missing, makes every launcher refuse the list). Then copy the files into the volume, the archives first and the list last. The command stops at the first failed copy (`set -e`) so the list is only copied when every archive was, and it allows an empty glob (a list with no package has no archive):

```
docker run --rm --user 1654 -v web_serverdata:/data -v ~/content:/in:ro alpine sh -c 'set -e; mkdir -p /data/content; for f in /in/*.arc /in/*.tab /in/*.blocks; do [ -e "$f" ] || continue; cp "$f" /data/content/; done; cp /in/list.json /data/content/list.json; cp /in/list.sig /data/content/list.sig'
```

The copy runs as the server's user (uid 1654), so that user owns what it writes and the [staging reset](#reset-the-data) can remove it. The source folder and its files must be readable by that user: `chmod -R u=rwX,go=rX ~/content` first. A missing `/data/content` is created. On staging, write `staging_serverdata` instead of `web_serverdata` in the copy command (else the test publishes to production) and in the command below. If the copy stops with `can't create '/data/content/…'` (`Permission denied` or `File exists`), root owns the target (an earlier form of this command ran as root): hand the folder over once, then copy again. `can't open '/in/…': Permission denied` or `can't stat '/in/…'` means the source is not readable: run the `chmod`.

```
docker run --rm --user 0 -v web_serverdata:/data alpine chown -R 1654:1654 /data/content
```

The server folder keeps what was copied: the old versions stay there, unused (only listed files are asked for) until the operator removes them, once no launcher can still want them (a launcher fetches the list at each start, so after the new list has been out for a while):

```
docker run --rm -v web_serverdata:/data alpine rm /data/content/pack_v1.arc /data/content/pack_v1.tab /data/content/pack_v1.blocks
```

A **staging** server serves `/content/*` only when its Caddy site has the path: after this change copy the example again as step 7 of [the staging setup](#staging) says (`scp` of `staging.caddy` and the reload), because no deploy writes that file.

No restart: the server reads the folder per request. Check what players get: `curl -s https://<site-domain>/content/list | openssl dgst -sha256 -verify content-key.pub -signature <(curl -s https://<site-domain>/content/list.sig)` prints `Verified OK`. An empty list (`{"packages": []}`, signed) empties the folder on every PC; removing `list.json` instead only stops the launchers from changing anything. The `content/` folder is in the data volume, which the `backup` does not copy: keep the source folder.

**Before a package with new or changed event animals or coats** (#2454). Give each new one, and each changed one that an older package cannot show, the new `community` version as its `min_content_version` in the facts file ([Content of a later package](server.md#later-content)), deploy that server, and only then publish. Without the number the server takes it for content every game with the event has: it sends it to games with an older package and, for an animal, lets them join hunts that show it. The server compares the number with the `community` version only, so new event animals and coats go into a new version of that package, also when a seasonal package changes with them. A game whose launcher reports no version (no released one up to 0.82 does) counts as 14: it gets nothing numbered higher, although it may have downloaded the package, so release the launcher that reports the version first, and before the first package with a new animal set [`min_launcher`](server.md#the-minimum-launcher) to that release and move [the pinned Setup](#the-pinned-setup) there, or a new install cannot hunt until its launcher has updated itself. A package that only adds coats needs no `min_launcher`: a guest who lacks a coat draws another and plays on. A number above the published version hides the entry from everyone, with no message: compare it with the `community` version in the published `list.json`.

**Sign-in for the content** (`content_sign_in`, [server.md](server.md#content-packages)). Older launchers send no session: switch it on only when nearly all players have a launcher that sends it. `docker compose exec -T server dotnet server.dll admin content-counts` (in `~/web`) is a hint, not a head count: it counts requests, refused and repeated ones too, not players, and a signed-out player of a new launcher counts as `none` like an old launcher. Look at several days, and at the launcher versions in use, before you switch on. Then set `"content_sign_in": true` in `settings.json` (no restart); `false` takes it back. The [staging](#staging) site has its own `settings.json` and its own content folder (`staging_serverdata`): the setting, the files and the counts there are separate from production's.

While it is on, the `curl` check above gets 401. Do not give `curl` a player's session cookie: it is that player's sign-in, and the [session guard](server.md#session-guard) may end it. Check a publish where the files lie instead:

1. Before the copy, on your own PC: `openssl dgst -sha256 -verify content-key.pub -signature list.sig list.json` prints `Verified OK`.
2. After the copy, on the VPS: `docker run --rm -v web_serverdata:/data:ro alpine sh -c 'cd /data/content && sha256sum list.json list.sig *.arc *.tab'`. The two list files match `sha256sum list.json list.sig` of your own folder, and every listed file the `sha256` in the list.
3. `curl -s -o /dev/null -w '%{http_code}\n' https://<site-domain>/content/list` prints `401`: the route answers and asks for the sign-in. A signed-in launcher's next start downloads the change.

**Withdrawing content a running event needs:** the server cannot tell which package is an event's. A game that runs through the withdrawal keeps its content and can finish its mission. The launcher reports only that the game mounted its content folder (with the species fixes), not which packages were in it, so what follows depends on the list you publish.

- **Another package stays in the list:** every later start reports content again. The server goes on treating that game as having the event's content: its connect still gets the event's species, and the player can be picked a [daily mission](server.md#event-dailies) he cannot finish, on every remaining day of the event.
- **The list is empty afterwards:** a player whose last launch reported the content can still be picked a [daily mission](server.md#event-dailies) that needs it until a later start of his gets a launch from the server (a start refused or failed before that does not count, although the launcher may already have removed the content), and at the latest 7 days after that last launch, not after the withdrawal. The day's pick stays: once the content is gone from his game, he cannot finish it that day. No time of day avoids this.

**Ending an event that has content:** two steps, in this order.

1. **The event ends by its `end`** in `settings.json`; nothing has to be published for that. From then on new hunts get no event animals of their own species; a hunt that began before the `end` keeps them, also for a guest who joins it later. The mounts players made keep their look, because a mount's look depends only on the content in the viewer's game, not on the event.
2. **Then publish the list without the event's seasonal package** (signed and copied as under **Each update** above), when the last hunts that began before the `end` are over. For Christmas this is `xmas_wild`. While it stays published, ordinary hunts on every reserve still show its coats on ordinary animals (most red foxes wear a Santa hat, a few Eurasian lynx a sweater), also with the event off.

**Never withdraw the permanent package (`community`), and never publish an empty list to end an event.** The entries `coat_mounts`, `content_coats` and `client_species` of the facts file stay too: the server needs them to send a mount its look. The permanent package holds the models, coats, hats and names that mounts need. With an empty list, at each player's next launch every Christmas mount, his own and those he visits, is shown as the ordinary animal. A list that keeps another package but not this one is worse: the game still reports content, so the server still sends it the mounts' models and coats, which it no longer has. The stored trophies do not change in either case, and the look comes back when the package is published again. A later version of a package may drop a file that only the event's hunts need, never one a mount needs.

**Emergency only** (the content has to go while the event runs): end the event early, for everyone. Besides removing the event's content and daily missions, this:

- closes the campaign: later kills do not count toward its total, tiers or `qualify`, and `admin event-prizes` will pay from then on, by that shorter count ([Seasonal events](server.md#seasonal-events)); it pays and posts nothing by itself;
- stops the presents in new hunts, the community missions' counting, the days toward the event's daily trophy and the event panel;
- ends the store sales tied to the event's name; competitions keep their own `from` and `until`, so one on an event animal runs on without it;
- clears the objectives already done on today's unfinished event mission (a finished one stays);
- refills `event_counts` from every harvest, so avoid busy hours.

In this order: (1) set `end` in the `event` of `settings.json` to the time now; (2) wait for the log line `event: changed, read from <file>` (no restart); (3) let the running hunts end: a hunt that began before the edit keeps the event, and so does a guest who joins it; (4) publish the list without the seasonal package, never an empty one.

### The texts package

The package `texts` holds one file, `Text/hr_texts.csv`: the game's menu, HUD and hint texts we add or change, which the game reads before its own table ([the own texts patch](launcher.md#own-texts-patch)). It is its own package, so a new text needs only a small download. A launcher without the patch downloads it like any package and its game never asks for the file.

The file is UTF-8 without a byte order mark, with LF line ends and no blank line. One row per text, in the form of the game's own table: the key, then 22 language cells in this order, then `XXXX`, each between `#D#` and separated by commas:

```
en_US de_DE es_ES et_EE fr_FR hr_HR hu_HU nl_NL pl_PL pt_BR pt_PT ru_RU se_SV da_DK cs_CZ no_NO it_IT fi_FI tr_TR si_SI ka_KA ro_RO
```

A cell left empty shows the game's own text. A key of the game's table keeps its English cell empty; a key of our own fills all 22. `[hun_toggle_help]` and the body part texts (`[hun_gui_body_part_…]`, `[hun_gui_hair]`) stay the game's own. The texts are operator data: neither our file nor the game's table goes into this repository.

Check the file against the table the game reads before you build the package: the `Text/client.csv` of your own install, or the one in a listed package if that package brings one. Our texts are read before either.

```
node tools/checks/own-texts.mjs hr_texts.csv client.csv
```

It names every row the game would read wrong, every changed English text, every `%` or `<tag>` that is not the English one's in the same order, `{…}` names other than the English ones, a different number of `\n`, a text too long for the game, every cell that only repeats the game's text, and every character the game cannot draw, naming what to write instead where there is one (`'` for `’`, `...` for `…`). A text of the game's key may have as many bytes as the longest the game has for that key in any language (at least 32; the unit of seconds no more than that longest, 10 bytes today), and a key of our own 200 (a species, texture or reserve name: as the longest of its kind). An accepted file prints nothing. A line starting `own-texts: warning:` (a Czech `ě`, a Turkish `ğ`, `ı` or `İ`, which the game may not draw) still accepts it. Anything else is one line per problem and a refusal: correct those rows and run it again. Build the package only from a file it accepts, and run it before **every** publish and when the table changes: a damaged row hides the game's own text for its key.

List `texts` only **beside** `community` (and, during an event, beside the event's package), never alone: any package in the folder makes a game report content to the server ([Ending an event](#the-content-packages)). To go back to the game's texts, publish the list without `texts`.

## The pinned Setup

The download page's button links `HunterResurgence-win-Setup.exe` of one release, the **pinned** one, so every player downloads the same file for weeks instead of a new file after every release. Windows SmartScreen builds a file's reputation from its downloads, and each Setup of the latest release got only a few dozen before the next one replaced it ([#1609](https://github.com/hunter-resurgence/hunter-resurgence/issues/1609)). Whether the publisher's reputation from [code signing](#code-signing) is enough alone is not known; the pin is the second step. It is set to `v0.64.1`, the first signed release (2026-12-11).

**The mechanism.** The repository variable `SETUP_RELEASE` (Settings, Secrets and variables, Actions, Variables) holds the release tag, for example `v0.61.0` (a `v`, a digit, then letters, digits, `.`, `_` or `-`; anything else fails the deploy before the rollout). Every deploy writes it into `.env`, compose passes it to `web`, and the page links `<link_source>/releases/download/<tag>/HunterResurgence-win-Setup.exe`. `settings.json` of the website may hold `setup_release` instead; the variable wins. **Unset or empty: the link is `<link_source>/releases/latest/download/HunterResurgence-win-Setup.exe`, as before.** Only the website's button changes: the release files, the Setup and the launcher's update are untouched. The Setup links of README, the guide, launcher.md and the sign-in page point at the Download page, so they follow the pin.

**What a player sees with an old Setup.** The launcher's update never uses the pin: it checks the releases of this repository at every start (`LauncherUpdater`, [launcher.md](launcher.md#install-update-and-the-link)). A player who installed the pinned Setup starts the launcher, and in the background it downloads the newest release (the patch bar shows it as a launcher update; no click). When the download is done a dialog says the launcher has updated, with one **OK** button: it restarts the launcher into the newest version. A player who does not click it gets the newest version anyway, applied automatically at the next start of the launcher. While the game runs nothing is checked or applied, and a failed check or download leaves the installed version without a message. The player never downloads or runs a second Setup.

**Setting it (done: `SETUP_RELEASE` is `v0.64.1`, the first signed release, since 2026-12-11; the server deploy and the checks are left to the maintainer).** After a signed release (its Setup shows "Valid" in `Get-AuthenticodeSignature` and its notes say it is signed):

1. Set `SETUP_RELEASE` to that release's tag.
2. Deploy (push a `server-X.Y.Z` tag, [Deploys](#deploys): the deploy is what writes the line into `.env`).
3. Every other Setup link points at the website's Download page, which follows the pin without another edit (a link to `releases/tag/<tag>` would need one at every move): README's header "Download" (line 5) and "How to play" step 1 (line 25), [guide.md](guide.md) (the intro and step 5), [launcher.md](launcher.md#install-update-and-the-link)'s install line and the "Download it" link of the community server's sign-in page (`server/Server/AuthPages.cs` and its test in `SignInTests.cs`; that one needs a server deploy). A link to a release's notes (the SHA-256, the VirusTotal results) must never say `releases/latest`, which after the next release is another file than the pinned Setup: README's "Is it safe?" sends the player to the releases page and names the tag in the button's address. Only the release badge stays on `releases/latest`. Find them all with `grep -rn "releases/latest" README.md docs server src`.
4. Do the checks below, and at least three weeks after the first signed release the SmartScreen check with Edge on a PC that never ran the Setup ([#1609](https://github.com/hunter-resurgence/hunter-resurgence/issues/1609)).

**Moving it.** Set the variable to a newer tag, deploy and check again when: the certificate is renewed (pin the first release signed with the renewed one, so the Setup carries the current signature); an old Setup can no longer update to the newest release (a release raised the Velopack version or changed the update feed so that the oldest launchers fail the update: the check below shows it). Keep the pin at or above the server's `game_direct_min_launcher` ([server.md](server.md#run-it), [the direct host](#the-games-direct-host) step 6) and `min_launcher` ([server.md](server.md#the-minimum-launcher)): a new player presses Play before the first-start update is applied, and a launcher below the minimum fails the start with `Launch.NoDirect` (or, below `min_launcher`, `Launch.TooOld`, which links this very Setup). When raising either minimum above the pinned launcher's version, move the pin to a release at or above it and deploy that before editing `game_direct_min_launcher` or `min_launcher` (the server rereads `settings.json` within 5 s, so the edit takes effect at once, not with a deploy). Before raising `min_launcher`, post a news item that names the version and links the Download page: a launcher from before the `launcher_too_old` answer shows only its generic failed-start text, but still shows the news. To move only the pin, tag the commit that already runs with the next server version (only `web` restarts, as its `.env` line changed). A rollback to a commit from before this mechanism drops the pin until the next deploy. Never delete the pinned release or its Setup: the link would be a 404 (the deploy does not check). To go back to the latest release, delete the variable and deploy.

**Check after setting or moving it.**

- `https://<site>/download` has a button whose address contains `/releases/download/<tag>/`, and the file downloads (`gh release view <tag>` lists the Setup).
- The download's SHA-256 is the one in the release notes, and `Get-AuthenticodeSignature` says "Valid" for it.
- A clean-profile install: a Windows Sandbox, a virtual machine or a spare Windows user, never the profile of a real install (the Setup replaces it). Install the pinned Setup, start the launcher, wait for the "launcher updated" dialog, click **OK** and check that it restarts as the newest version (the launcher's log says "The launcher restarts to install version <version>"); a second run that does not click **OK** shows the newest version after the next start. SmartScreen's own verdict is read here too, from the first Run.

## VirusTotal scan

`.github/workflows/virustotal.yml` runs after the `release` workflow succeeds (the release is published by then; like [Discord threads at release](#discord-threads-at-release) it follows the release run, because a release published with the workflow's own `GITHUB_TOKEN` does not fire `release: published`). It is a workflow of its own, so the publish never waits for or fails on VirusTotal. It downloads `HunterResurgence-win-Setup.exe` from the release and, from the release's full update package (`*-full.nupkg`), takes out of `lib/app/` the update stub `<app title>_ExecutionStub.exe` (named after the app's title, so `Hunter Resurgence_ExecutionStub.exe`, with a space) and the launcher exe, the `<mainExe>` of the package's `.nuspec` (`resurgence-launcher.exe`); no name or version is fixed in the workflow. That makes three files, the first as the player downloads it, the last two as an installed launcher runs them and as its updates replace them. It then runs `.github/scripts/virustotal-notes.mjs` (Node 20+, no packages), which:

- uploads each file to the VirusTotal API v3 (`POST /files`; a file over 32 MB, such as the Setup, goes to the address from `GET /files/upload_url` instead);
- polls `GET /analyses/<id>` every 30 seconds, up to 15 minutes;
- appends a `## VirusTotal` section to the release notes (`gh release edit --notes-file`, after reading the current notes): per file (by its file name, the Setup first, then the stub, the launcher exe and `hr_dump.exe`), "VirusTotal: m/n" (m engines flagged it, n gave a verdict) with the flagging engines grouped by the name of their result, e.g. "3/68 (Avast, AVG: FileRepMalware; Trapmine: ML)", and the report link `https://www.virustotal.com/gui/file/<sha256>` (the SHA-256 is part of the link; the release notes' own SHA-256 lines cover the Setup). When any engine flagged a file, one sentence says that a new file, even a signed one, is often flagged by reputation-based engines until it is widely downloaded and that the SHA-256 above matches what the release built.

The free public API allows 4 requests a minute and 500 a day: the script waits 15 seconds between requests, and a release needs a few dozen at most. A package that cannot be downloaded, a stub, launcher exe or `hr_dump.exe` that is missing from it (or a nuspec without `<mainExe>`: the launcher exe is skipped) or cannot be extracted (each leaves a notice and the step still succeeds, so the Setup is scanned anyway), a file that cannot be uploaded, or a scan with no result after 15 minutes (an API error, a rate limit that persists) leaves a notice for that file and the other results are kept; with no result at all the notes are left as they are. The notes of a release with a partial section are not scanned again by a re-run (the `## VirusTotal` section is there): remove the section from the notes first to scan again. The job never touches the published files; a release whose notes already have a `## VirusTotal` section is left alone before anything is uploaded, so running it again is safe. The workflow has `contents: write` for the notes. Repository secret:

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

What the live site (the website with `SERVER_URL`) does not do yet, and why. [website.md](website.md#state) lists what is the server's; the banner (`Wip.Banner`) says that some features of the original are still missing.

- **Profiles** are the server's for every player of the server: the header (handle, membership, hunterscore, rank, avatar) and the website's eight tabs (ranks, achievements, skills, statistics, gallery, trophies, dogs, friends), each read from `GET /hunters/<handle>/<area>`; every tab has a source, so none is hidden for lack of one; the friends tab is shown on the player's own profile only. What the tabs leave out: the statistics tab has no "last hunt" pill (the first row of its history is that hunt), and its collectables table is filled; a hunt page shows the collectables per type, the achievements and the shed antlers of that hunt; the score sheet of a hunt restored from a backup opens only when the zip held its page. A handle the server does not know is "Page not found".
- **Friends** are the server's: the status bar's list and the request buttons work for a signed-in player. The server keeps no time for a request, so the requests come by handle, not oldest first.
- **Messages** go between friends only ([server.md](server.md#messages)).
- **Missions** are the player's own ([server.md](server.md#missions)), the daily ones included. A broken daily streak is resumed with a Resume Streak card ([server.md](server.md#resume-streak)); a restored active streak starts again at day 1 (a backup holds no length), a restored broken one keeps the backup's `streak_larger`, at most 3650.
- **Hidden for a signed-in player** (no source on the server): the minigame boards show no "your rank" (the hunterscore board does).
- **Not offered** (the address goes to the feed, the hunterscore board or `/help`):
  - the community league and the antler boards: the server has neither; the season boards (species score and range, hall of fame) are the server's ([server.md](server.md#leaderboards-and-seasons));
  - help's guides, video tutorials and community sites tabs: their content is the mock's; help keeps its support tab and its daily missions tab ([#225](https://github.com/hunter-resurgence/hunter-resurgence/issues/225));
  - bank, invite friends and welcome: the website reads no such data from the server yet, and the bank would take real money. The settings page has the avatar, the name, the header picture and the multiplayer bans. The wallet shows the player's own history only (restored and made on the server), without a bank tab.
- **The store** is the catalogue of the server's `catalogue.json`, frozen on the day it was made: a new item means a new file (prices and what is sold can also be set by [`store_items`](server.md#store-items)). A sale shows only while the operator's `store_sales` setting holds one ([server.md](server.md#store-sales); the sales the original recorded are no longer read). Without the file, the server falls back to the install's items, with no categories or bundles ([server.md](server.md#the-store-catalogue)).
  - The pictures are the operator's files in `SERVER_DIR/images`, one per slot ([images.md](images.md)); a slot without a file is a labelled box.
  - The price a page shows can be up to 5 minutes old (the website's copy); the server charges today's.
- **The news** is the server's ([server.md](server.md#news)): the mock website shows the project's three first posts in English; the live site shows what `admin news` published, the first three posts included (the server's migration inserts them with their translations). The three first posts keep the slide pictures they had (`competition-hero-170039`, `competition-hero-170031`, `competition-hero-170026`); a post without a picture shows `news-default`.
- **The Lane Bandit and Bust Through boards** list each account's best: the higher of the score restored from a backup and the best the server's hunts reported (heartbeat event 17). Each page view reads every account.
- **A red `ci` on `main` blocks a deploy tag of that commit** (the deploy needs the green `ci` of the tagged commit's push). A flaky test there holds the deploy back until `ci` is run again or the test is fixed.
- **Merged is not live**: what is on `main` reaches players only with the next `server-X.Y.Z` tag ([Deploys](#deploys)).
