#!/bin/sh
# Rolls the stack in the current folder (~/web: compose.yml, .env) out to the images of commit $1 (the punch-through image of commit $2, default $1: the last commit that changed server/natpt, so an unchanged natpt is not recreated) and checks it: every container running, the website and the server answering through Caddy
# within $bound seconds of the start. Otherwise, when the server is what fails and the previous server image opens the database, puts the WEB_TAG, SERVER_TAG and NATPT_TAG that ran before
# back, starts those and exits 1; in every other case it keeps the new images and exits 1 saying what failed and whether the release is in place (docs/deploy.md, "Deploys").
# After a healthy roll-out it removes the old images (docs/deploy.md, "Images on the VPS").
set -u
bound=300 # seconds the server may take from its start to answering, start_period in compose.yml (ci checks they match): about 10 s on the live data, more on the first start after a schema change
sha=${1:-}
natpt=${2:-$sha}
case $sha in '') echo "usage: rollout.sh <commit sha> [<natpt commit sha>]" >&2; exit 2;; esac
case $sha$natpt in *[!0-9a-f]*) echo "usage: rollout.sh <commit sha> [<natpt commit sha>]" >&2; exit 2;; esac
domain=$(sed -n 's/^SITE_DOMAIN=//p' .env)
[ -n "$domain" ] || { echo "SITE_DOMAIN is not set in .env" >&2; exit 2; }
prev=$(grep -E '^(WEB|SERVER|NATPT)_TAG=' .env)
prev_server=$(printf '%s\n' "$prev" | sed -n 's/^SERVER_TAG=//p')
new=$(printf '%s\n' "WEB_TAG=$sha" "SERVER_TAG=$sha" "NATPT_TAG=$natpt")
# set while the server is stopped for the probe: whatever ends the script then (an error, a cancelled job, a dropped ssh session) removes the probe and starts the server it stopped
stopped=
trap '[ -z "$stopped" ] || { docker rm -f rollout-probe; docker compose start server; } > /dev/null 2>&1' EXIT
trap 'exit 1' HUP INT TERM PIPE

tags() { while IFS='=' read -r k v; do sed -i "s/^$k=.*/$k=$v/" .env; done; } # KEY=value lines on stdin
# the services that are not running (restarting, exited) or whose own health check says so
bad() { docker compose ps -a --format '{{.Service}} {{.State}} {{.Health}}' | awk '$2 != "running" || $3 == "starting" || $3 == "unhealthy" {print $1}'; }
server_healthy() { docker compose ps -a --format '{{.Service}} {{.State}} {{.Health}}' | grep -qx 'server running healthy'; }
# Caddy answers on this host with the site's Host header and its origin certificate (not trusted here): anything but a failed dial or Caddy's 502/503/504 counts
answers() { # host path
	code=$(curl -ks -o /dev/null -w '%{http_code}' --max-time 5 --resolve "$1:443:127.0.0.1" "https://$1$2") || return 1
	case $code in 000|502|503|504) return 1;; esac
}
healthy() { [ -z "$(bad)" ] && answers "$domain" / && answers "$domain" /stats/game && answers "play.$domain" /; } # the website, the server's own path, the game's direct host
failing() { bad; for u in "$domain/" "$domain/stats/game" "play.$domain/"; do answers "${u%%/*}" "/${u#*/}" || echo "https://$u"; done; } # what healthy finds wrong
up() { timeout $((bound + 60)) docker compose up -d; } # it waits for the server's health check
# the new tags: up -d, the Caddy reload even when up -d failed (new images that answer late run with the new Caddyfile), then the checks every 5 s until $bound s after the start
start() {
	end=$(($(date +%s) + bound))
	up; ok=$?
	stopped=
	timeout 60 docker compose exec -T caddy caddy reload --config /etc/caddy/Caddyfile || ok=1
	[ "$ok" = 0 ] || return 1
	until healthy; do [ "$(date +%s)" -lt "$end" ] || return 1; sleep 5; done
}
logs() { # what failed and the logs of the failed containers, before an up -d recreates them
	what=$(failing | tr '\n' ' ')
	what=${what% }
	what=${what:-up -d or the Caddy reload}
	echo "::error::the roll-out of $sha is not healthy: $what"
	failed=$(bad | tr '\n' ' ')
	# shellcheck disable=SC2086 # a list of service names
	docker compose logs --no-color --tail 30 ${failed:-web server caddy}
}
manual() {
	echo "  docker compose ps && docker compose logs --tail 100 <service>   # why it fails"
	echo "  docker compose up -d && docker compose exec -T caddy caddy reload --config /etc/caddy/Caddyfile   # the new images again once that is fixed"
	echo "  the previous images only with the database copy from before the deploy when the new server migrated it: docs/deploy.md, \"Rollback\""
}

# Of each of the three repositories, the images of the running version and of the two that ran before it stay; its other tags go. Only after a healthy roll-out, and nothing here fails it.
# `versions` in this folder lists the healthy roll-outs, "<web tag> <server tag> <natpt tag>", oldest first.
retain() {
	history=$(cat versions 2> /dev/null)
	{ [ -z "$history" ] || printf '%s\n' "$history"; printf '%s %s %s\n' "$sha" "$sha" "$natpt"; } | tail -n 20 > versions.new && mv versions.new versions
	# the image id and name of every container, stopped ones and the staging stack included: when they cannot be listed nothing is removed
	used=
	# shellcheck disable=SC2086 # a list of container ids
	{ ids=$(timeout 60 docker ps -aq) && { [ -z "$ids" ] || used=$(timeout 60 docker inspect -f '{{.Image}} {{.Config.Image}}' $ids); }; } ||
		{ echo "::warning::the old images stay: cannot list what the containers use"; return; }
	column=0
	for part in WEB SERVER NATPT; do
		column=$((column + 1))
		repo=$(sed -n "s/^${part}_IMAGE=//p" .env)
		[ -n "$repo" ] || continue
		listing=$(timeout 60 docker images --no-trunc --format '{{.Tag}} {{.ID}}' "$repo") || { echo "::warning::the old images of $repo stay: cannot list them"; continue; }
		# o: the versions in the order they are kept (the running one, the one this roll-out replaced, earlier healthy ones, newest first); t: the tags, newest image first, which fill
		# the three while `versions` is short; u: what the containers use. A tag of a used image goes only when a kept tag names the same image, so the image stays.
		old=$({
			sed -n "s/^${part}_TAG=/o /p" .env
			printf '%s\n' "$prev" | sed -n "s/^${part}_TAG=/o /p"
			printf '%s\n' "$history" | awk -v c="$column" 'NF == 3 {v[++n] = $c} END {while (n) print "o", v[n--]}'
			printf '%s\n' "$listing" | sed 's/^/t /'
			printf '%s\n' "$used" | sed 's/^/u /'
		} | awk -v repo="$repo" '
			$1 == "o" {order[++n] = $2}
			$1 == "t" && $2 != "<none>" && $2 != "" {id[$2] = $3; tag[++m] = $2}
			$1 == "u" {busy[$2] = 1; named[$3] = 1}
			END {
				for (i = 1; i <= n && kept < 3; i++) if ((order[i] in id) && !(order[i] in keep)) {keep[order[i]] = 1; kept++}
				for (i = 1; i <= m && kept < 3; i++) if (!(tag[i] in keep)) {keep[tag[i]] = 1; kept++}
				for (t in keep) safe[id[t]] = 1
				for (i = 1; i <= m; i++) {t = tag[i]; if (!(t in keep) && !((repo ":" t) in named) && (!(id[t] in busy) || (id[t] in safe))) print t}
			}')
		[ -n "$old" ] || continue
		set --
		for t in $old; do set -- "$@" "$repo:$t"; done
		timeout 120 docker rmi "$@" || echo "::warning::not every old image of $repo was removed (see above)"
	done
}

printf '%s\n' "$new" | tags
docker compose pull || { echo "::error::cannot pull the images of $sha: nothing changed"; printf '%s\n' "$prev" | tags; exit 1; }
if start; then
	docker image prune -f
	retain
	exit 0
fi
logs
if server_healthy; then # the new server runs and may have migrated the database: it stays, and so do the images that fail beside it
	echo "::error::nothing rolled back: the server of $sha runs and is healthy (it may have migrated the database), what fails is $what. On the VPS, in ~/web:"
	manual
	exit 1
fi
# The server is what fails. The previous server image opens the database once, alone (the new server stopped, so the write lock waits for no one), with its tag in the probe's environment
# only: .env keeps the new tags until a rollback is certain. Exit 0: the database is not migrated (the probe ran the previous image's start-up passes, which every start runs again); the
# refusal (Store.Migrate, pinned by StoreTests): migrated; anything else (a timeout, a container that cannot start, a locked database, a settings error): unknown, so no rollback either.
stopped=1
timeout 60 docker compose stop server
probe=$(SERVER_TAG=$prev_server timeout 120 docker compose run --rm --no-deps -T --name rollout-probe --entrypoint dotnet server-backup server.dll admin news list 2>&1); status=$?
docker rm -f rollout-probe > /dev/null 2>&1 # timeout stops the compose client, not always its container
if [ "$status" = 0 ]; then
	echo "::error::the previous server opens the database: back to the previous images"
	printf '%s\n' "$prev" | tags
	up; stopped=
	exit 1
fi
if printf '%s\n' "$probe" | grep -q 'the database is from a newer server'; then
	echo "::error::no rollback: the new server migrated the database and the previous one refuses it; starting the new images again"
else
	echo "::error::no rollback: the previous server could not be checked on the database (exit $status), so the new one may have migrated it; starting the new images again. The check printed:"
	printf '%s\n' "$probe" | tail -20
fi
if start; then
	echo "::error::the release $sha is in place and healthy after a second start; the first start's logs above say why it failed"
	exit 1
fi
logs
echo "::error::the release $sha is NOT in place and the previous images were not put back: $what still fails $bound s after the second start. On the VPS, in ~/web:"
manual
exit 1
