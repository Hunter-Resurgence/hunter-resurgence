#!/bin/sh
# Wipes the staging copy of the data when it has expired (docs/deploy.md, "Staging"), under `flock ~/staging/.lock`, the same lock as staging-reset.sh and the roll-out: it waits for the lock (up to an hour, then fails loudly), so a roll-out delays the wipe, never cancels it.
# Run hourly and at boot, on the VPS: sh staging-wipe.sh      Check of the script itself, on a fixture and no docker: sh staging-wipe.sh --selftest
# The operator's crontab (the boot run waits up to 10 minutes for the Docker daemon, which is often not up yet; a copy that expired meanwhile is wiped by it, not by the next hourly run):
#   @reboot timeout 600 sh -c 'until docker info >/dev/null 2>&1; do sleep 5; done' && sh ~/staging/staging-wipe.sh
#   0 * * * * sh ~/staging/staging-wipe.sh
# (with the scripts copied to ~/staging, see the first setup in staging-reset.sh). Cron mails the output of a failed run only where the host can send mail.
#
# When /data/expires-at (one line, UTC, YYYY-MM-DDTHH:MM:SSZ, written by staging-reset.sh) is not in the future, or the volume holds data and no valid expires-at, it stops staging-server and
# staging-web (by their compose project's label: compose.yml and .env need not load) and empties the staging volume. A stop that fails does not keep the data: the volume is emptied anyway and the
# script exits non-zero; so does a scratch folder it cannot delete (it belongs to someone else), after the volume is dealt with. An empty volume or one with a future expires-at is left alone, a missing volume (nothing was ever reset) is nothing to wipe, and the script never creates it. It also deletes
# the scratch folder an interrupted reset left in ~/staging.
# After a wipe run staging-reset.sh before the next roll-out (see its header for the first setup).
set -u
dir=${STAGING_DIR:-$HOME/staging}
image=python:3.12-alpine
py=python data=/data sroot=$dir/scratch now=

# runs a command in a container as the server's user, with the staging volume only (production's volumes are not mounted)
ctr() { docker run --rm -i --user 1654 -v "staging_serverdata:$data" "$image" "$@"; }
# empties $1 and checks it is: BusyBox find prints an error for a file it cannot delete but still exits 0 (run with sh -c in the container, $1 the folder)
# shellcheck disable=SC2016 # expanded by the sh of the container
empty_cmd='find "$1" -mindepth 1 -delete; out=$(ls -A "$1") && [ -z "$out" ]'
# stops the containers of the compose project staging by their label, not through compose.yml and .env: a file that does not load must not keep the data from being emptied
stop() {
	ids=$(docker ps -q --filter label=com.docker.compose.project=staging) || return 1
	# shellcheck disable=SC2086 # container ids
	[ -z "$ids" ] || docker stop $ids
}

# 0: the staging volume exists, 1: it does not, 2: the daemon does not answer. Not inspect or -v: a missing volume must not be created here (it would be the root's, without the compose labels)
have_volume() {
	list=$(docker volume ls -q --filter name=staging_serverdata) || return 2
	printf '%s\n' "$list" | grep -qx staging_serverdata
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
	failed=0
	rm -rf "$sroot" || failed=1 # what an interrupted reset left (a reset holds the lock while it runs, so none runs now); a failure is reported at the end, it never keeps the volume from going
	have_volume
	case $? in 0) ;; 1) exit "$failed";; *) exit 1;; esac
	verdict=$(program | ctr "$py" - "$data" "$now") || exit 1
	if [ "$verdict" = wipe ]; then
		stop || failed=1 # the data goes all the same
		ctr sh -c "$empty_cmd" sh "$data" || exit 1
		echo "staging data wiped: run staging-reset.sh before the next roll-out"
	fi
	exit "$failed"
}

selftest() {
	t=$(mktemp -d) || exit 1
	trap 'rm -rf "$t"' EXIT
	py=${PYTHON:-python3}
	ctr() { "$@" > "$t/out"; s=$?; tr -d "\r" < "$t/out"; return $s; } # tr: python prints CRLF on Windows
	stop() { echo stop >> "$t/calls"; }
	have_volume() { [ -d "$data" ]; }
	data=$t/data sroot=$t/scratch now=2026-12-20T12:00:00Z
	bad() { echo "selftest: $*" >&2; exit 1; }
	# every docker run of this file, whole, pinned: any mount besides the staging volume, in any spelling, or one more docker run, changes the list
	code=$(grep -v '^[[:space:]]*#' "$0" | sed '/^selftest() {/,/^}/d' | tr -s ' \t' ' ')
	# shellcheck disable=SC2016 # the line is text, not an expression
	[ "$(printf '%s\n' "$code" | grep -o 'docker run .*' | sed 's/; }$//')" = 'docker run --rm -i --user 1654 -v "staging_serverdata:$data" "$image" "$@"' ] || bad "a docker run mounts more than the staging volume"
	# shellcheck disable=SC2016 # text, not an expression
	[ "$(printf '%s\n' "$code" | grep -c 'ctr sh -c "$empty_cmd" sh "$data"')" = 1 ] || bad "the wipe does not check that the volume is empty"
	[ "$(printf '%s\n' "$code" | grep -oE 'docker [a-z]+' | sort -u | tr '\n' ' ')" = "docker ps docker run docker stop docker volume " ] || bad "a docker command that is not pinned"
	# the emptying command fails when a file stays (a find that exits 0 without deleting, as BusyBox's does on an undeletable file)
	mkdir "$t/full"
	echo x > "$t/full/f"
	sh -c "find() { return 0; }; $empty_cmd" sh "$t/full" && bad "a find that deletes nothing passed as emptied"
	sh -c "$empty_cmd" sh "$t/full" || bad "the emptying command failed on a deletable folder"
	# stamp: what expires-at holds ("-": no file), then whether the volume must be wiped
	case_() {
		rm -rf "$data" "$t/calls"
		mkdir -p "$data/photos" "$sroot"
		echo x > "$data/state.db"
		echo x > "$data/photos/p.jpg"
		echo x > "$sroot/state.db"
		[ "$1" = - ] || printf '%s\n' "$1" > "$data/expires-at"
		( main ) > /dev/null || bad "main failed for $1"
		[ ! -e "$sroot" ] || bad "the scratch folder is left for '$1'"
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
	# a stop that fails: the expired data goes all the same, and the run fails
	stop() { echo stop >> "$t/calls"; return 1; }
	mkdir -p "$data" "$sroot"
	echo x > "$data/state.db"
	( main ) > /dev/null 2>&1 && bad "a failed stop was not reported"
	[ -z "$(ls -A "$data")" ] && [ ! -e "$sroot" ] || bad "a failed stop kept the expired data"
	# the scratch folder belongs to someone else (it cannot be deleted): the expired data goes all the same and the run fails; kept data stay and the run fails too
	stop() { echo stop >> "$t/calls"; }
	rm() { case "$*" in *"$sroot"*) return 1;; esac; command rm "$@"; }
	mkdir -p "$data" "$sroot"
	echo x > "$data/state.db"
	( main ) > /dev/null 2>&1 && bad "an undeletable scratch folder was not reported"
	[ -z "$(ls -A "$data")" ] || bad "an undeletable scratch folder kept the expired data"
	mkdir -p "$data"
	echo x > "$data/state.db"
	echo 2026-12-20T12:00:01Z > "$data/expires-at"
	( main ) > /dev/null 2>&1 && bad "an undeletable scratch folder was not reported for kept data"
	[ -f "$data/state.db" ] || bad "an undeletable scratch folder wiped valid data"
	unset -f rm
	rm -rf "$sroot"
	# no volume: nothing to wipe, nothing created, the scratch folder still goes
	rm -rf "$data"
	mkdir -p "$sroot"
	( main ) > /dev/null || bad "a missing volume failed the wipe"
	[ ! -e "$data" ] && [ ! -e "$sroot" ] || bad "a missing volume was created or the scratch folder kept"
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
