#!/bin/sh
# Wipes the staging copy of the data when it has expired (docs/deploy.md, "Staging"), under `flock ~/staging/.lock`, the same lock as staging-reset.sh and the roll-out: it waits for the lock (up to an hour, then fails loudly), so a roll-out never delays the wipe past its time.
# Run hourly by cron and at boot, on the VPS: sh staging-wipe.sh      Check of the script itself, on a fixture and no docker: sh staging-wipe.sh --selftest
#
# When /data/expires-at (one line, UTC, YYYY-MM-DDTHH:MM:SSZ, written by staging-reset.sh) is not in the future, or the volume holds data and no valid expires-at, it stops staging-server and
# staging-web and empties the staging volume. An empty volume or one with a future expires-at is left alone. It also deletes the scratch folder an interrupted reset left in ~/staging.
# After a wipe run staging-reset.sh before the next roll-out (see its header for the first setup).
set -u
dir=${STAGING_DIR:-$HOME/staging}
image=python:3.12-alpine
py=python data=/data sdir=$dir/scratch now=

# runs a command in a container as the server's user, with the staging volume only (production's volumes are not mounted)
ctr() { docker run --rm -i --user 1654 -v "staging_serverdata:$data" "$image" "$@"; }
# stops the containers of the compose project staging by their label, not through compose.yml and .env: a file that does not load must not keep the data from being emptied
stop() {
	ids=$(docker ps -q --filter label=com.docker.compose.project=staging) || return 1
	# shellcheck disable=SC2086 # container ids
	[ -z "$ids" ] || docker stop $ids
}

# prints empty (no data), keep (a valid expires-at in the future) or wipe
program() {
	cat <<'PY'
import datetime, os, re, sys

data, now = sys.argv[1:3]
FORMAT = "%Y-%m-%dT%H:%M:%SZ"
if not os.listdir(data):
    sys.exit(print("empty"))
try:
    stamp = open(os.path.join(data, "expires-at")).read().strip()
    valid = re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z", stamp) and datetime.datetime.strptime(stamp, FORMAT)
except (OSError, ValueError):
    valid = None
print("keep" if valid and valid > datetime.datetime.strptime(now, FORMAT) else "wipe")
PY
}

main() {
	rm -rf "$sdir" || exit 1 # what an interrupted reset left: a reset holds the lock while it runs, so none runs now
	verdict=$(program | ctr "$py" - "$data" "$now") || exit 1
	[ "$verdict" = wipe ] || exit 0
	stop || exit 1
	ctr find "$data" -mindepth 1 -delete || exit 1
	echo "staging data wiped: run staging-reset.sh before the next roll-out"
}

selftest() {
	t=$(mktemp -d) || exit 1
	trap 'rm -rf "$t"' EXIT
	py=${PYTHON:-python3}
	ctr() { "$@" | tr -d "\r"; } # tr: python prints CRLF on Windows
	stop() { echo stop >> "$t/calls"; }
	data=$t/data sdir=$t/scratch now=2026-12-20T12:00:00Z
	bad() { echo "selftest: $*" >&2; exit 1; }
	# stamp: what expires-at holds ("-": no file), then whether the volume must be wiped
	case_() {
		rm -rf "$data" "$t/calls"
		mkdir -p "$data/photos" "$sdir"
		echo x > "$data/state.db"
		echo x > "$data/photos/p.jpg"
		echo x > "$sdir/state.db"
		[ "$1" = - ] || printf '%s\n' "$1" > "$data/expires-at"
		( main ) > /dev/null || bad "main failed for $1"
		[ ! -e "$sdir" ] || bad "the scratch folder is left for '$1'"
		if [ -e "$data/state.db" ]; then [ ! -e "$t/calls" ] || bad "'$1' stopped the services and kept the data"; [ "$2" = keep ] || bad "'$1' was not wiped"
		else [ "$(cat "$t/calls")" = stop ] && [ -z "$(ls -A "$data")" ] && [ "$2" = wipe ] || bad "'$1' was wiped wrongly"; fi
	}
	case_ 2026-12-20T12:00:01Z keep
	case_ 2026-12-20T12:00:00Z wipe
	case_ 2026-12-19T23:00:00Z wipe
	case_ - wipe
	case_ soon wipe
	case_ 2026-13-40T00:00:00Z wipe
	case_ "2026-12-21T00:00:00Z extra" wipe
	rm -rf "$data" "$t/calls"
	mkdir -p "$data"
	( main ) > /dev/null && [ ! -e "$t/calls" ] || bad "an empty volume stopped the services"
	echo selftest ok
}

case ${1:-} in
--selftest) selftest; exit;;
'') ;;
*) echo "usage: staging-wipe.sh [--selftest]" >&2; exit 2;;
esac
[ -d "$dir" ] || { echo "$dir does not exist" >&2; exit 2; }
if [ -z "${STAGING_LOCKED:-}" ]; then # waits for a roll-out or the other script, never skips; fails loudly after an hour
	env STAGING_LOCKED=1 flock -w 3600 -E 75 "$dir/.lock" sh "$0"
	s=$?
	[ "$s" != 75 ] || echo "staging-wipe.sh: $dir/.lock was held for an hour: nothing done" >&2
	exit "$s"
fi
cd "$dir" || exit 2
now=$(date -u +%Y-%m-%dT%H:%M:%SZ)
main
