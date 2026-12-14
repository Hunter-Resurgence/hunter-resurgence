#!/bin/sh
# Refreshes the staging copy of the data from production's newest database backup (docs/deploy.md, "Staging"), under `flock ~/staging/.lock`.
# Usage, on the VPS: sh staging-reset.sh      Check of the script itself, on a synthetic database and no docker: sh staging-reset.sh --selftest
#
# First setup, on the VPS, once, in this order:
#   1. the external network staging-edge, as deploy/compose.staging.yml says (its subnet is there);
#   2. ~/staging/ with a copy of deploy/compose.staging.yml as compose.yml, these two scripts, and .env holding SERVER_DIR=<production's server folder, the one its own .env names> (the reset reads
#      its settings.json for upload_min_free_bytes) and the first WEB_IMAGE and SERVER_IMAGE lines;
#   3. ~/staging/config/settings.json;
#   4. sh ~/staging/staging-reset.sh (it creates the data volume staging_serverdata when it is missing: labelled for the compose project staging, owned by the server's user);
#   5. then run deploy-staging. It starts the services; after a wipe (staging-wipe.sh) run the reset again before the next roll-out. To rehearse a migration on merged main, reset right before
#      staging that sha.
#
# What it does: stops the containers of the compose project staging (by label: compose.yml and .env need not load); checks the disk (about twice the database in the scratch folder, twice
# it and the data files in the volume, and production's upload_min_free_bytes must stay free); then, in ONE python:3.12-alpine container (never the staging image) as the server's user, with
# production's backups and data volumes and its settings.json mounted read-only, a scratch folder and staging_serverdata read-write:
#   1. copies the newest state-<8 digits>.db of the backups into the scratch folder (never into the staging volume); refuses one more than 1 day old (its date is in its name);
#   2. scrubs the copy: the sessions, tokens, devices, Discord tokens, addresses, crash reports, read counts, private messages, reports and blocks, the chat conversations kept with restored
#      profiles and the address, network and country of the hunts (the names are those of server/Server/Store.cs; a table added there with personal data must be added to the lists below);
#   3. verifies that nothing of it is left;
#   4. empties the staging volume, then publishes the copy with VACUUM INTO (deleted rows do not survive in free pages);
#   5. copies the data files the backup does not hold (listed below). Never copied: games.json (multiplayer passwords in clear), telemetry.jsonl, misses.jsonl, photos/, reports/, restores/,
#      evidence/ and the key file (the server makes a new one);
#   6. writes /data/expires-at (the BACKUP's UTC date + 7 days - 1 hour, never the time of the reset) and deletes the scratch folder.
# Any failure: the scratch folder is deleted, the staging volume is left empty and both services stopped (fail closed). Success leaves both services stopped too: only deploy-staging starts them.
set -u
dir=${STAGING_DIR:-$HOME/staging}
image=python:3.12-alpine
# where the container sees things (the self-test points them at a fixture); sroot: the scratch folder's private parent on the host, sdir the folder the container writes in
py=python backups=/prod-backups prod=/prod-data scratch=/scratch data=/data settings=/prod-settings.json sroot=$dir/scratch sdir=$dir/scratch/work
prod_settings= # production's settings.json (SERVER_DIR of .env): its upload_min_free_bytes (default 10 GiB) is the free space the reset must leave
today=

# runs a command in the container: production's volumes and settings.json only ever read-only, one mount per line (the self-test greps for it; the settings are a --mount, which fails on a
# missing path where -v would create it), the staging volume and the scratch folder writable
ctr() {
	docker run --rm -i --user 1654 \
		-v "web_serverbackups:$backups:ro" \
		-v "web_serverdata:$prod:ro" \
		--mount "type=bind,src=$prod_settings,dst=$settings,readonly" \
		-v "$sdir:$scratch" -v "staging_serverdata:$data" "$image" "$@"
}
# the staging volume exists before the first roll-out (deploy-staging refuses without it): created with the labels compose would give it, and given to the server's user (a new volume is the
# root's). docker volume ls, not inspect: a daemon that is down is an error, not a missing volume
volume() {
	list=$(docker volume ls -q --filter name=staging_serverdata) || return 1
	printf '%s\n' "$list" | grep -qx staging_serverdata && return 0
	docker volume create --label com.docker.compose.project=staging --label com.docker.compose.volume=serverdata staging_serverdata > /dev/null &&
		docker run --rm --user 0 -v "staging_serverdata:$data" "$image" chown 1654:1654 "$data"
}
# stops the containers of the compose project staging by their label, not through compose.yml and .env: a file that does not load must not keep the data from being emptied
stop() {
	ids=$(docker ps -q --filter label=com.docker.compose.project=staging) || return 1
	# shellcheck disable=SC2086 # container ids
	[ -z "$ids" ] || docker stop $ids
}

program() {
	cat <<'PY'
import datetime, json, os, re, shutil, sqlite3, sys

os.umask(0o077)  # the unscrubbed copy in the scratch folder is the server user's alone
today, backups, prod, scratch, data, settings = sys.argv[1:7]
GiB = 1 << 30
# emptied: the tables of Store.cs that hold sessions, addresses, devices and messages; nulled: the columns that hold Discord tokens and the hunts' network data
EMPTIED = ["web_sessions", "tokens", "devices", "account_ips", "banned_ips", "crash_reports", "read_days", "private_messages", "message_reports", "message_blocks"]
NULLED = {"discord_links": ["access_token", "refresh_token"], "expeditions": ["ip", "asn", "country"]}
CONVERSATIONS = "path GLOB 'Chat_conversation*' OR path GLOB 'authenticated/pages/conversation_*/*'"  # the conversations kept with restored profiles
# the data files of the production volume the backup does not hold: the first three the server cannot play without, the rest as present
FILES = ["catalogue.json", "avatars.json", "challenges.json"]
OPTIONAL = ["mission_rules.json", "named_animals.json", "spawn.json", "mission-texts", "item-texts", "page-texts", "news", "archive/archive.db"]
os.environ["SQLITE_TMPDIR"] = scratch  # VACUUM INTO's temporary files


def die(msg):
    sys.exit("staging reset: " + msg)


def size(path):
    if os.path.isfile(path):
        return os.path.getsize(path)
    return sum(os.path.getsize(os.path.join(r, f)) for r, _, fs in os.walk(path) for f in fs)


def check_disk(db_size):
    reserve = json.load(open(settings)).get("upload_min_free_bytes", 10 * GiB)
    files = sum(size(os.path.join(prod, n)) for n in FILES + OPTIONAL)
    need = {}  # filesystem -> [a path on it, what this reset writes there at its peak: the scratch copy, or the published copy and the files]
    for path, n in ((scratch, 2 * db_size), (data, 2 * db_size + files)):  # the scrub's journal and the temporary files of VACUUM INTO come on top of the copy
        need.setdefault(os.stat(path).st_dev, [path, 0])[1] += n
    old = size(data)  # emptied before the copy is published
    for dev, (path, n) in need.items():
        free = shutil.disk_usage(path).free + (old if dev == os.stat(data).st_dev else 0)
        if free - n < reserve:
            die(f"needs {n} bytes on {path}, which has {free} free and must keep {reserve} (upload_min_free_bytes)")


def scrub(db):
    con = sqlite3.connect(db, isolation_level=None)
    con.execute("BEGIN")
    for t in EMPTIED:
        con.execute(f"DELETE FROM {t}")
    for t, cols in NULLED.items():
        con.execute(f"UPDATE {t} SET " + ", ".join(f"{c} = NULL" for c in cols))
    con.execute(f"DELETE FROM extras WHERE {CONVERSATIONS}")
    con.execute("COMMIT")
    con.close()


def verify(db):
    con = sqlite3.connect(db)
    con.execute("PRAGMA query_only = 1")
    left = [f"SELECT COUNT(*) FROM {t}" for t in EMPTIED]
    left += [f"SELECT COUNT(*) FROM {t} WHERE " + " OR ".join(f"{c} IS NOT NULL" for c in cols) for t, cols in NULLED.items()]
    left.append(f"SELECT COUNT(*) FROM extras WHERE {CONVERSATIONS}")
    bad = [q for q in left if con.execute(q).fetchone()[0]]
    con.close()
    if bad:
        die("the scrub left rows: " + "; ".join(bad))


names = sorted(n for n in os.listdir(backups) if re.fullmatch(r"state-[0-9]{8}\.db", n))
if not names:
    die("no state-<date>.db in the backups")
name = names[-1]
day = datetime.datetime.strptime(name[6:14], "%Y%m%d")
if (datetime.datetime.strptime(today, "%Y%m%d") - day).days > 1:
    die(f"the newest backup, {name}, is more than 1 day old: nothing was reset")
check_disk(os.path.getsize(os.path.join(backups, name)))  # 1

work = os.path.join(scratch, "state.db")
shutil.copyfile(os.path.join(backups, name), work)
scrub(work)  # 2
verify(work)  # 3
for e in os.scandir(data):  # 4: like find -mindepth 1 -delete: old -wal and -shm files, photos and reports must not survive
    shutil.rmtree(e.path) if e.is_dir(follow_symlinks=False) else os.unlink(e.path)
con = sqlite3.connect(work, isolation_level=None)
con.execute("VACUUM INTO ?", (os.path.join(data, "state.db"),))
con.close()
for n in FILES + OPTIONAL:  # 5: a copy while production runs; ponytail: archive/archive.db is copied as a file, it only changes when the operator imports into it
    src, dst = os.path.join(prod, n), os.path.join(data, n)
    if not os.path.lexists(src) and n not in FILES:
        continue
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    if os.path.isdir(src):
        shutil.copytree(src, dst)
    else:
        shutil.copyfile(src, dst)
expires = day + datetime.timedelta(days=7, hours=-1)  # 6
with open(os.path.join(data, "expires-at"), "w", newline="\n") as f:
    f.write(expires.strftime("%Y-%m-%dT%H:%M:%SZ") + "\n")
print(f"staging data reset from {name}, expires {expires:%Y-%m-%dT%H:%M:%SZ}")
PY
}

main() {
	ok=
	volume || exit 1
	# the scratch folder goes and the volume stays empty on any failure or signal (also a stop that fails); python removes nothing itself, so a killed container is cleaned too
	trap '[ -n "$ok" ] || { ctr find "$data" -mindepth 1 -delete; rm -rf "$sroot"; }' EXIT
	trap 'exit 1' HUP INT TERM
	stop || exit 1
	# the container's user is not the operator's: it writes in work (777) inside a folder only the operator can enter, and the operator deletes it all
	rm -rf "$sroot" && mkdir -m 700 "$sroot" && mkdir -m 777 "$sdir" || exit 1
	program | ctr "$py" - "$today" "$backups" "$prod" "$scratch" "$data" "$settings" || exit 1
	rm -rf "$sroot" && ok=1
	echo "both services stay stopped: run deploy-staging"
}

# a synthetic database holding a row in every scrubbed table with a marker string, and the files of a production volume; no docker, no real data
fixture() {
	"$py" - "$@" <<'PY'
import os, sqlite3, sys

root, day = sys.argv[1:3]
for d in ("backups", "prod/mission-texts", "prod/news", "prod/archive", "prod/photos", "data/photos"):
    os.makedirs(os.path.join(root, d), exist_ok=True)
con = sqlite3.connect(os.path.join(root, "backups", f"state-{day}.db"))
con.executescript("""
CREATE TABLE accounts (id INTEGER PRIMARY KEY, name TEXT);
CREATE TABLE web_sessions (hash TEXT, account_id INTEGER);
CREATE TABLE tokens (hash TEXT, account_id INTEGER);
CREATE TABLE devices (account_id INTEGER, key_jkt TEXT);
CREATE TABLE discord_links (account_id INTEGER, discord_id TEXT, access_token TEXT, refresh_token TEXT);
CREATE TABLE account_ips (account_id INTEGER, ip TEXT);
CREATE TABLE banned_ips (cidr TEXT, reason TEXT);
CREATE TABLE crash_reports (n INTEGER PRIMARY KEY, message TEXT);
CREATE TABLE read_days (account_id INTEGER, day INTEGER);
CREATE TABLE private_messages (id INTEGER PRIMARY KEY, content TEXT);
CREATE TABLE message_reports (id INTEGER PRIMARY KEY, content TEXT);
CREATE TABLE message_blocks (blocker INTEGER, blocked INTEGER);
CREATE TABLE extras (account_id INTEGER, path TEXT, body TEXT);
CREATE TABLE expeditions (id INTEGER PRIMARY KEY, account_id INTEGER, ip TEXT, asn TEXT, country TEXT);
INSERT INTO accounts VALUES (1, 'KEEP-account');
INSERT INTO web_sessions VALUES ('MARKER-cookie', 1);
INSERT INTO tokens VALUES ('MARKER-token', 1);
INSERT INTO devices VALUES (1, 'MARKER-device');
INSERT INTO discord_links VALUES (1, 'KEEP-discord-id', 'MARKER-access', 'MARKER-refresh');
INSERT INTO account_ips VALUES (1, 'MARKER-ip');
INSERT INTO banned_ips VALUES ('MARKER-cidr', 'x');
INSERT INTO crash_reports VALUES (1, 'MARKER-crash');
INSERT INTO read_days VALUES (1, 1);
INSERT INTO message_reports VALUES (1, 'MARKER-report');
INSERT INTO message_blocks VALUES (1, 2);
INSERT INTO extras VALUES (1, 'Chat_conversations.json', 'MARKER-chat-a'), (1, 'Chat_conversation__user_id=2.json', 'MARKER-chat-b'),
    (1, 'authenticated/pages/conversation_9/response.json', 'MARKER-chat-c'), (1, 'Profile.json', 'KEEP-profile');
INSERT INTO expeditions VALUES (1, 1, 'MARKER-ip', 'MARKER-asn', 'MARKER-country');
""")
con.executemany("INSERT INTO private_messages (content) VALUES (?)", [("MARKER-message " + "x" * 200,)] * 500)
con.commit()
con.close()
for f in ("catalogue.json", "avatars.json", "challenges.json", "mission_rules.json", "games.json", "telemetry.jsonl", "mission-texts/en.json", "news/a.png", "archive/archive.db", "photos/p.jpg"):
    open(os.path.join(root, "prod", f), "w").write("file " + f)
open(os.path.join(root, "settings.json"), "w").write('{"upload_min_free_bytes": 1024}')
open(os.path.join(root, "data", "state.db-wal"), "w").write("stale")  # the previous copy's leftovers
open(os.path.join(root, "data", "photos", "p.jpg"), "w").write("stale")
PY
}

selftest() {
	t=$(mktemp -d) || exit 1
	trap 'rm -rf "$t"' EXIT
	py=${PYTHON:-python3}
	ctr() { "$@"; }
	stop() { echo stop >> "$t/calls"; }
	volume() { echo volume >> "$t/calls"; }
	backups=$t/backups prod=$t/prod data=$t/data settings=$t/settings.json sroot=$t/scratch sdir=$t/scratch/work scratch=$t/scratch/work
	bad() { echo "selftest: $*" >&2; exit 1; }
	# production's volumes and settings.json are mounted read-only, each mount on its own line: both volumes are there, and no mount of them or of the settings lacks its read-only flag
	[ "$(grep -v '^[[:space:]]*#' "$0" | grep -o '"web_server[bd][^"]*"' | grep -c ':ro"$')" = 2 ] || bad "a production volume is not mounted, or not read-only"
	! grep -v '^[[:space:]]*#' "$0" | grep -o '"web_server[bd][^"]*"' | grep -v ':ro"$' || bad "a production volume is not read-only"
	[ "$(grep -v '^[[:space:]]*#' "$0" | grep -c -- '--mount "type=bind,src=[$]prod_settings,dst=[$]settings,readonly"')" = 1 ] || bad "production's settings.json is not a read-only bind mount"

	today=20261214
	fixture "$t" 20261214
	( main ) > /dev/null || bad "the reset failed on the fixture"
	[ "$(tr '\n' ' ' < "$t/calls")" = "volume stop " ] || bad "the volume was not made and the services stopped, once"
	[ ! -e "$sroot" ] || bad "the scratch folder is left"
	[ "$(cat "$data/expires-at")" = 2026-12-20T23:00:00Z ] || bad "expires-at is not the backup's date + 7 days - 1 hour"
	"$py" - "$data" <<'PY' || bad "the copy is wrong"
import sqlite3, sys
data = sys.argv[1]
if b"MARKER" in open(data + "/state.db", "rb").read():
    sys.exit("a marker string is in the published file (a deleted-page remnant)")
con = sqlite3.connect(data + "/state.db")
one = lambda q: con.execute(q).fetchall()
assert one("SELECT name FROM accounts") == [("KEEP-account",)]
assert one("SELECT discord_id, access_token, refresh_token FROM discord_links") == [("KEEP-discord-id", None, None)]
assert one("SELECT path FROM extras") == [("Profile.json",)]
assert one("SELECT ip, asn, country FROM expeditions") == [(None, None, None)]
for t in ("web_sessions", "tokens", "devices", "account_ips", "banned_ips", "crash_reports", "read_days", "private_messages", "message_reports", "message_blocks"):
    assert one(f"SELECT COUNT(*) FROM {t}") == [(0,)], t
PY
	for f in catalogue.json avatars.json challenges.json mission_rules.json mission-texts/en.json news/a.png archive/archive.db; do
		[ -f "$data/$f" ] || bad "$f was not copied"
	done
	for f in games.json telemetry.jsonl photos state.db-wal; do
		[ ! -e "$data/$f" ] || bad "$f is in the staging volume"
	done

	# a failure after the scrub (a data file the server cannot play without is missing), a backup too old and too little free disk: nothing stays in the volume or the scratch folder
	rm "$t/prod/catalogue.json"
	echo stale > "$data/state.db-wal"
	( main ) > /dev/null 2>&1 && bad "a missing catalogue.json did not fail the reset"
	[ -z "$(ls -A "$data")" ] && [ ! -e "$sroot" ] || bad "a failed reset left data or the scratch folder"
	echo '{}' > "$t/prod/catalogue.json"
	echo stale > "$data/state.db-wal"
	today=20261217
	( main ) > /dev/null 2>&1 && bad "a backup 3 days old was accepted"
	[ -z "$(ls -A "$data")" ] && [ ! -e "$sroot" ] || bad "a refused reset left data or the scratch folder"
	today=20261214
	echo '{"upload_min_free_bytes": 1152921504606846976}' > "$settings"
	( main ) > /dev/null 2>&1 && bad "a reset that leaves no free disk was accepted"
	[ -z "$(ls -A "$data")" ] && [ ! -e "$sroot" ] || bad "a reset refused for disk left data or the scratch folder"
	echo selftest ok
}

case ${1:-} in
--selftest) selftest; exit;;
'') ;;
*) echo "usage: staging-reset.sh [--selftest]" >&2; exit 2;;
esac
[ -d "$dir" ] || { echo "$dir does not exist" >&2; exit 2; }
if [ -z "${STAGING_LOCKED:-}" ]; then # waits for a roll-out or the other script, never skips; fails loudly after an hour
	env STAGING_LOCKED=1 flock -w 3600 -E 75 "$dir/.lock" sh "$0"
	s=$?
	[ "$s" != 75 ] || echo "staging-reset.sh: $dir/.lock was held for an hour: nothing done" >&2
	exit "$s"
fi
cd "$dir" || exit 2
server_dir=$(sed -n 's/^SERVER_DIR=//p' .env) # the variable the staging compose file reads too
[ -n "$server_dir" ] || { echo "SERVER_DIR is not set in $dir/.env" >&2; exit 2; }
prod_settings=$server_dir/settings.json
today=$(date -u +%Y%m%d)
main
