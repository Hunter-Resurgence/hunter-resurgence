# Deploy the website and the community server

For the operator of a community server: how to set it up, deploy it, roll it back, back it up, recover it and release. What the server does is in [server.md](server.md), what the website shows in [website.md](website.md), what the launcher does in [launcher.md](launcher.md). How the scripts work is in [`deploy/`](../deploy) and [`.github/workflows/`](../.github/workflows).

**Every command that stops or restarts `server` drops the players and cuts running hunts: [warn them](#warn-the-players) first** and pick a quiet hour (or let the next deploy do the restart), unless the game is down already.

Commands run on the VPS in `~/web` as the user `deploy`, unless the text says otherwise; lines with `sudo` run as your own administrator user (`deploy` has no `sudo`). `<domain>` is the site's domain, `<vps>` the VPS's address, `<owner>/<repo>` the GitHub repository in lower case, `<account>` a player's user id or handle, `SERVER_DIR` the folder of the server's own files (`~/server`).

**When something is wrong:**

- The site or the game does not answer (502, 526): `docker compose ps` and `docker compose logs --tail 100 server`, then the matching entry below.
- A deploy failed: [When a deploy fails](#when-a-deploy-fails).
- A release must be taken back: [Rollback](#rollback).
- Data is damaged or gone: [Restore for real](#restore-for-real). The whole VPS is lost: [Disaster recovery](#disaster-recovery-on-a-new-vps-from-r2).
- Something must be switched off at once: [Emergency switches](#emergency-switches).
- What happened: [Logs](#logs), [Error tracking](#error-tracking).

## What runs where

One Ubuntu 24.04 VPS behind Cloudflare runs the Docker Compose project `web` of [`deploy/compose.yml`](../deploy/compose.yml):

| Service | What it is for |
|---|---|
| Caddy (`caddy`) | ports 80 and 443; sends each request to the website or to the server ([`deploy/Caddyfile`](../deploy/Caddyfile)) |
| Website (`web`) | [the website](website.md) |
| Community server (`server`) | [the server](server.md) and its database |
| Backup job (`server-backup`) | a copy of the database once a day ([Backups](#backups)) |
| Memory warmer (`server-warm`) | keeps the database in memory ([The database in memory](#the-database-in-memory)) |
| Punch-through server (`natpt`) | multiplayer, UDP 10000 straight on the host ([Punch-through server](#punch-through-server)) |

| Where | What it holds |
|---|---|
| `~/web/` | `compose.yml`, `Caddyfile`, `rollout.sh` and `rollback-level` (every deploy replaces them), `.env`, the files the deploy writes (`versions`, `replaced`, `rollout.lock`, `rollout.pid`, `rollout.log`, `rollout-record/`, `incoming/`: leave them alone), `certs/`, `sites/`, `compose.override.yml`. Changes of this host only go into the override: no deploy touches it |
| `~/server/` (`SERVER_DIR`) | the operator's files: `settings.json`, `install/`, `mirror/`, `images/` ([The community server](#the-community-server)) |
| Volume `web_serverdata` (`/data`) | the database, the key file, the data files |
| Volume `web_serverbackups` (`/backups`) | the database copies |
| Cloudflare R2, optional | the players' pictures ([Picture storage](#picture-storage-r2)) and copies of the database ([Backups in R2](#backups-in-r2)), in two buckets |
| GitHub | builds the images and deploys on a tag ([Deploys](#deploys)) |

[Staging](#staging) is a second, smaller stack on the same VPS; [Local test](#local-test) runs the stack on a PC.

## First start

In this order: prepare the VPS, set up [Cloudflare](#cloudflare) and the [Firewall](#firewall), write the files (with `SERVER_DIR`), set up GitHub, [start the stack](#start-the-stack). Optional: the [picture bucket](#picture-storage-r2) is set up before the first start; [Backups in R2](#backups-in-r2) and [Error tracking](#error-tracking) at any time. For multiplayer also [open UDP 10000](#punch-through-server) at the provider.

### VPS prerequisites

1. Ubuntu 24.04, Docker Engine 25 or newer and the Compose plugin from [Docker's apt repository](https://docs.docker.com/engine/install/ubuntu/). The data volume must support hard links, as a Docker volume does: without them no picture can be saved.
2. A user `deploy`, never root, in the `docker` group. Make the deploy key on your PC (`ssh-keygen -t ed25519 -N '' -f deploy_key`; the private file goes into [GitHub](#github)) and give the VPS the public half:

```
sudo adduser --disabled-password --comment '' deploy
sudo usermod -aG docker deploy
sudo install -d -m 700 -o deploy -g deploy /home/deploy/.ssh
echo '<contents of deploy_key.pub>' | sudo tee -a /home/deploy/.ssh/authorized_keys
echo '<your own public key>' | sudo tee -a /home/deploy/.ssh/authorized_keys
sudo chown deploy: /home/deploy/.ssh/authorized_keys && sudo chmod 600 /home/deploy/.ssh/authorized_keys
```

Your own key lets the later `ssh` and `scp` commands to `deploy` work without `-i`. It worked when `ssh -i deploy_key deploy@<vps> docker ps` and `ssh deploy@<vps> docker ps` run from your PC, both without `sudo`.
3. Let that user read the [Logs](#logs): `sudo usermod -aG systemd-journal deploy` (from its next login).
4. The network shared with other sites, once: `docker network create edge`. Without it `docker compose up -d` stops.
5. Limit the journal to 30 days and 5 GB (its lines hold players' addresses and names; the size limit normally ends a line first, after about two weeks). As root, once:

```
sudo mkdir -p /etc/systemd/journald.conf.d
printf '[Journal]\nStorage=persistent\nMaxRetentionSec=30day\nSystemMaxUse=5G\n' | sudo tee /etc/systemd/journald.conf.d/retention.conf
sudo systemctl restart systemd-journald
```

### The files in ~/web

```
mkdir -p ~/web/certs ~/web/sites ~/server/images ~/server/data-files
```

Create them as `deploy`: a folder that Compose has to create belongs to root (repair: `sudo chown deploy: ~/server/images`). Then put into `~/web/`:

- `compose.yml` and `Caddyfile` from `deploy/` (from your PC: `scp deploy/compose.yml deploy/Caddyfile deploy@<vps>:web/`);
- `certs/origin.pem` and `certs/origin.key`, the [origin certificate](#cloudflare) (`chmod 600 ~/web/certs/origin.key`);
- `sites/`, which may stay empty ([Adding another site](#adding-another-site));
- `.env`, from [`deploy/.env.example`](../deploy/.env.example):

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

Every line is needed: a deploy rewrites the three `*_TAG` lines but never adds one, and without `NATPT_IMAGE` nothing can be pulled. A deploy also writes the lines `LINK_DISCORD`, `LINK_SOURCE`, `SETUP_RELEASE` and `SERVER_LEVEL` itself (the [rollback level](#the-rollback-level) of the version that runs). `SENTRY_DSN` stays empty until [Error tracking](#error-tracking) is set up.

The website's own `settings.json` is optional ([launcher.md](launcher.md#settingsjson); `LINK_DISCORD` and `LINK_SOURCE` win over its links). To use one, put it in `~/web/`, add it to `compose.override.yml` as below, then `docker compose up -d web`:

```
services:
  web:
    volumes: ["./settings.json:/app/settings.json:ro"]
```

Then fill `SERVER_DIR` ([The community server](#the-community-server)): `settings.json` with the [settings this stack needs](#settingsjson-on-the-vps) and the [Admin listener](#admin-listener), `install/`, and your [data files](#data-files-of-the-community-server) in `data-files/`. The server's user must be able to read them (mode 644).

### GitHub

The environment `deploy` holds three secrets, and optionally a fourth. Set Settings → Environments → `deploy` → Deployment branches and tags to `server-*` and `main` only; it has no required reviewer, so whoever can push a `server-*` tag can run a workflow that reads them.

| Secret | Value |
|---|---|
| `DEPLOY_HOST` | the VPS's address |
| `DEPLOY_USER` | the deploy user |
| `DEPLOY_KEY` | the private half of that user's SSH key, without a passphrase |
| `DEPLOY_ALERT_WEBHOOK` | optional: the Discord webhook of the staff channel ([the roll-out's alert](#the-roll-outs-alert)) |

Without the first three a deploy run ends with a notice and deploys nothing.

Two optional repository secrets (Settings → Secrets and variables → Actions), which the launcher's release reads too:

| Secret | Value | Unset |
|---|---|---|
| `LINK_DISCORD` | the Discord invite (`https://`). For the website's feed widget, turn on Server Settings → Widget → Enable Server Widget in Discord | `link_discord` of `settings.json`, else no link |
| `LINK_SOURCE` | the project's repository | the repository the deploy runs from |

A value that is no plain `https://` address (no spaces, `'`, `$` or `#`) fails the deploy before the roll-out. The release has two more settings, `PLAY_SERVER_URL` and `STEAM_APP_ID` ([launcher.md](launcher.md#settingsjson)): an `https://` address that does not redirect, and digits only. Delete a `LINK_BACKUP` secret that is still there.

In a new repository or fork also turn **off** GitHub's default code scanning (Settings → Advanced Security → CodeQL analysis): while it is on, GitHub refuses the results of the `codeql` workflow.

### Start the stack

1. Make the three packages public (they exist after the first `ci` run on `main`): GitHub, the owner's packages `<repo>-web`, `<repo>-server` and `<repo>-natpt`, Package settings, Change visibility, Public. They hold no secrets. (To keep them private, `docker login ghcr.io` on the VPS with a token that has `read:packages` only.) Otherwise a pull says `denied` or `unauthorized`.
2. Push a first server tag ([Deploys](#deploys)): it builds the images, copies the files and starts the stack. `latest` exists only after a deploy.
3. `cd ~/web && docker compose up -d`, then `docker compose ps`: `web` and `server` healthy, `caddy`, `natpt`, `server-backup` and `server-warm` running.
4. Copy the [data files](#data-files-of-the-community-server) into the volume (the command there, then the restart). Do it after the first start, which creates the volume for the server's user.
5. Open `https://<domain>/` through Cloudflare. On a 502: `docker compose logs --tail 100 server`. `curl -s https://<domain>/stats/game` answers JSON; a 404 means `offline_mode` is not `false`, or the connect sample is missing in `install/`.
6. Do [Check that players' addresses arrive](#check-that-players-addresses-arrive) and the [Firewall](#firewall) test.
7. Keep `~/server/settings.json` and the key file off the VPS ([what to keep](#disaster-recovery-on-a-new-vps-from-r2)).
8. Submit `https://<domain>/sitemap.xml` in the search engines' consoles (`robots.txt` cannot name it).
9. Install the script of [Missions audit](#missions-audit) and, if you use them, the [monitors](#monitoring).

### Adding another site

Another Compose project on the same VPS joins the external network `edge` with its public service under a unique alias, and gets a site file in `~/web/sites/`, for example `sites/other.caddy`, with its certificate files in `certs/`:

```
<other-domain> {
	tls /certs/<other-domain>.pem /certs/<other-domain>.key
	reverse_proxy other-web:3000 {
		header_up X-Forwarded-For {client_ip}
		header_up X-Forwarded-Proto {scheme}
		header_up X-Forwarded-Host {hostport}
	}
}
```

Then `docker compose exec caddy caddy validate --config /etc/caddy/Caddyfile && docker compose exec caddy caddy reload --config /etc/caddy/Caddyfile` (a wrong file left in `sites/` also fails the next deploy). Keep the three `header_up` lines for an app that reads those headers: our `Caddyfile` trusts Cloudflare for every site, so without them a visitor can set the left part of `X-Forwarded-For` and his own `X-Forwarded-Host`. Keep copies of site files outside `sites/` or under another ending: Caddy loads every `sites/*.caddy`.


## Deploys

A push of a tag `server-MAJOR.MINOR.PATCH` deploys the website and the community server ([`deploy.yml`](../.github/workflows/deploy.yml)). A merge to `main` deploys nothing, so merged is not live. The launcher has its own `vX.Y.Z` tags ([CONTRIBUTING.md](../CONTRIBUTING.md#releases)), which deploy nothing. Patch: fixes only. Minor: anything new. Major: the operator must do something (a new setting, a file on the host).

### Before the tag

- Do what the release asks of the operator first (a setting, a file, a one-time step). A backup that a clean-up of the release needs is taken before the deploy, not before its `--apply`: the new server may change data from its first start.
- Is the level of the release (`git fetch && git show origin/main:deploy/rollback-level`) higher than `SERVER_LEVEL` in `~/web/.env` (no such line: 1)? Then take [the copy before a deploy](#the-copy-before-a-deploy): the older server will not run on the new data.
- No roll-out may still be working on the VPS (a run that lost its connection turns red, the script can go on): `pgrep -af rollout.sh` shows at most `rollout.sh measure` and `rollout.sh wait`. A deploy beside another roll-out changes nothing and fails.
- Don't deploy between 06:00 and 07:00 in the VPS's time zone: it cuts off the running [missions report](#missions-audit).
- A deploy restarts the server and can cut running hunts: pick a quiet hour.

### Tag, scan, warn, push

One tag at a time: GitHub runs one deploy and keeps only one waiting, so a third tag cancels the waiting one, and the order is not guaranteed.

```
git checkout main && git pull
git log <last server tag>..main --oneline    # what goes out
git tag -a server-X.Y.Z -m "What changed, one line per change"
```

Then [scan](#code-scan-before-a-tag) the tagged commit, [warn the players](#warn-the-players), and only then:

```
git push origin server-X.Y.Z
```

A pushed tag is never moved or reused: after a failure take the next number.

### Code scan before a tag

**No deploy and no launcher release without a successful code scan of exactly the tagged commit.** A newer push to `main` cancels the older scan, so the commit may have none.

The `deploy` run checks this itself before it builds anything, and a run it refuses says why and what to type. It refuses when a language of [`codeql.yml`](../.github/workflows/codeql.yml) has no successful scan of the commit, or when the commit has a finding that is not dismissed, of any severity, even one that a later commit fixed. Dismiss a false positive with a reason on the repository's Security page. A fork needs code scanning on (free for a public repository). `rollout.sh rollback` on the VPS asks for no scan.

The launcher's release checks nothing: before pushing a `v*` tag, and to spare a `server-*` tag a refused run:

```
sha=$(git rev-parse server-X.Y.Z^{commit})
gh api --paginate "repos/{owner}/{repo}/code-scanning/analyses?ref=refs/heads/main&tool_name=CodeQL&per_page=100" \
  --jq ".[] | select(.commit_sha == \"$sha\" and .error == \"\") | \"\(.category) \(.results_count)\"" | sort -u
```

It must print one line for each language of `codeql.yml`'s matrix, each with the number of findings in that commit. When a number is not 0, look at the findings before tagging: the repository's Security page shows the state of `main`, where a later commit may have fixed them already.

When a line is missing, scan that commit by hand, and ask again when the run is green: `gh workflow run codeql.yml --ref main -f sha=$sha`. The results of an older commit then count as the newest of `main` and can reopen or close alerts there, so scan the newest commit afterwards: `gh workflow run codeql.yml --ref main`.

**An urgent fix that cannot wait** (the maintainer decides): set the repository variable `DEPLOY_SCAN_OVERRIDE` to the full sha of that one commit, then push the tag, or re-run the refused run's failed job. If it is refused again, push the next tag number on the same commit.

```
gh variable set DEPLOY_SCAN_OVERRIDE --body $sha
gh variable delete DEPLOY_SCAN_OVERRIDE    # after the deploy
```

Anyone with write access to the repository can set it, as anyone who may push a `server-*` tag. The run's page then warns that the scan was not checked. Every other commit is still checked, so a value left behind skips nothing else.

### Warn the players

A player who is hunting does not read Discord. At least 30 minutes before, on the VPS (the time is UTC: `HH:mm` for today, or `2026-12-10T11:05:00Z`):

```
docker compose exec server dotnet server.dll admin maintenance --at <HH:mm> --minutes 5 --note "New release"
docker compose exec server dotnet server.dll admin maintenance            # what is announced
docker compose exec server dotnet server.dll admin maintenance --cancel   # call it off
```

It prints `announced: <time> UTC (in <n> min)`. Players in a hunt get an in-game notice 30, 10, 5 and 1 minute before, and the website and the launcher show a banner ([Planned downtime](server.md#planned-downtime)). No restart is needed.

### Watch the run

The `deploy` run checks the tag, that its commit is on `main`, that `ci` of that commit passed (it waits up to 30 minutes for a running one) and its [code scan](#code-scan-before-a-tag) (up to 10 minutes for a running one); then it builds the images, copies `compose.yml`, `Caddyfile`, `rollout.sh` and `rollback-level` to the VPS and rolls out ([`rollout.sh`](../deploy/rollout.sh)). `is not on main`: merge first. `ci of <sha> on main is ..., not a success`: nothing was deployed; run the failed `ci` again (`gh run rerun <run id> --failed`) or fix it, then run the deploy again or tag the new commit.

While the server is replaced, the game and the website are unanswered. A start **normally takes about 20 s**, longer after a database change. Caddy holds requests for up to 50 s, so players see a slow reply; after that they get a 502. The roll-out counts as good when, **within 300 s**, every container runs, the website, the server and `play.<domain>` answer, and `/news` and `/stats/online` each answer 200 within 1 s, three times in a row (`web_host` in the server's `settings.json` must be `SITE_DOMAIN`). At worst it ends after about 25 minutes plus the download, which gets 5 minutes. A release whose first start needs longer (a long database change: measure it on a copy of the live data) must raise `bound` in `rollout.sh` and `start_period` of `server` in `compose.yml` to the same number before the tag, and `timeout-minutes` of `Roll out` in `deploy.yml` when both starts and the download can pass 30 minutes.

### Check after

- The run is green.
- `https://<domain>/` opens, and the in-game page works. The game's browser and Cloudflare can keep a file of that page for up to 4 hours after the change (`client.js`, `client.css` and `libs.css` get a new address when they change).
- The run's summary has the **roll-out record** 5 to 6 minutes after the roll-out: how it ended, the gap without answers, the hunts running and cut, when answers were fast again, and the server's errors in its first 5 minutes. A bad record also [alerts the staff](#the-roll-outs-alert).
- **Did the deploy change what a hunt pays, or how animals behave?** Add an entry to `stats_markers` of `settings.json`, with `at` the time it went live, so that its effect can be seen in the statistics ([Statistics over time](server.md#statistics-over-time)).

### The roll-out's record

Without a record in the summary, read `cat ~/web/rollout-record/*/measure.log`. `No roll-out record`: nothing was rolled out (the download failed), another roll-out started, or the measurement died. `not measured` for the hunts on a new server is normal once. The record holds counts and seconds only.

### The roll-out's alert

The staff's Discord channel gets one message when a roll-out did not end healthy, when it has no record, or when a number of the record is over its limit or was not measured. It names the tag, the reason and the run, and the rollback command where that is a next step. It rolls nothing back. **Read the end of the run's log first**, then see [When a deploy fails](#when-a-deploy-fails), or [go back](#rollback). A run cancelled by hand during the roll-out sends nothing: look at the server yourself.

| Limit (repository variable) | Alert when over |
|---|---|
| `DEPLOY_ALERT_SECONDS`: seconds until `/stats/online` answers under 1 s again | 120 |
| `DEPLOY_ALERT_ERRORS`: errors (5xx) in the new server's first 5 minutes | 20 |
| `DEPLOY_ALERT_HUNTS_CUT`: hunts cut | 5 |

It needs the secret `DEPLOY_ALERT_WEBHOOK` ([GitHub](#github)); without it the reasons are only in the run's log. Check it by hand: Actions → deploy-alert-test → Run workflow on `main` posts one message that starts with `TEST`, and fails when it could not.

### When a deploy fails

The end of the run's log says which case it is and names what failed. Container lines can name players, so the public run log doesn't show them: on the VPS, run the `journalctl` command the run's log prints.

| The run says | State | Do, in `~/web` |
|---|---|---|
| `putting the new files in place failed` | Nothing was restarted | Free disk space, then Re-run failed jobs. No `docker compose` command before that |
| `cannot pull the images` | Nothing was restarted. The new `compose.yml`, `Caddyfile` and `.env` link lines are on the VPS already | See that the three packages are public and GitHub is up, and that the download did not need more than its 5 minutes; Re-run failed jobs |
| `do NOT re-run the deploy job` | The new server runs and is healthy, but `/news` or `/stats/online` stayed slow. Nothing is rolled back | Look at the pages. **Once they are fast**, run the command the log prints, with both shas: `sh rollout.sh <sha> <natpt sha>`. It restarts nothing. It worked when it ends without an `::error::` line and `tail -1 versions` names the sha. **If they stay slow:** [go back](#to-the-version-before). A re-run of the job can restart the server. Then run [discord-release-threads](#discord-threads-at-release) with the tag, or leave the replies to the next deploy |
| `nothing rolled back: the server of <sha> runs and is healthy`, without the line above | The new server runs; Caddy, `web`, `natpt` or an address fails. It may have migrated the database: **don't put the old images back by hand**; `rollout.sh rollback` checks whether they may run | `docker compose ps && docker compose logs --tail 100 <service>`, repair, then `docker compose up -d && docker compose exec -T caddy caddy reload --config /etc/caddy/Caddyfile` |
| `fails and nothing is put back` | **The game is down.** The release has a higher [rollback level](#the-rollback-level), or the version before was not healthy | `docker compose logs --tail 100 server`, repair, start again with the commands the log prints; `sh rollout.sh <sha> <natpt sha>` must end without an `::error::` line. If it cannot be repaired, the reason in the log decides. **`was not healthy`: the database stays.** Roll out an earlier version that ran well, [by hand](#by-hand); [compare the levels](#the-rollback-level) first. **A higher `rollback level`:** [Going back over a schema change](#going-back-over-a-schema-change), also when the schema is the same |
| `back to the previous images` | The old images run again, **with the new** `compose.yml` and `Caddyfile`. The script does not check them. If the old server does not start, look in [the table](#going-back-below-a-version-do-this) for entries it refuses | `docker compose ps`, open `https://<domain>/`, read the failure, repair, tag again |
| `runs, and the previous images were not put back, but ... still fails` | The new server runs after a second start; what the line names fails | Repair it, then the commands the log prints |
| `opens the database: starting it again` | The version was started again and nothing checks it | `docker compose ps`; if it fails again, the commands the log prints |
| `in place and healthy after a second start` | The new release runs; the run stays red | Read why the first start failed or was slow. Don't push the same version again |
| `NOT in place` | **The game is down** | `docker compose ps && docker compose logs --tail 100 server`, repair (a refused `settings.json`, a full disk, a missing file), then `docker compose up -d && docker compose exec -T caddy caddy reload --config /etc/caddy/Caddyfile`. If it cannot be repaired, the log decides. **`migrated the database`:** [Going back over a schema change](#going-back-over-a-schema-change). **`could not be checked`:** repair what the check printed (the `journalctl` command), then [go back to the version before](#to-the-version-before), which keeps the database; only when the older server says `the database is from a newer server`, the copy |

**After a repair or a second start, finish with `sh rollout.sh <sha> <natpt sha>`** (`SERVER_TAG` and `NATPT_TAG` in `~/web/.env`). It restarts nothing that runs well, and only then can the next release be rolled back to this one.

**After a run that was cancelled, timed out or lost its connection,** the roll-out on the VPS goes on to its end, at most about half an hour. What it prints is in `~/web/rollout.log`; follow it with `tail -f ~/web/rollout.log` until `pgrep -af rollout.sh` shows at most `rollout.sh measure` and `rollout.sh wait`. **Check that its first line is of that run:** the time (UTC), `deploy`, the commit and `ROLLOUT_ID=<the number in the run's address>-<attempt>`. Container lines can name players, so the public run log doesn't show them and `rollout.log` does not keep them: the file names the `journalctl` command that shows them. It worked when `tail -1 ~/web/versions` names the new sha, the log has no `::error::` line and `https://<domain>/` opens; the run stays red, so run [discord-release-threads](#discord-threads-at-release) with the tag, or leave the replies to the next deploy. With an `::error::` line, use the table above. Otherwise the roll-out was cut off (a reboot, `kill`) or, when the first line is of an earlier run, never started, and the server may be stopped: look at `grep _TAG ~/web/.env`:

- **It names the new version:** finish with `sh rollout.sh <sha> <natpt sha>`, both from `.env`, inside `tmux`. If its server fails, the version before comes back when that is safe.
- **It names the old version:** if `docker compose ps -a` shows a stopped container, `docker compose up -d`. Then `cat replaced`: when it starts with the new sha, the release failed and the old images were put back, so don't re-run it (see `back to the previous images`). Otherwise Re-run failed jobs.

**To stop a roll-out on purpose** (cancelling the run does not): while `pgrep -af rollout.sh` still shows a roll-out, `kill "$(cut -d' ' -f1 ~/web/rollout.pid)"`, never `kill -9`. It ends after the step at hand, during the download at once. Then go on as after a cut-off.

After an automatic rollback to before server-1.109.0, mute the [monitors](#monitoring).

### Images on the VPS

After a healthy roll-out the VPS keeps, for each image, the running version and the two before it (`cat ~/web/versions`: oldest first; the website's, the server's and the punch-through commit, then the rollback level; and `docker image ls`), so a [rollback](#rollback) to one of those needs no download. GHCR keeps the newest 20 pushes of each package (cleaned on Mondays by the `ghcr-retention` workflow, or by hand: `gh workflow run ghcr-retention.yml -f dry_run=true` only lists; with `false` it deletes for good). Never run `docker image prune -a` or `docker system prune` on the VPS: they remove the rollback images.

## Rollback

**Don't go back before server-1.90.1: fix forward.** Its images are the oldest kept. An older server shows no picture of the bucket (before server-1.86.0), enforces no address ban or hold and never deletes stored addresses (before server-1.82.0), and before server-1.76.0 refuses today's database. If the release **changed the database**, the old images alone are not enough: [Going back over a schema change](#going-back-over-a-schema-change). A rollback cuts running hunts: [warn the players](#warn-the-players).

### To the version before

1. Read [the table](#going-back-below-a-version-do-this) for the version you go back to.
2. On the VPS, inside `tmux` (it can take over 20 minutes):

```
cd ~/web && sh rollout.sh rollback <sha of the bad release>
```

It keeps the database, and checks first that the older server may run on it. It worked when it ends with `rolled back from <bad> to <older>`. Otherwise it says:

- `opens the database: back to the images of <bad>`: the older server failed, and the bad release runs again. Read why in the lines above.
- `rolled back to <older> and its server runs, but ... still fails`: the older version runs; repair what the line names.
- `the rollback from <bad> to <older> is not finished`: run the command it names.
- Anything else: [When a deploy fails](#when-a-deploy-fails).

After a dropped connection the command goes on: `tmux attach`, or `tail -f ~/web/rollout.log`, whose first line reads `rollback`, the older commit and `from <bad>`. Run it again only when `pgrep -af rollout.sh` shows no `rollout.sh rollback` and the log does not say how it ended. If it then says `what ran before the running <older> is not noted`, the rollback is already done: `SERVER_TAG` in `~/web/.env` is the older commit.

3. Before the next `server-*` tag, revert or fix the bad release on `main`, do what [the table](#going-back-below-a-version-do-this) says for the roll-forward, and don't re-run the bad release's job.

**`no rollback, nothing changed: <reason>`:**

- **A lower rollback level:** only with the database copy ([Going back over a schema change](#going-back-over-a-schema-change)).
- **No recorded level:** [compare the levels](#the-rollback-level). When the older one is not lower and that version ran well before, go back [by hand](#by-hand) and **keep the database**: the copy would lose everything played since. When it is lower, or the schema differs: only with the copy.
- **`SERVER_TAG` in `~/web/.env` is not the bad release** (also `the server runs ..., not ...`): that one is gone already, and there is nothing to go back from.
- **Otherwise,** and when the version before was not healthy: an earlier version that ran well, [by hand](#by-hand), or [by a new tag](#by-a-new-tag) when it can wait. [Compare the levels](#the-rollback-level) first.

### The rollback level

`deploy/rollback-level` is one number. A pull request raises it, to one more than on `main`, when an older server must not run on the data the new one writes, and always when the database schema changes. Then neither the roll-out nor `rollback` puts an older server on that data.

**Compare the levels before you go back by hand or by a new tag:** neither checks anything. Look both versions up in the repository, the running one (`SERVER_TAG` in `~/web/.env`) and the older one, because the VPS does not always know them:

```
git fetch
git show <sha>:deploy/rollback-level                              # "exists on disk, but not in" or "does not exist in": level 1
git show <sha>:server/Server/Store.cs | grep "const int Version"  # the schema; must print a number
```

When the second command prints no number, the sha is wrong or not fetched: decide nothing from it.

- **The older version is server-1.90.1 or later, the schema is the same, and its level is not lower than that of any version that has run on this database since it was last restored from a copy** (also one that failed, or that you went back from with the database kept): keep the database, and do what the table below says.
- **Otherwise:** only with the copy, [Going back over a schema change](#going-back-over-a-schema-change).

This comparison counts, also where the script says `none recorded, only with the database copy`.

### Going back below a version, do this

**Do every row that is newer than the version you go back to, not only the nearest.** And while the older server runs:

- **Back to before server-1.109.0: approve no backup, and keep profile claims off** (`archive_db` in `settings.json` names a file that does not exist; set it before the older server starts): an older restore or claim loses things players got here, and the newer server then pays some rewards again.
- **The older server refuses rules it does not know, and then does not start.** Take the entries the rows name out of `mission_rules.json` or `settings.json` first. The automatic way back does not see this. Put `mission_rules.json` and the current mission texts back **before** the roll-forward, with only the copy commands of [Data files](#data-files-of-the-community-server) and of [Mission, item and page texts](#monthly-and-other-regular-tasks), and **no restart**; put the entries of `settings.json` back **after** it (`archive_db` just before it: the running server does not read it again).
- **Before the roll-forward,** run `docker compose logs server | grep 'start passes: missions checked'`. No line: `docker compose exec -T server-backup rm -f /data/passes.stamp`, or the newer server skips work it needs to do.

| Going back to before | Do |
|---|---|
| the release with `admin ban-device` | Only when a PC was banned. The bans of its accounts stay, but the older server does not refuse the PC: a new account can sign in on it. The PC bans are kept in the database and count again after the roll-forward: then run the preview again for accounts made in between. |
| the release with `admin referral take-back` (#2678) | Only when `--apply` was run. The older server does not pay back what was taken, and pays a taken step again only when enough other recruits reach it; but it accepts the codes of cancelled accounts and pays those accounts as recruiters. After the roll-forward, `admin referral list` shows such recruits under them: take those back the same way. It also leaves `referral_takebacks` rows behind when it adopts or deletes an account: check them for such accounts |
| the release with the key file check (#2667) | Only when the anti-cheat service is or was on. The older server does not check `state.db.jwtkey`: with a missing or different file it deletes the stored anti-cheat decisions when it starts. If this release's server refused to start over that file, put the right one back **before** an older server starts. The automatic way back starts the older server too, so check **before** you deploy this release that the file is in place |
| the release with the small installer (#2630) | When `SETUP_RELEASE` names an `installer-` tag: **first** put a launcher release's tag into the repository variable and into `~/web/.env`, or the older page's Download button leads to no file. After an automatic way back, do it then and run `docker compose up -d web` in `~/web` |
| the release with the harvest card's "with position" tick (#2655) | Run the card command below before the older server starts, or right after an automatic way back. The older server cannot read a card with the tick on: it shows the default card, and a player who saves it loses their own. The command keeps the cards and turns the tick off |
| the release with daily 2107 by clue or spot (#2601) | **When you upload its [mission texts](server.md#mission-texts),** keep the previous `<lang>.mt.json` files and put them back **before** the older server starts (after an automatic way back, put them back and restart the server): it asks for a spot only |
| server-1.113.0 (the easier Christmas dailies, #2561) | **When you upload its [mission texts](server.md#mission-texts),** keep the previous `<lang>.mt.json` files. Put those back **before** the older server starts, or players in other languages read the new targets while it judges the old ones; after an automatic way back, put them back and restart the server. An account without the event's content that has daily 2128 or 2133 open keeps it until the UTC day ends, and an open spot step asks for a coat its game does not show |
| server-1.112.0 | **Before:** list the accounts whose deletion is still ordered (command below). The older server deletes none of them; the roll-forward goes on with it. Meanwhile approve no backup of such an account, and neither `admin ban` and `admin unban` nor `admin revoke --delete` it. Broken daily streaks that could be continued are kept, but not offered. `store_items` does not count: the catalogue's prices apply, and withdrawn items are sold |
| server-1.111.0 | **First** take every `named animal` rule with a weight range (`<min> to <max> kg`) out of `mission_rules.json` |
| server-1.110.0 | **First** the same for every `spawn` rule with a weight range |
| server-1.109.0 | Mute the four [monitors](#monitoring) before, unmute after the roll-forward. **First** take the rewards out of the `referral` block of `settings.json`, but keep the block; after the roll-forward put them back and read the dry runs of `admin referral pay-welcome` and `pay-qualified` before any `--apply`. While it runs: never `admin referral pay-qualified --apply`; content packages are public, also with `content_sign_in` `true`; with anti-cheat `enforce`, everything left out is on the boards again; a mounted wolverine is served to every game. After the roll-forward: `admin hold --report <account>` for hunts of held accounts, which posted no line; pay [Hard days](https://github.com/hunter-resurgence/hunter-resurgence/blob/server-1.110.0/docs/deploy.md#hard-days-backpay) still due (after the next deploy and again 16 days later) |
| server-1.108.0 | Nothing more. An account deleted meanwhile, whose player signs in again within an hour of the roll-forward, keeps its anti-cheat hashes as long as the new account |
| server-1.107.0 | A tag deploys nothing: go back [by hand](#by-hand) |
| server-1.106.0 | Never `admin harvest-flags --clear` or `--void` on rows of state `carcass`. Running games get the plain looks until restarted. After **every** roll-forward: `admin carcasses`, then `admin carcasses --apply` |
| server-1.105.0 | Never `admin missions-rollback --apply` on the old server (it reopens objectives that are then paid again). The trophy feed can post an animal a second time |
| server-1.103.0 | **First** take every `finish_all` entry out of `mission_rules.json`; it must be back before any `admin missions-rollback` or `missions-audit` |
| server-1.100.0 | **First** take the webhook out of `trophy_feed`: its posts can ping players |
| server-1.97.0 | **First** take every competition with a coat id of 95 or higher out of `settings.json`, and every rule that names such a coat out of `mission_rules.json` |
| server-1.95.0 | Never `admin event-prizes --apply` on the old server (it pays all tiers together, not the highest). **First** take out of `settings.json` every `mission_reward_bonus` period with `dailies_only` (the old server pays it on **every** mission) and every competition with `rule.antlers` (the server does not start) |
| server-1.94.0 | First run the old image's `admin missions-recheck` on a **copy** of the database: if it lists objectives, fix forward instead (they would be paid twice). After the roll-forward: `admin missions-audit`, then `missions-rollback --apply` with the [server stopped](#with-the-server-stopped) |
| server-1.93.0 | **First** take `visible_from` out of `competitions`, and every `pickup` rule out of `mission_rules.json`. Flagged harvests come back onto the boards and stay there after the roll-forward: open an issue to have them filled again. A restore of an account with a flagged harvest fails with `FOREIGN KEY constraint failed` (below) |
| server-1.92.0 | Harvests made meanwhile are missing from the competitions after the roll-forward: **no `admin competition-prizes`** until they are filled again; open an issue for that. A restore of an account with a voided competition result fails the same way: delete its rows of `competition_voids` too, and void again after the roll-forward |

The cards with the tick:

```
docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; c = sqlite3.connect('/data/state.db'); print(c.execute('UPDATE accounts SET harvest_card = json_remove(harvest_card, ?) WHERE json_extract(harvest_card, ?) IS NOT NULL', ('$.reservePosition',) * 2).rowcount); c.commit(); c.close()"
```

The ordered deletions:

```
docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; print(*sqlite3.connect('file:/data/state.db?mode=ro', uri=True).execute('SELECT account_id, datetime(ts, \'unixepoch\') FROM account_deletions'), sep='\n')"
```

For the `FOREIGN KEY` failure, or before `admin mp-harvests --apply` moves a flagged harvest (the account's flags are lost):

```
docker compose stop server server-backup
docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; c = sqlite3.connect('/data/state.db'); c.executescript('DELETE FROM harvest_flags WHERE account_id = <account id>'); c.commit(); c.close()"
docker compose up -d
```

### By a new tag

**It checks no rollback level: compare the levels first.** A new, higher tag on an older commit of `main` deploys it like any other ([Deploys](#deploys): scan, warn, push): `git tag -a server-X.Y.Z <older sha> -m "Roll back to server-<old>"`, then `git push origin server-X.Y.Z`. That commit brings its own `compose.yml`, `Caddyfile` and `rollout.sh`, and its own deploy run: one that [checks the code scan](#code-scan-before-a-tag) also refuses for a finding fixed since, so an urgent rollback to such a commit needs the override. Check that the run really rolled out: `SERVER_TAG` in `~/web/.env` is the older sha.

A commit up to server-1.112.0 brings a `rollout.sh` without `rollback` and without the lock: start nothing by hand while its run works, and delete the `SERVER_LEVEL` line of `~/web/.env` afterwards.

A commit from before server-1.107.0 cannot be deployed this way: its workflow reads no secrets, so the run ends **green and deploys nothing** (and the next deploy takes that tag as released, so [Discord threads](#discord-threads-at-release) of earlier changes are not told). Go back by hand, or, when the images are gone, put `DEPLOY_HOST`, `DEPLOY_USER` and `DEPLOY_KEY` back as repository secrets for that one run and delete them right after.

### By hand

For a version other than the one before (or that one, when only its level is not recorded), when it cannot wait for a run. **It checks no rollback level:** [compare](#the-rollback-level) the levels and the schema first. It downloads the images first, so it needs GHCR. `<older sha>` and `<natpt sha>` are the second and third field of its line in `~/web/versions`, or `git log -1 --format=%H <older sha> -- server/natpt`. In `~/web`, inside `tmux`:

```
sh rollout.sh <older sha> <natpt sha>
```

It worked when it ends without an `::error::` line and `tail -1 versions` names the older sha; otherwise see [When a deploy fails](#when-a-deploy-fails). `manifest unknown` for `natpt`: give the running one, the `NATPT_TAG` line of `~/web/.env`. A version from before server-1.105.0 exists only under the repository's previous owner: put that owner into the three `*_IMAGE` lines, and the current one back before the next deploy, or at once when the command fails (then `sh rollout.sh <newer sha> <its natpt sha>`). The next deploy writes the tags again.

### Going back over a schema change

**The players are cut off until step 5 is done, and everything played since the deploy is lost** (keep it in a copy, step 4). It needs [the copy before the deploy](#pre-deploy-copies); without it only an older daily copy is left. The order matters: **tags first**, or the new server starts on the restored copy and migrates it again.

1. Note `SERVER_TAG` in `~/web/.env`: that is `<new sha>`.
2. Put the old tags into `~/web/.env` and take the level out. The older sha and its natpt sha are the second and third field of its line in `~/web/versions`; a version that is not listed there never passed its checks ([By hand](#by-hand) says how to find its natpt sha). **Not with `rollout.sh`:** it would start the older server before the copy is back.

```
sed -i -e 's/^WEB_TAG=.*/WEB_TAG=<older sha>/' -e 's/^SERVER_TAG=.*/SERVER_TAG=<older sha>/' -e 's/^NATPT_TAG=.*/NATPT_TAG=<natpt sha>/' -e '/^SERVER_LEVEL=/d' .env
```

3. `docker compose stop server server-backup`
4. Keep what was played on the new version (the folder also holds the key file). If this fails, don't go on:

```
docker compose run --rm --no-deps --entrypoint sh server-backup -c 'mkdir /backups/post-<new sha> && cp /data/state.db* /backups/post-<new sha>/'
```

`File exists`: an earlier rollback used this name, take another one (`post-<new sha>-2`). After a copy that broke off, remove its folder before the next try.

5. Do [Restore for real](#restore-for-real) from its step 2 with `/backups/pre-<sha>/state-<yyyymmdd>.db` as the copy, the [check of the IP bans](#restore-ip-bans) included. Its `docker compose up -d` starts the old server on the old database.

**Forward again to the data of `post-<new sha>`.** **The players are cut off until the end, and everything played since the rollback is lost** (it stays in the folder you make now): put the new tags into `.env` (step 2, then add the line `SERVER_LEVEL=<level of the new sha>`), stop the two services, keep the present database in a folder of its own (step 4, another name), then put back the database **with its `-wal` file** when there is one (it holds the last changes):

```
docker compose run --rm --no-deps --entrypoint sh server-backup -c 'rm -f /data/state.db-wal /data/passes.stamp && cp /backups/post-<new sha>/state.db* /data/ && rm -f /data/state.db-shm' &&
docker compose run --rm --no-deps server admin migrate &&
docker compose run --rm --no-deps server admin ban-ip --list &&
docker compose run --rm --no-deps server admin card-copies
```

Then [raise the counters](#picture-numbers) from the folder you just made (accounts made since the rollback have pictures under those numbers), do the [check of the IP bans](#restore-ip-bans) and `docker compose up -d`.


## The community server

### What goes into SERVER_DIR

`~/server/` (`SERVER_DIR` of `.env`), mounted read-only in the server at `/srv`, never committed:

```
settings.json     from server/Server/settings.example.json, with the real values
install/          from your own licensed copy of the game (below)
mirror/           saved static pages (server.md)
images/           the slot pictures (images.md) and the game's avatars
avatar-uploads/   optional: saved thumbnails of players' uploaded avatars, 242/<uid>.jpg
data-files/       your copy of the data files (below)
```

Routing: requests of the player kit (header `X-Game-Host`), the game's direct host and the server's own paths of `<domain>` go to the server, the rest to the website. The path list is in [`deploy/Caddyfile`](../deploy/Caddyfile); a change of it goes into [`deploy/sites/staging.caddy.example`](../deploy/sites/staging.caddy.example) too, which `ci` compares.

`install/` needs no full copy of the game: one archive pair with the entries the server reads ([server.md](server.md#run-it)), `game/json_connect_results.json` and `game/json_inventory.json` are enough; what the pair lacks must then be in `mirror/`. Without the saved page program in `mirror/` the in-game pages are those of your install, with this server's lodge pages ([the previous page](server/current-build.md#previous-page)). Still missing then: the data files, the pictures your install does not hold and the species names that match a non-English trophy shot.

`images/` may be empty (each picture is then a labelled box, and the game's avatars are broken pictures). To upload the pictures from your PC; this **deletes every picture at the top of `images/` first**, so send the whole folder:

```
ssh deploy@<vps> "mkdir -p '<server dir>/images' && find '<server dir>/images' -mindepth 1 -maxdepth 1 -type f -delete"
tar -C <pictures folder> -cf - . | ssh deploy@<vps> "tar -C '<server dir>/images' -xf -"
ssh deploy@<vps> "cd ~/web && docker compose restart web"
```

The server reads avatars at each request; the website reads the folder at its start, hence the restart. A start line `mirror: WARNING` is about pictures in `mirror/`: replace or delete those reported as "no picture or unreadable" (often a saved HTML page), and fix permissions for "unreadable" folders. A replaced file is served at once ([mirror pictures](server.md#mirror-pictures)). Don't rename a mirror file: its name is the address it answers.

### settings.json on the VPS

Start from [`server/Server/settings.example.json`](../server/Server/settings.example.json); every key is described in [server.md](server.md#run-it). Relative paths are relative to the file. What this stack needs:

```
"offline_mode": false,
"geoip_file": "geoip.mmdb",                  (only with the distance-dot file below)
"web_host": "<domain>",
"game_web_host": "<the game's web host>",    (and the other host keys of the game)
"install_dir": "install",
"data_dir": "/data",
"mirror_dir": "mirror",
"images_dir": "images",
"listeners": [
  { "address": "0.0.0.0", "port": 8080 },
  { "address": "127.0.0.1", "port": 8081, "admin": true }
],
"trusted_proxies": ["172.30.10.2", "172.30.10.3"],
"website_peers": ["172.30.10.3"],
"host_header": "X-Game-Host",
"nat_host": "nat.<domain>",
"natpt_clients_file": "/natpt/clients"
```

`offline_mode` must be `false`: the example's `true` gives every visitor without a sign-in the same local account. Then go through the [settings](server.md#run-it), `review_webhook` (your alerts) first.

The two addresses are Caddy's and the website's, fixed in `compose.yml`, which also gives them to the website (`FORWARDED_TRUSTED`): change all together. Without them in `trusted_proxies` every player has Caddy's address. Never add Docker's gateway or subnet there. A `recordings_dir` left from an old file can be deleted.

### Change a setting

1. Keep a copy, and test a risky edit beside the live file first: `cp ~/server/settings.json ~/server/settings.new.json`, edit, then `docker compose exec -T server dotnet server.dll --settings /srv/settings.new.json check-hosts` (it stops at once on a wrong value; only a message that names a setting counts here, not the list of hosts), then `mv ~/server/settings.new.json ~/server/settings.json`.
2. `docker compose logs --tail 20 server`: within 5 s the server says what it took, or `<key>: changed, needs a restart` for the keys that are read at the start only ([which](server.md#settings-reload)).
3. Only for those: `docker compose restart server`. `docker compose up -d` does **not** restart it when only the file changed.

**Fix a refused file at once** (`settings: not applied, every setting in force stays: <key>: <why>`): the running server keeps the old values, but the next restart or deploy stops on it, and the automatic rollback cannot save that deploy.

**Daily missions pay twice during an event** (needs server-1.95.0 or newer, which knows `dailies_only`; an older one pays twice on **every** mission):

```
"mission_reward_bonus": [{"from": "2026-12-20T13:00:00Z", "until": "2027-01-10T23:00:00Z", "multiplier": 2, "name": "Christmas daily missions x2", "dailies_only": true}]
```

The period ends by itself. **Competitions** ([server.md](server.md#competitions)): a wrong definition is refused while the server runs, but the next start stops on it. Test the new file on a copy of the database first:

```
docker compose exec -T server-backup dotnet server.dll --settings /srv/settings.new.json admin competition-check /backups/state-<yyyymmdd>.db
```

It lists each competition and `0` differing lines. Seasons do not start by themselves: start each with the admin API's season start ([server.md](server.md#leaderboards-and-seasons)); the original game did it on 1 March, June, September and December.

### Data files of the community server

The server reads five files from `/data`: `catalogue.json`, `avatars.json`, `challenges.json`, `mission_rules.json` and `mission_areas.json` ([server.md](server.md#data-files)). Its start log says where each came from and warns for a missing one. Keep your copy in `~/server/data-files/` (the volume is not in the backup). **Never copy an old `spawn.json` or `named_animals.json` over the live ones**: the running server writes them (the command below leaves them out). **Installing or changing `mission_areas.json` makes the next start finish and pay open objectives:** list them first on a copy of the database with the file in place (`admin migrate`, then `admin missions-recheck`), and put it into `/data` before the first server that reads it.

To change a file, edit it in `data-files/`, then:

```
docker run --rm --user 1654 -v web_serverdata:/data -v ~/server/data-files:/in:ro alpine sh -c 'set -e; for f in catalogue avatars challenges mission_rules mission_areas; do [ -e "/in/$f.json" ] || continue; cp "/in/$f.json" /data/; done'
docker compose restart server
```

After a `mission_areas.json` change the log has `missions: <n> shapes from mission_areas.json` and no `mission_areas.json: WARNING`.

A new store item: make a new `catalogue.json` ([store catalogue](server.md#the-store-catalogue)) and copy it as above. Prices and what is sold: [`store_items`](#prices-and-what-the-store-sells). A sale: `store_sales` in `settings.json`.

### Prices and what the store sells

Without a restart, in the `store_items` block of `settings.json` ([server.md](server.md#store-items)):

1. Edit a copy of `settings.json` beside it (the container sees that folder as `/srv`).
2. `docker compose exec server dotnet server.dll admin store-items --check /srv/<name of the copy>` prints each item's old and new values, or the wrong key.
3. A lower price refunds recent buyers: look at the dry run first, `docker compose exec -e SERVER_SETTINGS=/srv/<name of the copy> server dotnet server.dll admin price-refund` ([price refunds](server.md#price-refunds)).
4. Install the copy as `settings.json`.
5. It worked when the log has a `store_items:` line for each changed item, and after a cut a `price refunds:` line. The website shows the new prices within 5 minutes.

### Monthly and other regular tasks

| When | Task |
|---|---|
| Every month | New distance-dot file (below) |
| Every four weeks | [Remove old database copies](#old-copies) |
| After the first deploy, then every few months | [Restore drill](#restore-drill) |
| Now and then | [Cloudflare's ranges](#firewall) |
| When the texts change | Copy the text folder (below) |

**Distance dots** (DB-IP's free file, CC BY 4.0: its credit on the Servers page must stay): download `https://download.db-ip.com/free/dbip-city-lite-<yyyy>-<mm>.mmdb.gz`, unpack it into `~/server/` under a new name, then `mv ~/server/<new name> ~/server/geoip.mmdb` (never write into the live file). The next start reads it (`docker compose logs server | grep "distance dots"`); a deploy restarts anyway.

**Mission, item and page texts** (`mission-texts`, `item-texts`, `page-texts`): copy the folder from your PC and restart:

```
tar -C <folder> -cf - . | ssh deploy@<vps> "cd ~/web && docker compose exec -T server sh -c 'mkdir -p /data/<name> && tar -C /data/<name> -xf -'"
ssh deploy@<vps> "cd ~/web && docker compose restart server"
```

For a speaker of a language to check the page texts, make a review list (key, English, our text) from `en.json` and `<lang>.mt.json`; corrections go into `<lang>.fix.json`, which wins and which no new translation overwrites ([server.md](server.md#page-texts-files)).

### Emergency switches

Edit `~/server/settings.json`; all take effect within 5 s unless marked.

| Problem | Switch |
|---|---|
| Direct starts of the game break | `"game_direct": false` ([cuts off players](#the-games-direct-host)), or `game_direct_min_launcher` for one broken launcher |
| The decompression patch breaks the game | `"game_compression": false` |
| The device key breaks sign-ins | `"session_bind": "off"` |
| A trophy feed post or webhook | [Trophy feed](#trophy-feed) |
| A bad event or content package | [Withdraw](#withdraw-content) |
| One account | `admin hold-account`, `admin lock-account`, `admin ban` ([below](#admin-commands-on-the-vps)) |
| One PC, with every account that used its launcher | `admin ban-device` ([PC bans](#pc-bans)) |

### Admin commands on the VPS

<a id="backfill-bundle-shares-runbook"></a>Run them in `~/web`: `docker compose exec -T server dotnet server.dll admin <command>`. Each command and its arguments are described in [server.md](server.md#admin-api) and by the server's own usage text. Read the release notes first: some one-time steps need their backup **before the deploy**. Before a one-time `--apply` that changes many accounts, rehearse it on a copy of the live database (`admin migrate` on the copy, then the dry run) and read the dry run.

A command says the database is behind: with the server **stopped**, `docker compose run --rm --no-deps server admin migrate`, then start. Never beside a running server.

#### Safe on the running server

- Every dry run (the command without `--apply`) and the lists and reports.
- Changes of one account or row: `item`, `em`, `gm`, `ban`, `unban`, `ban-device`, `unban-device`, `message`, `maintenance`, `news`, `rescore --account <id> --apply`, `mark-restored ... --apply`, `carcasses --apply`, `shot-names --apply`, `avatars --from-game --apply`, `card-copies`. Take a [backup](#backups) before one that changes player data.
- `coverage` (without `admin`), `mission-weapons` and `weapon-families` use a scratch folder.

`claim`, `import`, `review ... approve`, `review reject`, `review shots ... reject`, `admin avatars`, `admin avatar reset` and `admin revoke --apply` write or delete pictures: they need the [admin listener](#admin-listener) and `exec`, not `run`.

**Never on the live database:** `admin boards-check` migrates and writes the file it is given; give it a copy of `state.db` outside `/data`.

#### PC bans

Beside the running server. Preview first, and apply with the check code it prints:

```
docker compose exec -T server dotnet server.dll admin ban-device <account> "<reason>"
docker compose exec -T server dotnet server.dll admin ban-device <account> "<reason>" --apply --expect <check code>
docker compose exec -T server dotnet server.dll admin ban-device --list
docker compose exec -T server dotnet server.dll admin unban-device <key>
```

On a shared PC (a family's, an internet cafe's) the ban takes every account that used the same Windows user's launcher: read the whole list, and narrow it with `--only-key` when it holds more than you mean. The PCs reached only through others stay free unless you add `--with-linked`. What the ban does: [server.md](server.md#pc-bans).

#### With the server stopped

`--apply` of `missions-rollback`, `missions-backfill`, `mp-harvests`, `ethics`, `ammo-fit`, `empty-ammo`, `used-up-stacks`, `empty-hunts`, `restore-repair`, `backfill-bundle-shares`, `event-prizes`, `competition-prizes`, `mission-rewards`, `body-fix`, `faces`, `backfill-rewards`, `backfill-lodges`, `weapon-skills`, `restore-stats`, `restore-skills` (after `restore-stats`) and `renumber-lodge` (nobody in a lodge). For `missions-backfill` and `ethics` with one `--account`, see [below](#one-account-beside-the-running-server). Order: dry run, read it, [backup](#backups), announce, then:

```
docker compose stop server && docker compose run --rm --no-deps server admin <command> --apply; docker compose start server
```

The server is started again even when the command fails. A dry run afterwards lists nothing. Commands that take `--undo <new file>` need it: keep the file in `/data`.

#### One account, beside the running server

`admin missions-backfill --account <id> --apply` and `admin ethics --account <id> --apply` also run beside the server, and hunts go on, when all of these hold:

- the command runs in the running server's container (`docker compose exec`, not `run`);
- `settings.json`, `catalogue.json`, `mission_rules.json` and `mission_areas.json` have not changed since the container last started, and nobody has edited `named_animals.json` (the server writes it) since;
- the start passes are over: the last `start passes:` line logged since that start says `missions checked` or `skipped` (`docker compose logs --since "$(docker inspect -f '{{.State.StartedAt}}' $(docker compose ps -q server))" server | grep 'start passes:'`);
- one command runs at a time.

Order: dry run, read it, [backup](#backups), then `--apply`. While the command holds the database's write lock, other writes wait, never longer than the command runs; a request that waits about 30 s fails. A hold over 500 ms prints `write lock held N ms`: if N is over 5000, run the remaining commands with the server stopped.

After `ethics`, the site-wide hunting statistics of past days keep the old gm$ and top-rated trophy counts until the next restart.

**After an event:** `admin event-prizes` and `admin competition-prizes` (dry run, then `--apply` as above). Each refuses before its end; unlock an account locked for a dispute first, or it gets nothing.

**One kill's score** (a player's report): `docker compose exec -T server dotnet server.dll admin rescore --account <id> --kill <kill id>`; take a backup; the same with `--apply`. gm$ already paid stay.

**Evidence of deleted held or banned accounts** (the only copy): `admin evidence list`, `admin evidence delete <file>`.

**Card copies:** after `the card copies of account N were not removed`, run `admin card-copies --account <id>`.

#### Long commands

Run them in `tmux` with `docker compose exec` **without** `-T`, so that Ctrl-C reaches them. A dropped session can leave the process running: check with `docker top web-server-1` before a second run. To stop one (change the name in the `grep`):

```
docker compose exec -T server sh -c 'for p in /proc/[0-9]*; do tr "\0" " " < "$p/cmdline" 2>/dev/null | grep -q "admin [p]hotos-move" && kill "${p#/proc/}" && echo "stopped ${p#/proc/}"; done'
```

`docker compose restart server` ends it too but drops every player. A copy that the one-time ownership-limit pass removed by mistake is put back by hand from its row in `own_limit_removals`: no command does it, and nothing was refunded.

## Cloudflare

### DNS and the zone

- A proxied `A` record `<domain>` to the VPS. **No `AAAA` record for the origin**, and Docker must not publish ports 80 and 443 over IPv6: the players' addresses would arrive as Docker's own and be lost.
- `www`: a proxied `AAAA 100::` record and a Redirect Rule from `www.<domain>` to `https://<domain>`, keeping path and query string, 301.
- `play.<domain>`: [The game's direct host](#the-games-direct-host). `nat.<domain>`: [Punch-through server](#punch-through-server).
- SSL/TLS **Full (strict)**, Always Use HTTPS on, minimum TLS 1.2, WebSockets on (the default).
- An **Origin Certificate** for `<domain>` **and `*.<domain>`**, saved as `~/web/certs/origin.pem` and `certs/origin.key` (`chmod 600`). Caddy serves it for `play.` even when it does not cover that name, and the deploy's check does not notice: Cloudflare then answers 526 to everyone.
- Caching → Tiered Cache → **Smart Tiered Cache Topology** on.
- **Network Error Logging** off (while on, the game's built-in browser sends its network errors to Cloudflare). **Pseudo IPv4** off (the default): "Overwrite headers" replaces IPv6 addresses by invented ones.
- Don't add HSTS or other security headers here or in the `Caddyfile`: the website sends them.
- Cloudflare keeps a file with a static extension (`.css`, `.js`, `.png`, `.jpg`, `.ico`, `.txt`) for 4 hours whatever shorter `max-age` or `no-cache` the server sends; only `no-store`, a `max-age` of 4 hours or more, or a path without such an extension is left as sent. So a changed file of the in-game page can be stale for up to 4 hours.
- After a ban for a picture, purge its URL in Cloudflare too.

### The network number header

The server keeps the network number of each hunt, which Cloudflare gives it through a rule. **Create it before the server is open to players:** without it a player can write any number into his own hunts.

1. The zone → **Rules** → **Overview** → **Create rule** → **Request Header Transform Rule** (free plan).
2. Name `Network number`; incoming requests: **All incoming requests** (it must overwrite a header a visitor sends himself).
3. **Set dynamic**: header `X-Client-ASN`, value `to_string(ip.src.asnum)`. Deploy.

It worked when a hunt started afterwards has a number under "networks of the hunts" in `docker compose exec server dotnet server.dll review diagnostics <account>` (`-`: the rule is missing).

### Cloudflare IP Access rules

The server mirrors its [IP bans](server.md#ip-bans) as Cloudflare Block rules. Once:

1. My Profile → API Tokens → Create Token → **Custom Token**: permission **Zone** → **Firewall Services** → **Edit** only, zone resources: this zone only. Copy the token (shown once) and the **Zone ID** of the zone's Overview page.
2. In `SERVER_DIR/settings.json` only (never in the repository, a workflow, an issue or `.env`): `"cloudflare_api_token"` and `"cloudflare_zone_id"`. **Both or neither**, or the server does not start.
3. `docker compose restart server`, then:

```
docker compose exec server dotnet server.dll admin ban-ip 203.0.113.9 test   # "pending, the running server mirrors it"
docker compose exec server dotnet server.dll admin ban-ip --list             # "mirrored at Cloudflare"
docker compose exec server dotnet server.dll admin unban-ip 203.0.113.9      # the rule goes again
```

The rule shows in Security → WAF → Tools → IP Access Rules. `not mirrored (no Cloudflare settings)`: the keys are missing. `failed (...)`: wrong token or zone (`docker compose logs server`); the ban still holds in the server, which retries every minute; after the repair `docker compose restart server`, then `admin ban-ip --sync`.

### Check that players' addresses arrive

On a new server, and after a change to Docker, the firewall, the DNS or Cloudflare's ranges:

1. `date -u`, note the time.
2. Signed in as one account, load a page of the website from two networks whose public addresses you know (home and a phone).
3. `docker compose exec server dotnet server.dll review diagnostics <account>` (times are UTC).

The "addresses of the account" must hold **both**, each with a `last` time after the noted one. If a `last` did not move, load a page again after 5 minutes. A missing address means Docker hands over its own (look for IPv6 on ports 80 and 443). A Cloudflare address in the list means Caddy does not know that range or the request had no usable `CF-Connecting-IP`: compare with [Cloudflare's IPv4](https://www.cloudflare.com/ips-v4) and [IPv6](https://www.cloudflare.com/ips-v6) ranges and repair it **before any address ban**. `admin ban-ip --list <address>` proves nothing here: it knows only the server's own copy of the ranges.

## Firewall

Port 22 must be open to everyone: the deploys sign in over SSH from GitHub-hosted runners, whose addresses change. So sign-in is by key only. **Before you turn passwords off**, keep your present session open and prove in a **second terminal** that your administrator user signs in with a key: `ssh -o PasswordAuthentication=no -o KbdInteractiveAuthentication=no <admin user>@<vps> true` must succeed. Then:

```
printf 'PasswordAuthentication no\nKbdInteractiveAuthentication no\n' | sudo tee /etc/ssh/sshd_config.d/00-keys-only.conf &&
sudo sshd -t && sudo systemctl reload-or-restart ssh &&
sudo sshd -T | grep -E '^(passwordauthentication|kbdinteractiveauthentication) '
```

Both lines must say `no` (`sshd` keeps the first value it reads, hence `00-`). Sign in once more from a new terminal before you close the first. Then the firewall:

```
sudo ufw default deny incoming && sudo ufw allow 22/tcp && sudo ufw enable
```

When port 22 is closed to the runners, the deploy fails at `Roll out` with only `exit code 1`.

**`ufw` does not protect ports 80 and 443**: Docker publishes past it. [`deploy/firewall.sh`](../deploy/firewall.sh) limits them to Cloudflare's ranges. A deploy does not copy it: copy it by hand, now and after every change of it, then install it (find the public interface with `ip -br addr`; a wrong name protects nothing and gives no error):

```
scp deploy/firewall.sh deploy@<vps>:               # from your PC
sudo install -m 755 /home/deploy/firewall.sh /usr/local/sbin/cloudflare-only
sudo cloudflare-only eth0
```

Rules are lost on reboot, so run it after Docker starts and weekly. `/etc/systemd/system/cloudflare-only.service`:

```
[Unit]
After=docker.service network-online.target
Wants=network-online.target
[Service]
Type=oneshot
ExecStart=/usr/local/sbin/cloudflare-only eth0
[Install]
WantedBy=multi-user.target
```

`/etc/systemd/system/cloudflare-only.timer`:

```
[Timer]
OnCalendar=weekly
Persistent=true
[Install]
WantedBy=timers.target
```

```
sudo systemctl daemon-reload && sudo systemctl enable --now cloudflare-only.service cloudflare-only.timer
```

**Test after setting it up and after every reboot** (from a computer that is not Cloudflare): `curl -m 5 --resolve <domain>:443:<vps> https://<domain>/` must time out, while `https://<domain>/` works in a browser. If the `curl` answers, the ports are open to everyone (after a reboot the script may have failed to fetch the ranges, and nothing retries until the weekly run): `sudo cloudflare-only eth0` and test again.

The script's line in `journalctl -u cloudflare-only` says how many ranges it allowed (15 IPv4 and 7 IPv6 on 2026-12-13; IPv6 only when Docker publishes over it). **Another number means Cloudflare changed its list:** change `trusted_proxies` in `deploy/Caddyfile` and the list in `server/Server/IpBans.cs` together, deploy, then [check the addresses](#check-that-players-addresses-arrive). Until then players on a new range are recorded, and could be banned, as Cloudflare.

## Admin listener

The commands that write or delete pictures run inside the running server over its admin API ([server.md](server.md#picture-commands-and-the-running-server)). Add to `listeners` in `SERVER_DIR/settings.json` (and in a staging server's own file), then `docker compose restart server`:

```
{ "address": "127.0.0.1", "port": 8081, "admin": true }
```

Run those commands with `docker compose exec -T server dotnet server.dll ...`; a `docker compose run` container cannot reach the listener. Without it they say `settings.json has no admin listener. Nothing was changed.` It is reachable only from inside the server's container; an address that is not loopback with `admin` true stops the start.

## The game's direct host

The launcher starts the game pointed at `play.<domain>`, served by the second site of the `Caddyfile` ([what the server does with it](server.md#the-game-without-the-player-kit)). Setting it up, in this order:

1. **DNS and certificate:** a proxied `A` record `play` to the VPS and a certificate that covers `play.<domain>`. `curl -sI https://play.<domain>/client` answers the server (404 until step 3), not 526.
2. **Check the value before any restart** (a wrong one stops the server for everyone):

```
cp ~/server/settings.json ~/server/settings.new.json
# add "game_direct_host": "play.<domain>" to settings.new.json, then:
docker compose exec -T server dotnet server.dll --settings /srv/settings.new.json check-hosts
```

It stops at once on a wrong value. It must exit 0: decide every source and name it lists, and give the harmless ones to `--allow <name>`.

3. **Restart with the new value** (cuts running hunts):

```
cp ~/server/settings.json ~/server/settings.old.json && mv ~/server/settings.new.json ~/server/settings.json && docker compose restart server
docker compose ps server && docker compose logs --tail 30 server
```

If it does not come up: `mv ~/server/settings.old.json ~/server/settings.json && docker compose restart server`. Then from any PC: `curl -s https://play.<domain>/client | grep -c play.<domain>` is more than 0, the same with `grep -c <game_web_host>` is 0, `curl -sI https://play.<domain>/` answers 302 to `https://<domain>/` with `X-Robots-Tag: noindex, nofollow`, and `curl -sI https://play.<domain>/client | grep -i cache-control` shows `no-cache, no-transform` (so that Cloudflare adds no script to the game's pages).

4. **Turn direct mode on:** `"game_direct": true` (no restart). The log says `game_direct: direct mode on, read from ...` and `/stats/game` names `direct_host`. `direct mode stays off until a restart`: step 3 is missing. Console lines of direct requests end with ` via play.<domain>` (`docker compose logs server | grep -c ' via '`).
5. **Crash-report rate limit:** Cloudflare → Security → WAF → Rate limiting rules, one rule (the free plan allows one): `(starts_with(http.request.uri.path, "/api/") and ends_with(http.request.uri.path, "/envelope/"))`, per IP, 30 requests per 10 seconds, Block 10 seconds. Raise it when players' games show up in Security → Events.

**Cut-offs:** `"game_direct": false` is an **emergency stop for everyone** whose launcher has no player kit: every new start fails with `Launch.NoDirect` (running games go on; older launchers with the kit use the kit). When only one launcher version is broken, raise the minimum instead: `"game_direct_min_launcher": "<fixed version>"` (versions below it cannot start). With direct mode off, set the minimum first, wait for its log line, then turn direct mode on. Check with `curl -s -A 'HunterResurgence-Launcher/<version>' https://<domain>/stats/game`: only the fixed version's answer has `direct_host`. Remove the key to let everyone in again.

**The decompression switch:** when the launcher's [decompression patch](launcher.md#game-bug-fixes) breaks the game, set `"game_compression": false` (no restart); it takes effect at a player's next start. The patch works when the game's network log shows the connect answered (`V1 <- 200`) with no failure to read its JSON after it.

## Trophy feed

Notable trophy shots posted to Discord ([server.md](server.md#trophy-feed)). Create a webhook "Trophy feed" in the trophies channel and put it in `settings.json` as `"trophy_feed": {"webhook": "<url>"}` (no restart); announce that players can opt out in the harvest card settings. **The URL is a secret** (never in a log, an issue or the repository). A 401, 403 or 404 from Discord stops the feed with one alert: make a new webhook and set it.

Alert `Trophy feed: posts to delete by hand`: the server cannot delete posts of an older webhook. **First delete them in Discord** (the server's log lists the channel and message ids), then clear their rows with the server stopped (`<webhook id>`: the number after `webhooks/` in the URL of the webhook in force):

```
docker compose stop server server-backup
docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; c = sqlite3.connect('/data/state.db'); print(c.execute('UPDATE trophy_posts SET state = ?, message_id = NULL WHERE state = ? AND webhook_id IS NOT ?', ('deleted', 'deleting', '<webhook id>')).rowcount); c.commit(); c.close()"
docker compose up -d
```

Setting the old webhook again lets the server delete the posts itself.

## Discord Linked Roles

Players link Discord once for a reward; the server then gives Discord roles with a second bot ([server.md](server.md#discord-linked-roles)). The settings are read at the start only: **`docker compose restart server`**, not `up -d`, after adding them.

The application (the project's Discord application), in the Developer Portal; `<site>` is `SITE_DOMAIN`:

1. OAuth2: add the redirect `https://<site>/discord/callback`; copy the client secret.
2. General Information: **Linked Roles Verification URL** `https://<site>/discord/link`.
3. `settings.json`: `discord_client_id` and `discord_client_secret`.

The role bot. Its token is the only one on the server; the project application's bot token never goes there.

1. A **second** application with a bot, **no privileged intents**, invited with `https://discord.com/oauth2/authorize?client_id=<its application id>&scope=bot&permissions=268435456`. For the [bug bounty](server.md#bug-bounty), on #bug-reports only: View Channel, Read Message History, Send Messages in Threads, Manage Threads. Give it the project's name and its own avatar: it posts the reward messages.
2. Server Settings → Roles: drag its role **above** "Verified hunter" and "Veteran" (else 403).
3. Those two are normal roles, not Linked Roles (a bot cannot assign Linked Roles; one set up that way is made again, with a new id).
4. `settings.json`: `discord_role_bot_token`, `discord_guild_id`, `discord_role_verified`, `discord_role_veteran`, optionally `discord_veteran_at` (default 20000). `docker compose restart server`.
5. Server Settings → Roles: create the role "Linked" with the project application under Links. It stays out of `settings.json`.

Check: `https://<site>/discord/link` without a session goes to the Steam sign-in; linked players have their roles within 10 minutes. The log says `discord link of account <id>: <why>`, `discord push of account <id>: <why>` or `discord roles of account <id>: <why>` for failures.

The players' tokens are sealed with the key file `state.db.jwtkey` next to the database, which the daily backup does not copy. Keep it with the volume: without it linked players must link again and the reward can be paid twice.

## Punch-through server

`natpt` (**UDP 10000**, straight on the host, built from [`server/natpt`](../server/natpt)) introduces multiplayer joiners to hosts ([server.md](server/multiplayer.md#multiplayer)).

- `ufw allow 10000/udp` only documents it: Docker publishes past `ufw`. Allow UDP 10000 in at the provider's firewall.
- Cloudflare carries no UDP: set `nat_host` in `settings.json` to a DNS-only record such as `nat.<domain>` (it shows the VPS's address). **The name must resolve**, or every game start hangs.
- `natpt_clients_file`: `/natpt/clients` lets the server find a host behind IPv6.
- Check: `docker compose logs natpt` shows `NatPunchthroughServer on UDP 10000`, and a hosted game starts without a wait of 30 s.
- A restart (`docker compose restart natpt`, at a quiet hour) empties its list; games register again in about 30 to 45 s, and hosts on IPv6 cannot be joined meanwhile.
- Its log shows every client's address and network id.

## Anti-cheat service

Optional and **off**: the server is complete without it ([anti-cheat.md](server/anti-cheat.md)). The service is not part of this repository; it runs as its own compose project that **publishes no port** and has no site in Caddy (a `ports:` entry would put it on the internet). Production does not run it (`docker compose logs server | grep seam:` shows `configured off`). Only [staging](#the-anti-cheat-service-network) runs it, and production's `server` must never join a network a staging server is on.

- **Do not set `attestation` to `observe` or `enforce` on a server with players** until the delete dialog and the "Your data" page say, in every language, what is sent and kept and how it is deleted.
- The first start in `enforce`, and a start that leaves it, rebuilds the boards before serving (about a minute on live data): plan it as downtime.
- **Rotating the shared secret:** service file: old and new; server file: new then old, restart; service: new only; server: remove the old line, restart. While the server's file is missing or too short, no edit of `settings.json` is applied.
- **Never replace `state.db.jwtkey` once the service has been on**, and back it up with the database. While the database names players by hashes made with it (solo-only limits, brought harvests and the decisions about them), the server refuses to start with another key, or none, also when the mode is `off` again. It drops nothing: put the right file back and start it again. When that is not possible: [The server refuses to start over its key file](#the-server-refuses-to-start-over-its-key-file).

### The server refuses to start over its key file

The log says `anti-cheat decisions are stored that … does not match`. **Don't go back to an older server:** one without this check deletes the stored decisions when it starts. Look for your own copy of `state.db.jwtkey` first (the backups don't hold it). Copy it into `~/server/`, then:

```sh
cd ~/web && docker compose stop server server-backup
chmod 644 ~/server/state.db.jwtkey
docker compose run --rm --no-deps --entrypoint sh server-backup -c 'cp /srv/state.db.jwtkey /data/ && chmod 600 /data/state.db.jwtkey'
rm ~/server/state.db.jwtkey
docker compose up -d
```

**The file is lost for good, no copy anywhere.** Lost with it: solo-only limits, the decisions kept for later brought harvests, the times of deleted accounts, and which player and hunt a brought harvest came from. Everything stored with an account stays, also what was decided before: a shadowed hunt stays shadowed and a left-out brought harvest stays left out, and neither the service nor `admin restore-brought` can change that any more. As with any lost key file, every player signs in again, the photos' addresses and the Discord links are lost, and a reward of a deleted account could be paid twice.

```sh
cd ~/web && docker compose stop server server-backup
docker run --rm --user 1654 -v web_serverdata:/data -v web_serverbackups:/backups python:3.12-alpine python -c "import os, sqlite3; k = '/data/state.db.jwtkey'; c = sqlite3.connect('/data/state.db'); c.execute('VACUUM INTO ?', ('/backups/state-before-key.db',)); c.executescript('BEGIN; DELETE FROM solo_players; DELETE FROM brought_decisions; DELETE FROM decision_deletions; UPDATE brought_harvests SET player = NULL, hunt = NULL; COMMIT'); c.close(); os.path.exists(k) and os.replace(k, k + '.wrong')"
docker compose up -d
```

It first copies the database to `/backups/state-before-key.db` (this needs the database's size in free space; when the file exists already, it stops there and changes nothing) and puts a wrong or empty key file aside as `state.db.jwtkey.wrong`; the server then makes a new one. Copy the new file off the host. Once the server runs well, delete both files, the copy holds players' data: `docker compose exec -T server-backup rm -f /backups/state-before-key.db /data/state.db.jwtkey.wrong`.

**The file in place is the right one and the server still refuses.** Only when you are sure, and with the file there before you run it: with a wrong file the stored decisions are deleted and the limits no longer apply. Keep a copy of the database first ([Backups](#backups)). Stored values of players who had an account, but have none under this file, count as those of deleted accounts from then on. The server replaces the value with the file's fingerprint at that start.

```sh
cd ~/web && docker compose stop server server-backup
docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; c = sqlite3.connect('/data/state.db'); c.execute('INSERT OR REPLACE INTO decision_key VALUES (1, \'accept\')'); c.commit(); c.close()"
docker compose up -d
```

**The server starts and logs `nothing tells whether … made them`.** This can happen once, at the first start with this check. If the key file was never replaced, do nothing. If it was, put the right one back as above, and before `docker compose up -d` run:

```sh
docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; c = sqlite3.connect('/data/state.db'); c.execute('DELETE FROM decision_key'); c.commit(); c.close()"
```

## Picture storage (R2)

Optional: the players' pictures in a private Cloudflare R2 bucket instead of the data volume ([server.md](server.md#where-the-pictures-are-stored)). The server still answers every picture request itself. These stay on the disk all the same: `restores/`, `refused/`, `reports/`, `evidence/`, the review queue `shots/`, `images_dir`, `avatar_uploads_dir`, `mirror_dir`, `install/` and the claims archive. **The bucket is then the only copy:** R2 keeps each object redundantly, but has no versions and this bucket has no lock rule, so a deletion by a bug or a leaked key is final. Two things limit it: the key works for one bucket from the VPS's address only, and the server deletes objects only for a player's deletion, an account's deletion, a restore that replaces pictures or a move to another user id.

### Set up the bucket

On a new server, before the first start.

1. **Bucket** (R2 object storage → Create bucket): `<bucket>` (lower-case letters, digits, `-`), jurisdiction **European Union** (never changeable later), no public access, no `r2.dev` address, no custom domain. Its endpoint is only `https://<cloudflare account id>.eu.r2.cloudflarestorage.com`.
2. **Token** (R2 overview → Account Details → API Tokens → Manage → **Create Account API token**; a user token stops when its owner leaves): **Object Read & Write** (never Admin) on this bucket only, **Client IP Address Filtering** to the VPS's address (`curl -4 -s https://cloudflare.com/cdn-cgi/trace`, line `ip=`; add the IPv6 one when the VPS uses it), **no end date**. Copy both keys at once: the secret is shown once.
3. **Block** in `~/server/settings.json` (copy the file first: `cp ~/server/settings.json ~/server/settings.json.bak-pre-r2`):

```
"photo_store": {
  "endpoint": "https://<cloudflare account id>.eu.r2.cloudflarestorage.com",
  "bucket": "<bucket>",
  "access_key_id": "<key id>",
  "secret_access_key": "<secret>"
}
```

4. **Check it before any restart** (a mistake in the block stops the start in a loop): `docker compose exec -T server dotnet server.dll admin photos-check` (with no server running: `docker compose run --rm --no-deps server admin photos-check`). It ends `photos-check: ok` and says `etag is the MD5: yes`. Then `docker compose restart server`; the start logs `photo store: R2 bucket <bucket> ...`.
5. **Cost alarm:** Manage Account → Billing → Billable Usage → Create budget alert, 5 USD. It is the only alarm: one mail per billing period, and it stops nothing. It covers both buckets.

Errors of the check: `403 AccessDenied`: the token is not for this bucket, lacks Object Read & Write, or the VPS's address is not in the filter. `404 NoSuchBucket`: wrong name, or an EU bucket at the address without `.eu.`. `403 SignatureDoesNotMatch`: the secret lost a character. `delete-many` failing: repair the token at once, or account deletions fail or leave pictures behind.

A server that already has pictures on the disk: after the switch run `admin photos-move --apply`, then `--verify`, and after a day `--delete-local --apply` ([picture admin commands](server.md#picture-admin-commands)).

### Pictures do not load

```
journalctl CONTAINER_NAME=web-server-1 --since -1d -g 'R2 |picture store:'
docker compose exec -T server dotnet server.dll admin photos-check
```

A failing bucket answers a server error, never "not found".

### Change the key

Make a new token (step 2), edit the block (copy the file first), `admin photos-check`, `docker compose restart server` (announce it), open a picture, and **only then** delete the old token. The keys live only in `~/server/settings.json` and your password manager; copies such as `settings.json.bak-pre-r2` hold them too.

### Rolling back the picture store

**The players are cut off while the server is stopped for the second pull.** Back to the disk, with the newer image (the only one that has `--pull`). **Everything the bucket holds must fit on the disk**: `admin photos-move --pull` prints `would pull: ... bytes`; the disk needs that much free **plus** 10 GiB (`upload_min_free_bytes`). If it does not fit, pull account by account (`--account <id>`) or enlarge the disk. **Do not remove the block before:** every picture that is not on the disk then answers 404.

```
docker compose exec -T server dotnet server.dll admin photos-move --pull --apply
docker compose stop server
docker compose run --rm --no-deps server admin photos-move --pull --apply
docker compose run --rm --no-deps server admin photos-move | tee ~/photos-rollback-dry.txt
# now remove the photo_store block from ~/server/settings.json
docker compose up -d && docker compose logs --tail 50 server
```

The log must show `photo store: disk /data/photos`. `--pull` never overwrites a local file, so a picture changed while on the bucket returns to its older disk version (the dry run's `superseded` count). Never put the block back into a live `settings.json` just to run a check: the next restart would switch to a stale bucket. While on the disk, nothing deletes from the bucket, so pictures and accounts deleted then stay there as personal data: **for good, end by emptying and deleting the bucket and its token**, only once the dry run shows `only in the bucket: 0 files` (or you have decided about each one). To go back to the bucket later, empty it first, or deleted pictures come back.

### When a deletion leaves pictures behind

`pictures of account <id> not deleted, delete refused`: the account stays; repair the bucket. The server tries a deletion the player ordered again by itself. You can do it only for an account with a restored backup or claim: `docker compose exec -T server dotnet server.dll admin revoke <account> --delete` (read what it lists), then with `--apply`, and `--force` when the account has played since.

`account <id> deleted but its pictures remain` (also a review alert): the account is gone and its pictures are personal data. **Remove them the same day**, before that account number can be used by a restore again. Find the id and **prove it is a deleted account** (a mistyped id destroys a live player's pictures, and there is no second copy):

```
journalctl CONTAINER_NAME=web-server-1 --since -7d -g 'but its pictures remain'
docker compose exec -T server dotnet server.dll admin photos-check
docker run --rm --user 1654 -e ID=<id> -v web_serverdata:/data python:3.12-alpine python -c "import os, sqlite3; print(sqlite3.connect('file:/data/state.db?mode=ro', uri=True).execute('SELECT count(*) FROM accounts WHERE id = ?', (int(os.environ['ID']),)).fetchone()[0])"
```

The query must print `0`; anything else means stop. Then delete the folders `photos/<id>/` and `photos/-<id>/` (share cards) in Cloudflare's dashboard (the key works only from the VPS); `docker compose exec -T server dotnet server.dll admin photos-move --account <id>` then counts nothing (it does not see `photos/-<id>/`: look in the dashboard). Only if `/data/photos` still exists on the VPS:

```
docker compose exec -T -e ID=<id> server sh -c 'case "$ID" in ""|*[!0-9]*) echo "bad id"; exit 1;; esac; rm -rf -- "/data/photos/$ID" "/data/photos/-$ID"'
```

### A second copy of the pictures

Not set up (decided for later). If wanted: a token with **Object Read only**, filtered to your PC, then `rclone config create r2 s3 provider Cloudflare access_key_id <key id> secret_access_key <secret> endpoint https://<cloudflare account id>.eu.r2.cloudflarestorage.com` once, and monthly `rclone sync r2:<bucket>/photos <folder> --max-delete 5000` (first with `--dry-run`). Use `sync`, not `copy`: a copy that keeps deleted pictures breaks the privacy page's promise. `--max-delete` stops a bucket emptied by mistake from emptying the copy.

### Cost of the bucket

Cloudflare, 2026-12: storage $0.015 per GB and month ($0.0185 from 2027-03-15 for an existing subscription, from 2027-01-01 for a new one), 10 GB free; writes and lists $4.50 per million (1 million free), reads $0.36 per million (10 million free), no traffic fee. A miss is billed like a hit. Check [Cloudflare's price page](https://developers.cloudflare.com/r2/pricing/); the dashboard's R2 overview shows storage and operations.

## Backups

The backup job copies the database (`state.db`) once a day, and after every deploy, into `/backups` as `state-<yyyymmdd>.db`, and keeps the newest 7. These are on the disk of the database they protect: set up [Backups in R2](#backups-in-r2), or copy them off the VPS now and then: check `df -h /` (the copy needs the same space again), `docker compose cp server-backup:/backups ./offsite`, `scp` the folder to your machine, then remove it on the VPS. It holds players' data, so it falls under [the old copies](#old-copies) rule.

See what there is: `docker compose exec -T server-backup ls -la /backups` and `df -h /`. A run by hand: `docker compose exec -T server-backup dotnet server.dll backup /backups --offsite`; `another run` errors mean the job is busy, wait for it. Never restore from a `*.db.part` file (a cut-off copy).

**Not in the backup:** `state.db.jwtkey`, the data files, `photos/`, `reports/`, `restores/`, `refused/`, `evidence/` (the only copy), the claims archive (the PC's copy counts) and the content folder ([Disaster recovery](#disaster-recovery-on-a-new-vps-from-r2)). Keep your own copy of the database in `~/` or `/backups`, never in `/data`.

A server with the claims archive has it as `/data/archive/archive.db`, with `"archive_db": "/data/archive/archive.db"` in `settings.json` ([archive claims](server.md#archive-claims)).

### The copy before a deploy

Before a deploy that changes the database or raises the [rollback level](#the-rollback-level) (the daily job would replace a copy in `/backups` with the migrated database within minutes):

```
docker compose exec -T server-backup dotnet server.dll backup /backups/pre-$(sed -n 's/^SERVER_TAG=//p' .env | tr -d '\r') 1
```

It prints `backup: /backups/pre-<sha>/state-<yyyymmdd>.db`; deploy after that. Take it **once**: a second run the same day replaces the first. Without that line a half copy may remain: run it again, or remove the folder, because a cut-off copy takes one of the three places.

<a id="pre-deploy-copies"></a>**Only the 3 newest `pre-*` and the 3 newest `post-*` folders are kept**; a rollback further back needs a daily copy. Every folder with that start counts, so give a copy you want to keep another name. They are never uploaded to the bucket. Free space sooner: `docker compose exec -T server-backup rm -r /backups/pre-<sha>` (services stopped: `docker compose run --rm --no-deps --entrypoint sh server-backup -c 'rm -r /backups/pre-<sha>'`). A `state-before-<ver>.db` made by hand stays until you remove it, once the deploy has run well for some days. Name every file by hand, never `/backups/*`.

### Old copies

**Every four weeks, remove the old hand-kept copies.** The privacy page says IP addresses and sign-in data are gone three months after their last use at most, and nothing removes these copies by age. Remove every `pre-*` and `post-*` folder, `state-before-*.db` (also in `~/`) and renamed or pulled copy **older than 45 days** (a pulled copy's age counts from the date in its name), then none keeps an address past about 87 days:

```
docker compose run --rm --no-deps --entrypoint sh server-backup -c 'ls -lR /backups'
ls -l ~/state-before-*.db
docker compose run --rm --no-deps --entrypoint sh server-backup -c 'rm -r /backups/pre-<sha>'
```

## Restore

Practise it with the drill; restore for real only after data loss. From the bucket, pull the file first ([Restore drill from a pulled copy](#restore-drill-from-a-pulled-copy), or [a new VPS](#disaster-recovery-on-a-new-vps-from-r2)).

### Restore drill

After the first deploy and then every few months: only a copy that was opened and read whole is a backup. It uses a scratch volume and touches nothing of the live server:

```
cd ~/web && set -a && . ./.env && set +a
docker volume create drill
docker run --rm --user 0 -v drill:/data -v web_serverbackups:/backups:ro -v "$SERVER_DIR:/srv:ro" --entrypoint sh $SERVER_IMAGE:$SERVER_TAG -c 'cp /backups/state-<yyyymmdd>.db /data/state.db && dotnet server.dll backup /tmp/check 1'
docker volume rm drill
```

It prints `backup: ...`. An error means that copy is bad: try the one before it and read the job's log at once. Always remove the volume: it holds all players' data. A pulled copy from the bucket is drilled the same way with its own path in the `cp`.

### Restore for real

**Data lost or corrupt. The players are cut off until step 3, and everything played since the copy is gone, as are later account deletions: accounts deleted since are back with all their data.** `server` and `server-backup` must be stopped (they open the database; `server-warm` only reads it).

1. **Stop, and keep the damaged database first** (a wrong copy or a repairable database would be lost otherwise). The folder holds the key file. Name it by date and time:

```
docker compose stop server server-backup && docker compose run --rm --no-deps --entrypoint sh server-backup -c 'mkdir /backups/post-damaged-<yyyymmdd-hhmm> && cp /data/state.db* /backups/post-damaged-<yyyymmdd-hhmm>/'
```

`File exists`: take another name. `No space left`: remove the new folder, free [older copies](#pre-deploy-copies) and try again. Then **choose the copy**: `docker compose run --rm --no-deps --entrypoint sh server-backup -c 'ls -laR /backups'`, the newest one from before the damage (today's may hold it already). For one in the bucket only, pull it with the commands of [step 3 of the recovery](#disaster-recovery-on-a-new-vps-from-r2). Test it with the [drill](#restore-drill) when there is time.

2. Put the copy in place. Each line runs only when the one before it worked; no server starts:

```
docker compose run --rm --no-deps --entrypoint sh server-backup -c 'cp /backups/state-<yyyymmdd>.db /data/state.db && rm -f /data/state.db-wal /data/state.db-shm /data/passes.stamp' &&
docker compose run --rm --no-deps server admin migrate &&
docker compose run --rm --no-deps server admin ban-ip --list &&
docker compose run --rm --no-deps server admin card-copies
```

`admin migrate` says `migrated to this server's schema`. An image from before that command needs none: leave the line out. `card-copies` draws the share cards again, because the picture bucket is not rolled back with the database. A copy from the bucket is restored the same way, with its name (`state-<yyyymmdd>-<HHmmss>.db`) in the `cp`; `the database is from a newer server`: the tags in `.env` are older than the copy. Write the commit of the last server tag deployed before the copy was made (`git rev-parse server-X.Y.Z^{commit}`) into the tags of `.env`, with the `sed` command of [Going back over a schema change](#going-back-over-a-schema-change), step 2 (**not with `rollout.sh`**: it starts the server before the checks below), then run all of step 2 again.

<a id="picture-numbers"></a>**Before the start:** the account and picture numbers went back with the database, the pictures (in the bucket or in `/data/photos`) did not. A new player would get the number, and the pictures, of an account made after the copy, and a new picture whose name is taken is refused. Raise both counters to those of the database you kept (`<folder>`: the `post-...` folder of step 1 or of the rollback):

```
docker run --rm --user 1654 -v web_serverdata:/data -v web_serverbackups:/backups:ro python:3.12-alpine python -c "import glob, shutil, sqlite3, tempfile; d = tempfile.mkdtemp(); [shutil.copy(f, d) for f in glob.glob('/backups/<folder>/state.db*')]; old = sqlite3.connect(d + '/state.db'); new = sqlite3.connect('/data/state.db'); [new.execute(f'UPDATE {t} SET last = max(last, ?)', old.execute(f'SELECT last FROM {t}').fetchone()) for t in ('id_counter', 'photo_counter')]; new.commit(); print(*[new.execute(f'SELECT last FROM {t}').fetchone()[0] for t in ('id_counter', 'photo_counter')])"
```

It prints the highest account number and picture number now in force. When the kept database cannot be read, or there is none (a new VPS), only the account counter can be raised: `docker compose run --rm --no-deps server admin photos-move` lists every account of the bucket, and `<highest id>` is the largest of them:

```
docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; c = sqlite3.connect('/data/state.db'); c.execute('UPDATE id_counter SET last = max(last, <highest id>)'); c.commit(); c.close()"
```

Nothing lists the highest picture number of the bucket, so then a new picture of an older account can still get the name of one made after the copy and be refused.

**Deleting the pictures of accounts made after the copy is final.** Do it only when you will never go back to the kept database (no [Forward again](#going-back-over-a-schema-change), no repair of the damaged one); they are personal data, so decide within days. Their ids are those that `admin photos-move` lists and this query does not; delete `photos/<id>/` and `photos/-<id>/` of each in Cloudflare's dashboard:

```
docker run --rm --user 1654 -v web_serverdata:/data python:3.12-alpine python -c "import sqlite3; print(*sorted(r[0] for r in sqlite3.connect('file:/data/state.db?mode=ro', uri=True).execute('SELECT id FROM accounts')))"
```

3. [Check the IP bans](#restore-ip-bans), then **start**: `docker compose up -d`. Sign in, open a profile and a picture. The backup job then writes today's `state-<today>.db` anew: if the copy restored was today's, that file is replaced.

### Restore IP bans

**Before any server starts on a restored copy.** Its first pass makes Cloudflare match the bans of the copy: it **deletes** the rules of bans made after it, and remakes the rules of bans lifted after it. Compare `admin ban-ip --list` (the block above) with the dashboard's IP Access Rules (note `server ban`). For a rule the list lacks: `docker compose run --rm --no-deps server admin ban-ip <range> <reason>`. For a ban lifted since: `... admin unban-ip <range>`. Then start. When the server must be up at once, first take `cloudflare_api_token` and `cloudflare_zone_id` out of `settings.json`, start, correct the bans with `docker compose exec server dotnet server.dll admin ...`, put both back and `docker compose restart server`.

This holds for every older database put under a server: a restore, a rollback to a pre-deploy copy, and a roll forward.

## Backups in R2

Optional but recommended: the daily copies also go to a second private bucket with its own token, so that losing the VPS does not take every backup with it, and a leaked picture key cannot touch them. The job never deletes in the bucket: a **lock** keeps every object for 7 days against any key, a **lifecycle** rule deletes it after 8. With it the volume keeps only the newest `keep_local` (2) daily copies.

### Switch on the upload

1. **Bucket:** `<backup bucket>` (not the picture bucket), jurisdiction **European Union**, no public access, no `r2.dev`, no custom domain.
2. **Settings** tab of the bucket: Bucket lock rules → Add rule, **no prefix**, 7 days; Object lifecycle rules → Add rule, no prefix, delete uploaded objects after **8 days**. The lifecycle must be longer than the lock; both count from the upload. Without the lifecycle the bucket grows for ever, without the lock a stolen key can erase the history. A bucket with a lock rule cannot be emptied until the rule is removed.
3. **A second token:** Object Read & Write on this bucket only, filtered to the VPS's address, no end date. It cannot change the lock rules. Keep both keys **off the VPS too** (password manager): without them a lost VPS cannot read the bucket.
4. **Block** (copy the file first: `cp ~/server/settings.json ~/server/settings.json.bak-pre-backup-r2`), then check from the job's container:

```
"backup_store": {
  "endpoint": "https://<cloudflare account id>.eu.r2.cloudflarestorage.com",
  "bucket": "<backup bucket>",
  "access_key_id": "<key id>",
  "secret_access_key": "<secret>",
  "keep_local": 2
}
```

```
docker compose exec -T server-backup dotnet server.dll admin backups-check
```

It prints `put: ok`, `head: ok`, `get: ok`, `list: ok`, `delete: refused (the bucket lock is active)` (wanted), then `backups-check: ok`. `delete accepted`: the lock is missing. **Run it after every edit of the block:** a wrong block stops the daily backup completely (no local copy either), the running server refuses the whole file within 5 s (alert `Settings file refused` to `review_webhook`) and would not start again. The saved file puts it right.

5. **First upload, at a quiet hour** (the first run sends every waiting copy, reading each twice, which can slow the live database): `docker compose restart server-backup`, then `docker compose logs -f --tail 50 server-backup`. It ends with the last `backup upload: ... md5 ok` (or `check-in backup-offsite ok: sent`); `backup prune:` lines come only when more than `keep_local` copies exist. `docker compose exec -T server-backup dotnet server.dll admin backups-list` shows the same sizes as `ls -la /backups`, and each copy has an `.offsite` note. Older copies stay 8 days from **now**.
6. **Restore drill** of a pulled copy (below), and `review_webhook` set in `settings.json`, or a failed upload reaches nobody.

### The daily backup run: log lines and alerts

A sound run logs `backup: /backups/state-<yyyymmdd>.db`, `backup upload: ... md5 ok`, `backup prune: removed ...` and, with error tracking, `check-in ... ok: sent`. A local copy is deleted only when the bucket is proven to hold it, and an unverified copy is never deleted. Watch for:

| Line or alert | Meaning, and what to do |
|---|---|
| `backup upload failed: <file>: <why>` (alert `Backup upload failed`) | The copy stays; see [A failed upload](#a-failed-upload) |
| `backup upload skipped: ... over the single-PUT limit` (`Backup too big for one upload`) | The copy (over about 5 GiB) is never pruned or sent: file an issue for the multipart upload, free space, and copy it off the VPS (`docker compose cp server-backup:/backups/state-<yyyymmdd>.db .`). `Backup near the upload limit` (4 GiB) is the time to do it |
| `backup failed` | Read the lines above: a settings error makes no copy at all until repaired |
| `backup alert not sent: <why>`, `check-in ... not sent: <why>` | The alert or the monitor did not get it |

Alerts report upload problems only. A failed local copy, a stopped container or a job that never runs posts nothing: only the [monitors](#monitoring) or `admin backups-list` (newest from today or yesterday) show it. Look weekly.

#### A failed upload

**Unverified copies pile up by one database size a day** on the disk of the live database, and the keep-7 rotation does not run with the block: check `ls -la /backups` and `df -h /` at every alert. Then `admin backups-check`, repair what it names (a rotated or deleted token, a changed address, a typo, no network) and run `docker compose exec -T server-backup dotnet server.dll backup /backups --offsite`. If it cannot be repaired in time, remove the block ([Rolling back the upload](#rolling-back-the-upload)).

### Restore drill from a pulled copy

```
docker compose exec -T server-backup sh -c 'mkdir -p /backups/drill'
docker compose exec -T server-backup dotnet server.dll admin backups-pull <yyyymmdd> --to /backups/drill
```

Then the [Restore drill](#restore-drill) with `cp /backups/drill/state-<yyyymmdd>-<HHmmss>.db`, and `docker compose exec -T server-backup rm -r /backups/drill` (a pulled copy is never deleted by itself and holds players' data). The pull needs the size of the backup plus 1 GiB free, never overwrites, and takes the newest of the day (`--key backups/<name>` picks another).

### Rolling back the upload

**First copy off the VPS what the bucket does not hold** (the copies without an `.offsite` note: `docker compose cp server-backup:/backups/state-<yyyymmdd>.db .`, then `scp` it away): the next run deletes local copies beyond the newest 7, unverified ones too. Pull what you want from the bucket while the block is in place: afterwards no command can read it. Mute the `backup-offsite` monitor. Then remove the block and `docker compose restart server-backup`: nothing is uploaded and 7 copies are kept. The bucket keeps its objects until they expire; then delete the token (to delete the bucket, remove its lock rule first).

### Rotate the backup key

New token (step 3), new keys in the block (copy the file first), `admin backups-check`, then delete the old token. Nothing is lost in that order.

### How long a backup copy stays

A copy holds what the database held, among it the hunts' IP addresses (cleared from the database after 14 days) and accounts deleted afterwards. A deletion does not reach a copy.

- **With the bucket, while uploads work:** a copy leaves the bucket 8 days after its upload (Cloudflare removes it within about a day after), so deleted data leaves within about 8 days and an address within about 22 days (14 + 8). In an outage add its length.
- **Without it** (7 local copies): a deleted account is gone after about 7 days, an address after about 21.
- An address a ban, a lock or a hold keeps stays in every new copy while kept, and up to seven copies after the lift.
- `pre-*`, `post-*` and hand-made or pulled copies go only by number or by hand ([old copies](#old-copies)).

**Before anything keeps copies longer** (lock or lifecycle days, `keep_local`, more hand-kept copies), read the privacy page again in all 19 languages: IP addresses and sign-in data must be gone three months after their last use.

### Cost of the backup bucket

Same rates as [the pictures' bucket](#cost-of-the-bucket). With about 8 days of copies: 15 to 30 GB, $0.1 to $0.4 a month.

### Disaster recovery on a new VPS from R2

A backup holds `state.db` and nothing else: up to a day of progress is lost, more when uploads had failed. If the anti-cheat service is or was on, the server may refuse to start without the `state.db.jwtkey` of that database ([what to do then](#the-server-refuses-to-start-over-its-key-file)). **Keep these off the VPS, now and after each change:** `~/server/settings.json` (the one thing the bucket cannot give back), `state.db.jwtkey` (`docker compose cp server:/data/state.db.jwtkey ./state.db.jwtkey`, into the password manager, then delete the file), both bucket keys, `~/server/data-files/`, `images/`, `mirror/`, `geoip.mmdb`, `avatar-uploads/`, `~/web/.env`, `compose.override.yml`, `sites/`, `missions-audit.sh` and its crontab line. Of `/data`: `spawn.json` and `named_animals.json` (the server writes them), `content/` (republish otherwise), `news/`, `mission-texts/`, `item-texts/`, `page-texts/`, `archive/archive.db`, `evidence/`, `restores/`. Without `state.db.jwtkey` every player signs in again, links Discord again, a reward can be paid twice and stored picture links no longer match; without `named_animals.json` a stored harvest can count for another animal.

**Start no service before step 7.** A server on an empty database deletes our Cloudflare rules, hands out account ids the restore reuses, and its backup job sends an empty copy to the bucket, which is then the newest.

1. Set up the VPS ([First start](#first-start) as far as the files and the firewall, `install/` and `settings.json` in `~/server/`): **no `docker compose up`**. Point the DNS records at it. Add its new address to the IP filter of **both** bucket tokens (or make new ones): until then every request answers `403 AccessDenied`.
2. Put the key and data files back, **before any server starts**. Copy them into `~/server/` (`spawn.json` and `named_animals.json` into `data-files/` too), then:

```
chmod 644 ~/server/state.db.jwtkey ~/server/data-files/*.json
docker compose run --rm --no-deps --entrypoint sh server-backup -c 'cp /srv/state.db.jwtkey /data/ && chmod 600 /data/state.db.jwtkey && cp /srv/data-files/*.json /data/'
rm ~/server/state.db.jwtkey
```

   Permission denied: the volume belongs to root; once, `docker run --rm --user 0 -v web_serverdata:/data alpine chown -R 1654:1654 /data`.

3. Fetch the newest copy (or the last one before a damage found late):

```
docker compose run --rm --no-deps --entrypoint dotnet server-backup server.dll admin backups-list
docker compose run --rm --no-deps --entrypoint dotnet server-backup server.dll admin backups-pull <yyyymmdd>
```

4. Test it when there is time ([restore drill](#restore-drill), with `/backups/state-<yyyymmdd>-<HHmmss>.db`).
5. Put it in place as in [Restore for real](#restore-for-real), step 2, with that file (nothing runs yet, so step 1 does not apply), and [the picture numbers](#picture-numbers) (no database is kept here).
6. [Check the IP bans](#restore-ip-bans).
7. `docker compose up -d`, then `docker compose ps` and `docker compose logs --tail 100 server` (a `WARNING not found in data_dir` names a data file still missing) and `server-backup`'s log (`backup upload:`).
8. Put back the other files. Check `curl -s https://<domain>/stats/game`, or on the VPS `curl -ks -w '%{http_code}\n' --resolve <domain>:443:127.0.0.1 https://<domain>/stats/game` (`-k`: Caddy's certificate is Cloudflare's origin one). **404 means `settings.json` (`offline_mode` not `false`) or `install/` is not yours**: the deploy's check does not catch this. Sign in, open a profile and a picture.
9. Set the GitHub secret `DEPLOY_HOST` to the new VPS before the next tag, install [the missions audit](#missions-audit) again, unpause the monitors, and delete the pulled copy (`docker compose exec -T server-backup rm /backups/state-<yyyymmdd>-<HHmmss>.db`).

**Without the server image** (it cannot be pulled), fetch the file from any machine with `curl` **8.3 or newer**; the object's ETag is its MD5. The token's IP filter must list that machine.

```
curl -f --aws-sigv4 "aws:amz:auto:s3" --user "<key id>:<secret>" "https://<cloudflare account id>.eu.r2.cloudflarestorage.com/<backup bucket>?list-type=2&prefix=backups/state-"
curl -f --aws-sigv4 "aws:amz:auto:s3" --user "<key id>:<secret>" -o <file> https://<cloudflare account id>.eu.r2.cloudflarestorage.com/<backup bucket>/<key>
curl -sI --aws-sigv4 "aws:amz:auto:s3" --user "<key id>:<secret>" https://<cloudflare account id>.eu.r2.cloudflarestorage.com/<backup bucket>/<key> | grep -i '^etag'
md5sum <file>
```

Then `docker run --rm --user 0 -v web_serverbackups:/backups -v <folder>:/in:ro --entrypoint sh alpine -c 'cp /in/<file> /backups/ && chown -R 1654:1654 /backups'` and go on from step 4 (steps 4 to 7 still need the server image). Clear the shell's history: it holds the secret.

## The database in memory

`server-warm` reads `state.db` once a minute so that the host keeps it in memory; give it no memory limit (`docker stats` shows about the database's size for it, which is right). Reading gigabytes on the VPS (a copy of `/data`, the first backup upload, a search through weeks of logs) pushes the database out of memory, writes then wait for the disk while holding the lock, and every heartbeat waits behind them. Do such work at a quiet hour, and watch `journalctl CONTAINER_NAME=web-server-1 --since -2h | grep 'write lock held'`: no line is wanted.


## Logs

Every service logs to the host journal, so a deploy keeps the logs; `docker compose logs <service>` shows the present container only. Read them as root or a member of `systemd-journal`, with `--since` (a search through weeks of logs slows the live server):

```
journalctl CONTAINER_NAME=web-server-1 --since -2h               # also web-web-1, web-caddy-1, web-server-backup-1
journalctl CONTAINER_NAME=web-server-1 -g 'upload of account'    # how players' uploads ended
journalctl CONTAINER_NAME=web-web-1 | grep 'reported a failed render'
```

The lines hold client addresses and handles: the journal is capped at **30 days and 5 GB** (the drop-in of [VPS prerequisites](#vps-prerequisites)), which holds about two weeks. Never raise the 30 days: the privacy page promises them to players. Check with `journalctl --disk-usage` and `journalctl | head -1`; more than that means the drop-in is missing. Nothing printed at all: your user is not in `systemd-journal`. Caddy writes no access log, the website logs warnings and errors only.

## Error tracking

Optional: the website and the server report errors, and the server its review alerts, to a Sentry project (sentry.io, or an own GlitchTip) ([what is sent](server.md#error-tracking)). The "Your data" page tells the players who receives it and for how long, so set the projects up as it says **before** a DSN goes in:

1. Two projects (platform ASP.NET Core), one for the website, one for the server, in sentry.io's **EU** region or on your own server. Copy each DSN (Settings → Projects → the project → Client Keys). A DSN is a secret: never in the repository, a workflow or an issue.
2. Each project → Settings → Security & Privacy: **Prevent Storing of IP Addresses** on, Data Scrubber and Use Default Scrubbers on.
3. Events kept **at most 90 days** (sentry.io: check the plan under Settings → Subscription; self-hosted: `SENTRY_EVENT_RETENTION_DAYS`, GlitchTip `GLITCHTIP_EVENT_RETENTION_DAYS`). A longer time means changing the players' text in 19 languages first.
4. Website: `SENTRY_DSN=<website DSN>` (optionally `SENTRY_ENVIRONMENT=<name>`) in `~/web/.env`, `docker compose up -d web`. Server: `"sentry_dsn": "<server DSN>"` (optionally `"sentry_environment"`) in `settings.json`, `docker compose restart server`. A DSN that is not an `https` one of the right form stops the start.
5. Check: the next failure or review alert shows as an issue, with no IP address, browser type, header or handle in it. If one has any, turn the reports off and file an issue.

To turn it off (at once when an event holds personal data), empty the line or remove the key and recreate or restart the container, then pause the monitors, which get nothing any more.

## Monitoring

The daily jobs can stop without a word, so each reports to the server's error tracking project (a "check-in" of Sentry's cron monitors). **Create these four monitors by hand, with alerts, before the deploy that reports to them** (a check-in for an unknown monitor is dropped). Without `sentry_dsn` nothing is sent.

| Monitor | Schedule | Grace | `error` or missed means |
|---|---|---|---|
| `backup` | interval, every day | 180 min | no copy was made (or the rotation failed) |
| `backup-offsite` (with `backup_store`) | interval, every day | 180 min | an upload failed or was too big |
| `missions-stuck` | `0 6 * * *`, host time | 60 min | [the report](#missions-audit) failed or took over 50 minutes |
| `disk` | `0 6 * * *`, host time | 60 min | `/` is more than 85 % full |

- Test one by hand: `docker compose exec -T server-backup dotnet server.dll check-in disk ok`. `missed` or `error`: `date`, `docker compose ps -a`, the log of `server-backup` or `~/web/missions-audit.log`, repair, and run the job by hand.
- A missed one also means: a stopped container, a dead cron or host, an unreadable `settings.json`, or an image without check-ins. A backup refused because another run holds the folder's lock may show as missed.
- **Disk `error`:** `df -h /`, `journalctl --disk-usage`, `docker compose exec -T server-backup ls -la /backups`; free [pre-deploy copies](#pre-deploy-copies) first, by name. A full disk endangers the live database.
- **Do not deploy between 06:00 and 07:00** (it ends a running report; after one that did, run `sh ~/web/missions-audit.sh`).
- Pause the monitors for a planned stop, and mute them before [a rollback](#rollback) to an image without check-ins. Sentry mutes a monitor broken for 28 days: unmute it after the fix.

## Missions audit

Once a day a cron line of `deploy` writes the `admin missions-stuck` report (objectives that players try and nobody completes) to `~/web/reports/missions-stuck-<UTC date>.txt`, kept 30 days. **A player says a mission does not complete:** `grep -n '<mission id>' ~/web/reports/missions-stuck-<date>.txt` shows which condition refused the attempts and the values it saw; `diff` two days to see what is new. No file for today: look in `~/web/missions-audit.log`. `admin missions-audit` ([server.md](server.md#missions)) is run by hand.

The script is [`deploy/missions-audit.sh`](../deploy/missions-audit.sh). A deploy does not copy it: copy it by hand, now and after every change of it (`scp deploy/missions-audit.sh deploy@<vps>:web/`, from your PC). Then, once, add the crontab line below (`crontab -e` as `deploy`) and run it by hand. It takes about half an hour (more with time, #2425); it also feeds the monitors `disk` and `missions-stuck`.

```
0 6 * * * sh ~/web/missions-audit.sh >> ~/web/missions-audit.log 2>&1
```


## Staging

A private copy of the stack on the production VPS, to try a commit on a scrubbed copy of the live data before a `server-X.Y.Z` tag: it covers Cloudflare, Caddy, the direct host, multiplayer, a real launcher and a data migration, which CI does not. Nobody but the operator can reach it, and **stage only commits you trust**: their code runs on the players' data. It runs as compose project `staging` in `~/staging/` (volume `staging_serverdata`, network `staging-edge` `172.30.20.0/24`, hosts `staging.<domain>` and `play-staging.<domain>`); nothing of production changes except that Caddy joins that network. No backups, no `natpt` of its own, no error tracking ([what the server refuses](server.md#staging)).

**What the copy holds:** `state.db` of production's newest backup, with these emptied: website sessions, launcher tokens, device keys, stored and banned addresses, crash reports, read counts, private messages with their reports and blocks, the anti-cheat decision tables (with the key file's fingerprint) and what they leave out of the boards, the chat conversations kept with restored profiles; the Discord tokens and the address, network, country and anti-cheat mark of hunts are cleared. **Accounts, handles, Steam and Discord ids, inventories, wallets, hunts and moderation records stay**: it is real player data. It lives at most 7 days after the date of its backup (less one hour), and the hourly wipe removes it then; staging's log lines (accounts and handles) stay up to the journal's 30 days. No pictures are copied (profile pages show none).

### Use it

1. Take the commit: a pull request's head (`gh pr view <n> --json headRefOid -q .headRefOid`) or `main` before a release. It needs a successful `ci` run of exactly that sha.
2. For a change that migrates data: merge it, [reset](#reset-the-data), stage `main`'s sha, then tag. (A squash merge makes a new commit, and an older commit cannot run on a copy a newer one migrated.)
3. Actions → deploy-staging → Run workflow on `main` with `sha`, or `gh workflow run deploy-staging.yml --ref main -f sha=<sha>`.
4. [Verify](#verify-a-run).

### Set it up

Once, on a VPS that runs production, after its first daily backup, with `install/`, `mirror/`, `images/`, `avatar-uploads/` and `geoip.mmdb` in `SERVER_DIR` (an empty folder and an empty file will do for the last two) and the `*.<domain>` certificate in `certs/`. No new GitHub secret.

1. **Cloudflare, the rule first** (the hosts must never be open): Security → WAF → Custom rules: `(http.host in {"staging.<domain>" "play-staging.<domain>"} and not ip.src in {<operator address>})`, Block. IPv6: list the `/64`. Never add the VPS's address.
2. **DNS:** proxied `A` records `staging` and `play-staging` to the VPS, no `AAAA`.
3. **Network,** before step 4 (Caddy cannot start while its override names a missing one). The subnet must be free:

```
docker network ls -q | xargs docker network inspect -f '{{.Name}} {{range .IPAM.Config}}{{.Subnet}} {{end}}'
docker network create --subnet 172.30.20.0/24 staging-edge
```

   Another subnet is a change to `main` (compose file, Caddy site example, `ci`), not a local edit.

4. **Caddy joins it,** in `~/web/compose.override.yml`:

```
services:
  caddy:
    networks:
      staging-edge: { ipv4_address: 172.30.20.2 }
networks:
  staging-edge:
    external: true
    name: staging-edge
```

   Then `cd ~/web && docker compose up -d --no-deps caddy` (production is unanswered for a second or two; `--no-deps` keeps the server running).

5. **`~/staging/`,** from a checkout of `main`:

```
ssh deploy@<vps> "mkdir -p ~/staging/config"
scp deploy/compose.staging.yml deploy@<vps>:staging/compose.yml
scp deploy/staging-reset.sh deploy/staging-wipe.sh deploy@<vps>:staging/
```

   and `~/staging/.env`, with `SERVER_DIR=<absolute path of production's server folder>` and `SITE_DOMAIN=<domain>`. The image lines are written by every roll-out, which also copies `compose.yml`, **not the two scripts: copy them again after every change to them** (an old reset leaves newer tables unscrubbed).

6. **`~/staging/config/settings.json`** from production's, kept private until the keys are out: `(umask 077; cp ~/server/settings.json ~/staging/config/settings.json)`, edit, then `chmod 644` it (the server's user reads it). The server refuses a staging file that holds a key reaching the real world.
   - Remove every refused key (Cloudflare, Discord, GitHub, Sentry, Steam, `trophy_feed`; the server names it) and the `bug_bounty`, `photo_store`, `backup_store` blocks, `min_launcher` and `game_direct_min_launcher`.
   - `"staging": true`, `"offline_mode": false`, `web_host` `staging.<domain>`, `game_direct_host` `play-staging.<domain>`, `"game_direct": true` (without it every start of the staging launcher fails with `Launch.NoDirect`).
   - `trusted_proxies` `["172.30.20.2", "172.30.20.3"]`, `website_peers` `["172.30.20.3"]`, `natpt_clients_file` `/natpt/clients`.
   - **Absolute paths** as the container sees them: `install_dir` `/srv/install`, `mirror_dir` `/srv/mirror`, `images_dir` `/srv/images`, `avatar_uploads_dir` `/srv/avatar-uploads`, `geoip_file` `/srv/geoip.mmdb`, `data_dir` `/data`, `archive_db` `/data/archive/archive.db`, and any other path.

7. **Caddy site:** on your PC `cp deploy/sites/staging.caddy.example deploy/sites/staging.caddy`, put your addresses in `staging_gate` (the same as in the WAF rule; the file holds them, **never commit it**), then `scp deploy/sites/staging.caddy deploy@<vps>:web/sites/staging.caddy` and on the VPS:

```
cd ~/web && docker compose exec caddy caddy validate --config /etc/caddy/Caddyfile && docker compose exec caddy caddy reload --config /etc/caddy/Caddyfile
```

   If validation fails, remove the file: every production deploy loads it.

8. **The wipe,** in `crontab -e` of `deploy`:

```
@reboot timeout 600 sh -c 'until docker info >/dev/null 2>&1; do sleep 5; done' && sh ~/staging/staging-wipe.sh
0 * * * * sh ~/staging/staging-wipe.sh
```

9. `sh ~/staging/staging-reset.sh`, then [stage a commit](#use-it).
10. **Before the first game start:** `cd ~/staging && docker compose exec -T staging-server dotnet server.dll check-hosts` must exit 0 (decide each name and use `--allow` as on [the direct host](#the-games-direct-host)).
11. **Check from an allowed PC,** also after every change of the site file, the WAF rule or the override: `curl -s https://staging.<domain>/stats/game` names `"direct_host":"play-staging.<domain>"`; `curl -s https://play-staging.<domain>/client | grep -c play-staging.<domain>` is above 0; sign in with an account of the copy, open its wallet, and `docker compose exec -T staging-server dotnet server.dll review diagnostics <account>` shows your address (as in [the address check](#check-that-players-addresses-arrive)); from a phone on mobile data both hosts answer 403. Then build a staging launcher ([launcher.md](launcher.md#the-staging-profile)) and hunt. When your own address changes: change it in the WAF rule and in `staging.caddy`, copy it, validate and reload (step 7).

### Reset the data

`sh ~/staging/staging-reset.sh` on the VPS as `deploy`: after the setup, after every wipe, and before staging a commit that migrates data. It takes `~/staging/.lock`, stops staging, copies and scrubs the newest backup and the data files (`archive/archive.db` only from that fixed place; not `content/`, so [republish](#the-content-packages) to staging after a reset) and writes the expiry stamp. Both services stay stopped; the next roll-out starts them. It needs free disk: twice the database for its scratch copy and twice the database plus data files in the volume, leaving `upload_min_free_bytes` (10 GiB).

It refuses a backup more than one day old: `cd ~/web && docker compose exec -T server-backup dotnet server.dll backup /backups 7 --offsite`, then run it again (**never without `--offsite` on a server with `backup_store`**: the keep-7 rotation would delete unverified copies). **Any failure empties the staging volume**, even when the message says `nothing was reset`. `sh ~/staging/staging-reset.sh --selftest` (and `staging-wipe.sh --selftest`) checks the script without Docker.

### Verify a run

`cat ~/staging/deployed-sha`, `cd ~/staging && docker compose ps` (both healthy), `docker compose logs --tail 100 staging-server` (start and migration without error), `docker compose exec -T staging-server cat /data/expires-at`, then step 11. (`git ls-remote origin refs/heads/staging` shows the recorded sha.) The roll-out has no rollback: fix the cause and run it again. Its job log names no host or service output; the logs stay on the VPS.

### Wipe

The cron entries do it: past the stamp, or with data and no valid stamp, both services stop and the volume is emptied. A failure is only mailed by cron (the server may have no mail program), so run `sh ~/staging/staging-wipe.sh` by hand now and then: it prints nothing when all is well. See what is left: `docker run --rm --user 1654 -v staging_serverdata:/data:ro python:3.12-alpine sh -c 'ls -A /data; cat /data/expires-at'`. To wipe now:

```
docker run --rm --user 1654 -v staging_serverdata:/data python:3.12-alpine sh -c 'echo 2000-01-01T00:00:00Z > /data/expires-at'
sh ~/staging/staging-wipe.sh
```

### When the workflow refuses

The job log names the reason. Up to the `DEPLOY_HOST` row nothing is built; after it, the VPS changes only after the images are pulled.

| Message | Fix |
|---|---|
| jobs skipped, `this workflow runs from refs/heads/main only` | Run it on `main`; the commit goes in `sha` |
| `sha is not 40 lowercase hex digits` | `git rev-parse <ref>` |
| `does not contain the staging guard` | Merge `main` into the branch, wait for `ci`, stage the new head |
| `no successful ci run of <sha>` | Wait for or run `ci` for that exact sha |
| `DEPLOY_HOST, DEPLOY_USER or DEPLOY_KEY is not set` | The secrets of the environment `deploy` |
| `~/staging/.env is missing`, `SITE_DOMAIN is missing or malformed` (no `~/staging` at all shows a `flock` error instead) | Step 5 |
| `JOIN_ANTICHEAT=1 ... no Docker network anticheat` | [Create the network](#the-anti-cheat-service-network), or remove the line |
| `no staging_serverdata volume`, `expires-at ... missing, invalid or past` | [Reset](#reset-the-data) |
| `the compose file of main does not validate with the new .env` | `SERVER_DIR` is missing or malformed in `~/staging/.env` |
| `cannot pull the images of <sha>` | The VPS cannot reach GHCR, the package is not public, or the old images were deleted (the retention job removes them after a week: start a new run) |
| `docker compose up` fails or is not healthy in 360 s | The new files are in place. `docker compose ps && docker compose logs --tail 100 staging-server`: a mounted path of `SERVER_DIR` is missing, or the start was refused (a key, the stamp, a path that is not absolute). `<service> does not run this build's image`: run it again |
| `probe of <service> <path> failed` | Read the logs on the VPS. For `/stats/game`, `unexpected content`: `game_direct` or `game_direct_host` of the staging settings |
| `.lock is still held after 10 minutes` | A reset or a wipe runs: wait and run again |
| warning `the staging branch was not moved` | Fine: the sha is in `~/staging/deployed-sha` |

Third of three queued runs: it cancels the waiting one.

### Clean up images

Every roll-out pulls two images and removes none; a production deploy prunes some. To remove the rest, list what runs and what is there:

```
cd ~/staging && docker inspect -f '{{.Image}}' $(docker compose ps -q)
docker image ls --no-trunc --digests --format '{{.ID}} {{.Repository}} {{.Tag}} {{.Digest}} {{.CreatedSince}}' | grep -E -- '-(web|server) '
```

Remove only an image that no staging container uses and whose every line shows the tag `<none>` (check `cd ~/web`'s running images and `.env` tags too): `docker image rm ghcr.io/<owner>/<repo>-web@sha256:<digest>`, never `-f`. **Never `docker image prune -a` or `docker system prune`** on this host: they delete production's rollback images.

### Tear staging down

In this order: the data first, while the scripts are there; the network last.

1. Wipe it now ([Wipe](#wipe)).
2. `docker ps -aq --filter label=com.docker.compose.project=staging | xargs -r docker rm -f` and `docker volume rm staging_serverdata staging_dataprotection`.
3. `docker volume ls -q --filter name=staging_` must print nothing.
4. Remove the two cron lines.
5. `rm ~/web/sites/staging.caddy && cd ~/web && docker compose exec caddy caddy reload --config /etc/caddy/Caddyfile`.
6. Remove the `staging-edge` keys from `~/web/compose.override.yml`, then `docker compose up -d --no-deps caddy`.
7. `docker network rm staging-edge` (and `docker network rm anticheat` if made), stop the anti-cheat project, `rm -r ~/staging`.
8. Cloudflare: delete the two DNS records, **then** the WAF rule. If wanted: `git push origin --delete staging` and the `staging` tags of the packages.

### The anti-cheat service network

Optional. A service in its own compose project joins the external network `anticheat` as `anticheat-service`, with no `ports:`; `staging-server` joins it when `~/staging/.env` has `JOIN_ANTICHEAT=1`. Never production's `server`.

```
docker network create --internal anticheat
cd ~/staging/config && (umask 077; openssl rand -base64 32 > anticheat.secret)
docker run --rm -v "$PWD":/s alpine sh -c 'chown 1654 /s/anticheat.secret && chmod 400 /s/anticheat.secret'
```

The service gets its own copy of the secret. Then add `JOIN_ANTICHEAT=1`, add to the staging `settings.json` `"attestation": "observe"`, `"attestation_service": "http://anticheat-service:8080"`, `"attestation_service_secret_file": "/srv/config/anticheat.secret"`, and [stage a commit](#use-it) (after a settings change alone: `docker compose restart staging-server`). Check: `docker compose logs staging-server | grep seam:` shows `effective observe, address set, client yes`. Off: remove the line and the keys and stage again **before** removing the network. With it on, a manual `docker compose up` needs `-f compose.yml -f compose.anticheat.yml`.

## Local test

Needs Docker with Compose and the ports 80, 443 (TCP) and 10000 (UDP) free. `SERVER_DIR` (environment or `deploy/.env`, with `SITE_DOMAIN=localhost`) names a folder with a `settings.json` as in [First start](#first-start), with `trusted_proxies` `172.30.10.2` and `172.30.10.3`. **Never a copy of production's** (the dev compose sets no staging guard): add `"staging": true` and `"offline_mode": false` so that keys reaching the real world are refused.

```
docker network create edge
docker compose -f deploy/compose.yml -f deploy/compose.dev.yml up --build -d --wait
curl -ksf https://localhost/feed | grep "Work in progress"
curl -ks -X POST "https://localhost/_blazor/negotiate?negotiateVersion=1"    # WebSockets among the transports
curl -sS https://localhost/ -o /dev/null                                     # fails: certificate not trusted
docker compose -f deploy/compose.yml -f deploy/compose.dev.yml down
```

In the browser's network tab a WebSocket to `/_blazor` (101) stays open while you move between pages. **Do not make your browser trust Caddy's local CA:** the site's HSTS header would force `localhost` to https for a year.


## Dependency updates and repository settings

- **Dependabot SDK or NuGet pull request red with `NU1004`:** wait for the job `dependabot-locks` to push `build: regenerate lock files`; for an SDK update check that `global.json`, the `dotnet/sdk` tag of both Dockerfiles and the `dotnet/aspnet` tag belong together. Then approve the held run (`gh run list --commit <sha> --workflow ci.yml`, `gh api -X POST repos/{owner}/{repo}/actions/runs/<id>/approve`) and merge with `gh pr merge <n> --squash --delete-branch` once green. Locks still wrong: run the workflow `dependabot-locks` on the branch, or `dotnet restore hunter-resurgence.slnx --force-evaluate` with exactly `global.json`'s SDK. A new version is out: comment `@dependabot recreate`.
- **Changing the SDK or a package yourself:** set the SDK in `global.json` and both Dockerfiles, run that `dotnet restore ... --force-evaluate` and commit every changed `packages.lock.json` in the same pull request.

## Discord threads at release

A workflow answers on Discord when a fix or idea reached players, after a successful `release` (launcher side) and a successful `deploy` (server side). Closing an issue changes nothing on Discord.

**Your step:** put the Discord link of the post or message in the body of the pull request, or of the issue it closes. Only bodies opened by a maintainer count (the list `MAINTAINERS` in `.github/scripts/discord-release-threads.mjs`); comments are not read. A pull request that only says "part of" an issue does not close it: write the link into the pull request's own body.

### Prepared replies

Without one, a post in `bug-reports` or `ideas` gets a fixed sentence and every other link gets nothing. To say something else, or to answer a message in another channel or a post that is already `Resolved` or `Done`, write under the first line of the issue or pull request (only a text you have approved; drafts stay out):

```
Discord reply: https://discord.com/channels/<server>/<post>
> The text the player will read.
>
> A second paragraph.

Discord reply (stays open): https://discord.com/channels/<server>/<channel>/<message>
> Can you try again and tell us?
```

- The text starts on the line right under `Discord reply:`, every line with `>`; an empty line inside it is a lone `>`; an empty line ends it. Blank space at the start and end of the text is dropped.
- One block per link, at most 2000 characters. For a message outside a forum, copy the message's own link; a link to a thread there is refused.
- One text per link: different ones (in an issue and its pull request, or in two issues for one post) are not posted and the run fails. Take one block out or make them the same, then run the workflow again.
- `(stays open)`: the player still has to confirm, so the post keeps its tags and is not archived by the bot, also when Discord had archived it before. A locked post stays locked.
- A block written wrongly: nothing from that issue or pull request is posted and the run fails.
- The bot replies to the message and notifies its author only, whatever the text mentions. For a post link that is the post's first message; if it was deleted, the text is posted in the post and nobody is notified. An author who left the server is not notified either.
- A post with a prepared reply gets no fixed sentence. A post already `Resolved` or `Done` keeps its tag. An archived or locked post is left archived or locked, except an archived one that gets a `(stays open)` reply.

### What is posted when

The files the pull request changes decide. Server: `server/`, `src/Web/`, `src/Shared/`, `deploy/`. Launcher: `src/Launcher/`, `native/`, `tools/backup/`. Shared pages, both: `src/Ui/`, `src/Services/`, `src/Restore/`. Anything else: nothing. A line `Ships with: launcher` in the pull request's body counts it as launcher only (for shared pages the website does not show).

| Changed | After the deploy | After the release |
|---|---|---|
| server or website only | "✅ Fixed, it's live now. Nothing to install." | nothing |
| launcher only | nothing | "✅ Fixed in the launcher (vX.Y.Z). It updates itself the next time you open it." |
| launcher and server | "✅ Fixed. It comes with the next launcher version." | "✅ Fixed in the launcher (vX.Y.Z). …" |
| shared pages | "✅ Fixed. It's on the website now, and in the launcher with its next version." | "✅ Fixed in the launcher (vX.Y.Z). …" |

`ideas` says "Done" for "Fixed". If the launcher part is already released at the deploy, the first sentence is posted. A sentence a post already holds is not posted again before the next launcher release. A prepared reply is posted once, when every side is out; only then is the post tagged and archived. `Won't fix` and `Not planned` are set by hand. A prerelease posts nothing.

### Before a release

On your PC, in an up-to-date checkout, with `gh` signed in (it only reads GitHub and needs no Discord token):

```
node .github/scripts/discord-release-threads.mjs check launcher     # or: check server, check v0.83.0..v0.84.0
```

For every change not out yet it lists the links without a prepared reply, the replies in full, malformed blocks, pull requests that close no issue, open issues and issues whose first line would miss the [bug bounty](server.md#bug-bounty). Its output holds Discord links: do not paste it in public. With `DISCORD_GUILD_ID` set it also flags links to another server.

### After the run

The log ends with a summary: one line per link or post (answered, resolved, left open, skipped and why, failed), by issue or pull request. A deleted post or message is a warning. So is a prepared reply that was never posted and no longer counts as waiting (send it by hand if it is still due), and a link or reply block in a body whose author is not in `MAINTAINERS`. The run fails when a player could not be answered (a permission, a rate limit, a Discord or GitHub error, a malformed block); the others are still answered.

To run it again or catch up: Actions → discord-release-threads → Run workflow with the `vX.Y.Z` or `server-X.Y.Z` tag, optionally `from`. It posts nothing that its earlier messages there already say. A text you changed after it was posted is not sent again: the run says so, and you correct the message by hand. A new text for a later change is posted. With one run working and one waiting, a third cancels the waiting one: run it by hand.

Once: the repository secrets `DISCORD_BOT_TOKEN` and `DISCORD_GUILD_ID` (without them the run ends with a notice). The bot needs, on both forums and on every channel a reply goes to, view, read history and send messages (also in threads and posts), plus manage threads for tags and archived or locked posts. Both forums, `bug-reports` and `ideas` (an emoji before the name is fine), and their status tags (`Open`, `In progress`, `Resolved`, `Won't fix`; `Idea`, `Planned`, `Done`, `Not planned`) must stay: without one of the forums the run fails and posts nothing.

## Code signing

The `release` workflow signs the Setup and every exe and DLL it ships with the maintainer's Certum certificate (the private key stays in the authority's cloud), and publishes nothing unless every signature verifies with a timestamp. Without the variable below, releases are unsigned and their notes say so; with it, a missing secret or a failed login fails the release.

| Where | Name | Value |
|---|---|---|
| Repository variable | `CERTUM_CERTIFICATE_SHA1` | the certificate's SHA-1 thumbprint |
| Secret of the environment `signing` | `CERTUM_USERNAME` | the SimplySign account |
| Secret of the environment `signing` | `CERTUM_OTP_URI` | the whole `otpauth://totp/...` text of the activation QR code |

Once: the environment `signing` accepts only `v*` and `installer-*` tags and has no required reviewer, so **write access to the repository stays with the maintainer** (whoever pushes such a tag can read the secrets). A login can only be tried with the real account.

- **Renew** under the same name before the certificate expires (same publisher for SmartScreen), then set the new thumbprint; the secrets stay. Make a release, then move [the pinned Setup](#the-pinned-setup) to a release signed with it, or run [the small installer](#the-small-installer) once to see that it accepts the new release.
- **A leaked secret:** have the authority reset the account's second factor and store the new `CERTUM_OTP_URI`; ask for revocation if something unexplained was signed.

## The payload key

`hr_core.dll` accepts a signed payload ([hr-core.md](hr-core.md#the-payload)) by two repository **variables** (Settings → Secrets and variables → Actions); the private key is never on GitHub. `HR_CORE_PAYLOAD_KEY`: the Ed25519 public key, 64 hex digits. `HR_CORE_MIN_PAYLOAD`: the lowest version accepted (0 to 4294967295; unset: 0); raising it makes the next release refuse older ones, so serve the newer payload first. Then make a launcher release. Without the key the game starts with the fixes alone and the launcher logs `The server named a payload, but hr_core.dll accepts none: the game starts without it`. A value that does not parse fails the release's build.

## The closed file

A release can carry `hr_closed.dll` next to `hr_core.dll`, built from source in a private repository. A build without it (a pull request, `ci`, your PC) is complete and needs no key; its game starts without the [fixes that are in that file](hr-core.md#the-closed-part). A fork that publishes its own releases sets the three values below to `null` and also empties `AWAKE` in `native/hr_core/src/closed.rs`; its launcher then has those fixes nowhere.

`native/hr_closed.lock.json` says which file the next release packs:

| Key | Value |
|---|---|
| `version` | the build id: new with every build of the closed file, compiled into it and into `hr_core.dll` (1 to 32 letters, digits, `.`, `_`, `-`; the first a letter or digit). While `AWAKE` in `native/hr_core/src/closed.rs` names fixes it is a number, at least `FIRST_WITH_AWAKE` there: the first file that holds them all |
| `sha256` | SHA-256 of the file, unsigned |
| `public_commit` | full SHA of the commit on `main` whose fixes in `native/hr_core/src/patches/` the file's own were compared with; not always the one it was built from |

**All three `null`** (only while `AWAKE` is empty)**:** the release packs no closed file, its log says so, `hr_core.dll` loads none, and with signing the release fails if the package or the installed launcher holds one. **All three set:** the release

1. fails unless `public_commit` is the tagged commit or one of its ancestors, and when a file in `native/hr_core/src/patches/` changed since: the closed file's build checks that no two fixes use the same place, and it has not seen the change. Then build a new version from a commit that has it (**Update**, below), or take an earlier one (**Go back**). Pull requests and server releases don't ask this,
2. fetches `<version>/hr_closed.dll` from the private repository's default branch and fails unless its SHA-256 is the lock's,
3. packs it, signed like every other DLL; the signing comes before the build, so that the launcher holds the signed file's SHA-256 and can take the file again from its package when it goes missing on a player's PC, and the release fails unless the built launcher holds the SHA-256 of the file in the package,
4. starts the packed file once (`hr_core_probe.exe closed`) and fails unless it answers `ran`: another interface version or build id, or a file that lacks a fix of `AWAKE`, stops here,
5. with signing, verifies its signature in the package and in the installed folder.

Once, two secrets of the environment `signing`. Both are secrets, not variables: the log of a public repository shows variables.

| Name | Value |
|---|---|
| `HR_CLOSED_REPO` | the SSH address (`git@github.com:...`) of the private repository that holds the finished files, as plain files (no Git LFS), beside their source |
| `HR_CLOSED_KEY` | the private half of a read-only deploy key of that repository |

- **Update:** build the closed file from a commit on `main` under a new version, commit it as `<version>/hr_closed.dll` to the private repository (keep the older ones: an old lock must stay releasable), change the three values by pull request, then release as usual. `public_commit` is the commit on `main` the pull request starts from. Before the merge, run the closed file's check of that version on the pull request's commit (in the private repository; its README, "Build"). When the pull request also changes `AWAKE`, build from its first commit: the file is checked against that commit's `AWAKE`. Only when `native/hr_core/src/patches/` changes in the pull request, or changed on `main` before its merge, the release would stop: then check that version of the closed file against the merged commit, and when it passes, a second pull request sets `public_commit` to that commit, before the tag. When it doesn't pass, build a new version. A new interface version in `hr_core` needs a new build first.
- **Go back:** first stop the spread: `gh release edit v<new> --prerelease --latest=false`, then `gh release edit v<before> --latest`. Players who have the new release keep it until a later one is out, so then (a `min_launcher` or pinned Setup that already names the new release goes back first):
  1. On a branch from `main`, put back what the newer file changed in `AWAKE` (next paragraph), if anything.
  2. Run the closed file's check of the earlier version against that branch (in the private repository; its README, "Going back to an older file"). It compares the earlier file's own fixes with the ones here, which may have changed since.
  3. Set the lock to the earlier `version` and `sha256`, and `public_commit` to the commit on `main` the branch starts from. The earlier lock unchanged stops the release when a fix here changed since. If step 1 put fixes back into `native/hr_core/src/patches/`, a second pull request sets `public_commit` to the merged commit, after the check passed on it.
  4. Merge, and tag a new version.

  A lock that is empty or older than `FIRST_WITH_AWAKE` only together with putting those fixes back into `hr_core` and out of `AWAKE`, or `ci` and the release fail (`cargo check -p hr_core --features lock-check`): reverting the pull request that moved them does both (first the one that set `public_commit` after it, if there was one).
- **A leaked key:** replace the deploy key. It could not change anything, but it could read the whole repository, the source included.
- **On your PC:** `publish.cmd` packs the file named by the environment variable `HR_CLOSED_DLL` (full path), signed as a copy when `SIGN_PARAMS` is set. Without it there is none. `hr_core.dll` loads it only when the lock of your checkout names its build id.

## The content packages

The launcher keeps a folder of archives equal to a list you sign on your own PC ([launcher.md](launcher.md#content-packages), [server.md](server.md#content-packages)). The private key never leaves that PC.

<a id="the-content-key"></a>**Once: the key.** In a new folder (the first command overwrites an existing key without asking):

```
openssl ecparam -genkey -name prime256v1 -noout -out content-key.pem
openssl ec -in content-key.pem -pubout -outform DER | base64 -w0     # the value of CONTENT_KEY
openssl ec -in content-key.pem -pubout -out content-key.pub          # for the check below
```

Put the second output in the repository variable `CONTENT_KEY` and make a launcher release. Keep `content-key.pem` and a safe copy: a launcher holds one key, so a lost or changed one is refused by every launcher released before until it updates.

### Publish

1. Package files `<name>_v<N>.arc` and `.tab`, **a new `v` for a changed package**, and a `list.json` with **all** packages wanted (keep `community`), exactly these members and lower-case names (`size` in bytes, `sha256` of the exact bytes; at most 32 packages and 64 files; releases up to 0.82.1 refuse the whole list if a file is over 512 MiB):

```
{"packages": [{"name": "pack", "version": 1, "files": [
  {"name": "pack_v1.arc", "size": 25000000, "sha256": "<64 hex digits>"},
  {"name": "pack_v1.tab", "size": 4000,     "sha256": "<64 hex digits>"}]}]}
```

2. Sign, write the block lists (so that launchers download only what changed) and verify:

```
openssl dgst -sha256 -sign content-key.pem -out list.sig list.json
for f in *.arc; do python3 -c 'import hashlib, sys; d = open(sys.argv[1], "rb").read(); open(sys.argv[1][:-4] + ".blocks", "wb").write(b"".join(hashlib.sha256(d[i:i+2048]).digest()[:8] for i in range(0, len(d), 2048)))' "$f"; done
openssl dgst -sha256 -verify content-key.pub -signature list.sig list.json
```

3. Copy the folder to `~/content` on the VPS, empty before (`ssh deploy@<vps> "rm -rf ~/content && mkdir ~/content"`), then `scp *.arc *.tab *.blocks list.json list.sig deploy@<vps>:content/` (never `scp *`: it would send the private key).
4. On the VPS. **For staging, use `staging_serverdata` instead of `web_serverdata`** in every command, or the test goes to all players (a staging reset empties it):

```
chmod -R u=rwX,go=rX ~/content
docker run --rm --user 1654 -v web_serverdata:/data -v ~/content:/in:ro alpine sh -c 'set -e; mkdir -p /data/content; for f in /in/*.arc /in/*.tab /in/*.blocks; do [ -e "$f" ] || continue; cp "$f" /data/content/; done; cp /in/list.json /data/content/list.json; cp /in/list.sig /data/content/list.sig'
```

No restart. A package not in the list is removed from every PC at its next start. **Check** (bash, on your PC): `curl -s https://<site-domain>/content/list | openssl dgst -sha256 -verify content-key.pub -signature <(curl -s https://<site-domain>/content/list.sig)` prints `Verified OK` (staging: `https://staging.<domain>`). Keep your source folder: no backup has `content/`. Undo: copy the old `list.json` and `list.sig` again.

- `can't open '/in/...': Permission denied`: run the `chmod`. `can't create '/data/content/...'`: `docker run --rm --user 0 -v web_serverdata:/data alpine chown -R 1654:1654 /data/content`, then copy again.
- **Old files** stay on the server until removed, once the new list has been out a while. **A file the list still names must not go** (launchers keep their old content), and keep one old version as the way back. Then: `docker run --rm -v web_serverdata:/data alpine rm /data/content/<old file> ...`.
- **Stop all content changes:** remove `list.json` (launchers then leave their folders as they are). A signed empty list empties every player's folder.

### New or changed event animals and coats

Before publishing (else the server sends a game an animal it does not know, or hides it from everyone with no message):

1. Release a launcher that reports its content version, if players do not have it yet.
2. For a new **animal** only: move [the pinned Setup](#the-pinned-setup) to it, then set `min_launcher` to its version.
3. In `server/facts/facts.json` give each new or changed entry the coming `community` version as `min_content_version` ([later content](server.md#later-content)); merge and deploy. New event animals and coats go into a new version of `community`; a number above the published one hides them.
4. Publish that `community` version.

A later version of a package may drop a file that only the event's hunts need, never one that a mount needs.

### Sign-in for the content

`content_sign_in` gives content to signed-in players only: launchers up to 0.82.1 send no session and then get nothing new, silently. Look for several days at `docker compose exec -T server dotnet server.dll admin content-counts` (requests, not players), then set `"content_sign_in": true` (no restart; `false` takes it back). While on, the check above gets `401`; never give `curl` a player's cookie (the [session guard](server.md#session-guard) may sign him out). Check instead: verify the signature before the copy; after it, `docker run --rm -v web_serverdata:/data:ro alpine sh -c 'cd /data/content && sha256sum list.json list.sig *.arc *.tab'` matches your folder; `curl -s -o /dev/null -w '%{http_code}\n' https://<site-domain>/content/list` prints `401`.

### Ending an event that has content

<a id="withdraw-content"></a>**Never withdraw the permanent package `community`, and never publish an empty list to end an event:** every Christmas mount would show as the ordinary animal (a list with another package but not `community` is worse: the server still sends the mounts' models). Publishing it again restores the look; nothing stored is lost. Keep `coat_mounts`, `content_coats` and `client_species` in the facts file.

The event ends by its `end` in `settings.json`; publish nothing for that. Hunts begun before keep their event animals. When the last of them are over, publish the list **without** the seasonal package (`xmas_wild` for Christmas), with `community` and `texts`: else ordinary animals keep wearing the hats.

**When content must go while the event runs**, in this order, or players keep daily missions they cannot finish:

1. Set the event's `end` to now (UTC) in `settings.json`, not at a busy hour. **A later `end` does not undo this:** today's unfinished event mission loses its done objectives, and the campaign, presents, event missions, daily-trophy days and event sales stop, `admin event-prizes` pays by the shorter count, and `event_counts` is filled again from every harvest.
2. Wait for `event: changed, read from <file>` (`docker compose logs --tail 50 server`).
3. Let the hunts that began before the edit end.
4. Publish the list without the seasonal package, never an empty one.

Withdrawing content of a running event cannot be undone for a player whose last launch reported it: the daily pick stays for up to 7 days.

### The texts package

`texts` holds one file, `Text/hr_texts.csv`: our menu, HUD and hint texts ([the patch](launcher.md#own-texts-patch)). UTF-8 without byte order mark, LF, no blank line; per row the key, 22 language cells (`en_US de_DE es_ES et_EE fr_FR hr_HR hu_HU nl_NL pl_PL pt_BR pt_PT ru_RU se_SV da_DK cs_CZ no_NO it_IT fi_FI tr_TR si_SI ka_KA ro_RO`) and `XXXX`, each between `#D#`, separated by commas. An empty cell shows the game's own text (a game key keeps English empty; our own key fills all 22). Texts stay out of the repository.

Before **every** publish check it against the `Text/client.csv` the game reads (your install's, or a listed package's):

```
node tools/checks/own-texts.mjs hr_texts.csv client.csv
```

No output, or only `own-texts: warning:` lines, accepts it; any other line is a row to correct. Build the package only from an accepted file (a damaged row hides the game's text). List `texts` only **beside** `community`, never alone. To go back to the game's texts, publish without `texts`.

## The pinned Setup

The download page's button links the Setup of one **pinned** release, so that players share one file and SmartScreen can learn it. The repository variable `SETUP_RELEASE` holds its tag (unset or empty: the latest release; `installer-X.Y.Z`: [the small installer](#the-small-installer)); every deploy writes it, a value that is no tag stops the deploy. Launchers update themselves anyway, so a player normally never runs a second Setup. For a launcher that can't, the page has, only while a release is pinned, a second, smaller line under the button that links the latest release's Setup, to install over it.

To go back to the latest release, delete the variable and deploy. **Set or move it** (after a signed release: `Get-AuthenticodeSignature` says `Valid`, its notes say signed): set the variable, then deploy (to move only the pin, tag the commit that already runs; it may restart the server, so treat it as a normal deploy). Move it when the certificate is renewed, or the pinned launcher can no longer update. Every other Setup link points at the Download page; `grep -rn "releases/latest" README.md docs server src` should show only README's release badge and this line. Never delete the pinned release or its Setup (404, and the deploy does not check). A rollback to a commit from before the pin drops it until the next deploy.

**Before raising `min_launcher` or `game_direct_min_launcher`**, post a news item that names the version and links the Download page. **When the new minimum is above the pinned launcher,** first move the pin to a release at or above it, deploy, check, **then** edit `settings.json` (it takes effect within 5 s). In the other order every new install is refused at Play (`Launch.TooOld` or `Launch.NoDirect`).

**Check:**

- `https://<site>/download` has a button whose address contains `/releases/download/<tag>/`, and the file downloads.
- Its SHA-256 is the one of the release notes and its signature is `Valid`.
- A clean install (a Windows Sandbox, virtual machine or spare user, never a real install): the launcher updates itself after **OK**; a second run without **OK** shows the newest version at the next start. Read SmartScreen's verdict too.

Once, at least three weeks after the first signed release: check SmartScreen with Edge on a PC that never ran the Setup (#1609).

## The small installer

`HunterResurgence-Installer.exe` ([`native/installer`](../native/installer)) downloads the Setup of the latest release, checks that we signed it and starts it. It has its own tags and releases, so the file players download stays the same over many launcher versions, and they always get the newest launcher.

**Once:**

- Settings → Environments → `signing` → Deployment branches and tags: add the tag rule `installer-*`.
- Settings → Rules: a tag ruleset for `installer-*` like the one for `v*` (no deletion, no update).

**Test** it before every version: the workflow `installer-test` (Actions, **Run workflow**; also on every pull request that changes the program) uses it as a player would on throwaway PCs: Windows Server 2022 and 2025, and virtual machines with Windows Server 2019 (the build of the oldest supported Windows 10) and Windows 10. Each run's summary is a table of what was measured; the pictures are in its artifacts. A row `not tested` says why. What needs the signed file is the comparison below.

**Publish** only when the program itself changed: `git tag -a installer-1.0.0 -m "What changed"` on a commit of `main` whose `ci` passed, then `git push origin installer-1.0.0`. The workflow `installer` builds and signs it, checks that it accepts the latest release's Setup and publishes it as a pre-release. Never mark that release Latest: the launchers' updates and the small installer itself follow that mark.

**Compare it with the normal Setup before the first switch**, both downloaded from their releases:

1. VirusTotal: the results are in the notes of both releases.
2. The Windows warning: download each with Edge on a PC that never ran it, and open it.
3. The install: a clean Windows user or virtual machine, never a real install. The launcher must show the newest version without an update.

**Give it out:** only when the running website already knows it (`server-` tag with #2630), so that an automatic way back leads to a page that does too. Set `SETUP_RELEASE` to its tag, then deploy. The download page then has a second line with the normal Setup. **Go back:** set `SETUP_RELEASE` to a launcher release's tag (or delete it), then deploy.

**The certificate:** it accepts a Setup signed under the same publisher name by the same certificate authority as itself, so a renewed certificate needs no new version. When the name or the authority changes, go back to the normal Setup first, make the launcher release, then publish a new version of the small installer.

## VirusTotal scan

A workflow after `release` and `installer` uploads the Setup, the launcher exe, its update stub and `hr_dump.exe`, or the small installer, and appends a `## VirusTotal` section (engines that flagged, report links) to the release notes. It never touches the published files. Once: the repository secret `VIRUSTOTAL_API_KEY`. To scan an already published release, run the workflow `virustotal` with the tag; a release with that section is skipped, so remove the section first to scan again. A missing file or a failed upload leaves a notice and the other results.

**A flag by one or two reputation or machine-learning engines** on a new file is usually false. Report it to each vendor with the file name, SHA-256, release link and "the source is public":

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

## Known limits

What the live site does not do is in [website.md](website.md#state). For the operator:

- The store is the catalogue file `catalogue.json`, frozen on the day it was made: a new price or item means a new file ([the store catalogue](server.md#the-store-catalogue)); a sale needs only `store_sales`. The website shows a price up to 5 minutes old; without the file the server uses the install's items, without categories or bundles. Store pictures are your files in `SERVER_DIR/images` ([images.md](images.md)).
