#!/bin/sh
# Rolls the stack in the current folder (~/web: compose.yml, .env) out to the images of commit $1 (the punch-through image of commit $2, default $1: the last commit that changed server/natpt, so an unchanged natpt is not recreated) and checks it: every container running, the website and the server answering through Caddy
# within $bound seconds of the start, then two real pages answering 200 within 1 s. Otherwise, when the server is what fails, the server that ran was healthy as the roll-out began, the release's rollback level is not higher than its and the previous server image opens the database, puts the WEB_TAG, SERVER_TAG and NATPT_TAG that ran before
# back, starts those and exits 1; in every other case it keeps the new images and exits 1 saying what failed and whether the release is in place (docs/deploy.md, "Deploys").
# After a healthy roll-out it removes the old images (docs/deploy.md, "Images on the VPS"). With ROLLOUT_ID it also records the downtime gap, the cut hunts and the time until /stats/online
# answers under 1 s again (docs/deploy.md, "The roll-out's record"); `rollout.sh wait <ROLLOUT_ID>` prints that record, and `rollout.sh alert <record file>`, on the runner, tells the staff when it is
# over a limit (docs/deploy.md, "The roll-out's alert").
# `rollout.sh rollback [<commit sha being left>]` rolls out the healthy version before the running one in the same way, after it checked that the old server may run on the data
# (docs/deploy.md, "Rollback").
# A started deploy or rollback runs on when the connection to its caller is lost; what it prints, but for the containers' own lines, is also in rollout.log of this folder.
set -u
bound=300 # seconds the server may take from its start to answering, start_period in compose.yml (ci checks they match): about 20 s on the live data, longer on the first start after a schema change or when the personal bests are filled again (88 s seen)
py_image=python:3.12-alpine # the staging scripts use it too
# The record's two reads of the server's data, in $py_image: `snapshot <state.db> <now>` prints the ids of the hunts running, `report <state.db> <record folder> ...` the summary. The database is
# opened read-only and no account is read or printed.
record_py=$(cat <<'PY'
import datetime, re, sqlite3, sys

mode, db = sys.argv[1:3]

def rows(sql, args):
    con = sqlite3.connect(f"file:{db}?mode=ro", uri=True, timeout=5)
    try:
        return con.execute(sql, args).fetchall()
    finally:
        con.close()

if mode == "snapshot":
    # running as /stats/online counts it (State.HEARTBEAT_TIMEOUT): open, with a heartbeat in the last 120 s
    for (hunt,) in rows("SELECT id FROM expeditions WHERE end_ts IS NULL AND last_seen >= ?", [float(sys.argv[3]) - 120]):
        print(hunt)
    sys.exit()

record = sys.argv[3]

def lines(name):
    try:
        with open(f"{record}/{name}", errors="replace") as f:
            return f.read().splitlines()
    except OSError:
        return None

# old.log and new.log: the `docker logs -t` time of each request a server answered, one a line; errors.log: of each 5xx; new.start: of the new container's first line
STAMP = re.compile(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(\.\d+)?Z$")

def answered(name):
    for line in lines(name) or []:
        if m := STAMP.match(line):
            yield datetime.datetime.fromisoformat(m[1] + "+00:00").timestamp() + float(m[2] or 0)

same = lines("same") is not None
last = max(answered("old.log"), default=None)
first = None if same or last is None else min((t for t in answered("new.log") if t > last), default=None)
if same:
    gap = "none: the server container was not replaced"
elif last is None:
    gap = "not measured: no request line of the old server"
elif first is None:
    gap = "not measured: no request line of the new server"
else:
    gap = f"{first - last:.0f} s"

# one `<epoch second> <HTTP status> <seconds taken>` line per probe of /stats/online
probes = [(int(p[0]), p[1] == "200", float(p[2])) for p in (l.split() for l in lines("probes") or []) if len(p) == 3]
answers = [] if first is None else [(t, got and took < 1, got, took) for t, got, took in probes if t >= int(first)]
# one slow 200 between two fast answers is no stall (a recount of the public counts takes one request); two bad probes in a row are
single = [i for i in range(1, len(answers) - 1) if answers[i][2] and not answers[i][1] and answers[i - 1][1] and answers[i + 1][1]]
since = [(t, ok or i in single) for i, (t, ok, got, took) in enumerate(answers)]
fast = None
for t, ok in reversed(since):
    if not ok:
        break
    fast = t
if not since:
    normal = "not measured"
elif fast is None:
    normal = f"not reached: still slow or unanswered {since[-1][0] - last:.0f} s after the last answered request"
else:
    normal = f"{max(fast, first) - last:.0f} s after the last answered request"

hunts = lines("hunts")
running, cut = ("not measured",) * 2 if hunts is None else (len(hunts), "not measured")
watched = since[-1][0] - first if since else 0
if hunts == []:
    cut = 0
elif hunts and first is not None and watched < 150:  # a heartbeat that comes back does so within HEARTBEAT_TIMEOUT
    cut = f"not measured: watched only {watched:.0f} s of the new server"
elif hunts and first is not None:
    # cut: no heartbeat after the old server's last answer, and not ended by its own game (a disconnect ends it later than its last heartbeat; a stale close and a new launch end it there)
    try:
        found = rows(f"SELECT last_seen, end_ts FROM expeditions WHERE id IN ({','.join('?' * len(hunts))})", [int(h) for h in hunts])
        cut = sum(1 for seen, end in found if seen <= last and (end is None or end == seen))
    except sqlite3.Error:
        cut = "not measured: the database could not be read"

start = next(answered("new.start"), None)
if same:
    errors = "none: the server container was not replaced"
elif start is None:
    errors = "not measured"
else:
    errors = sum(t < start + 300 for t in answered("errors.log"))
    # the watch asks /stats/game about every 2 s, so a log that was read in full goes on past the 5 minutes
    seen = max([*answered("new.log"), *answered("errors.log"), start]) - start
    if seen < 270:
        errors = f"at least {errors}, log read in part (covers only {seen:.0f} s)"

sha = (lines("sha") or ["?"])[0][:12]
verdict = (lines("done") or ["had not ended"])[0]
print(f"""### Roll-out record of {sha}: {verdict}

| Measure | Value |
|---|---|
| Gap: last answered request to the new server's first | {gap} |
| Hunts running before / cut | {running} / {cut} |
| `/stats/online` back under 1 s | {normal} |
| 5xx answers in the new server's first 5 minutes | {errors} |"""
      + ("" if not single else f"\n| Single slow answers ignored | {len(single)}, the slowest {max(answers[i][3] for i in single):.1f} s |")
      + ("" if lines("stop") is None else "\n| Watch | ended by a rollback by hand |"))
PY
)
# `rollout.sh wait <ROLLOUT_ID>`: the record of that roll-out, once the measurement has written it, for the deploy run's summary
if [ "${1:-}" = wait ]; then
	record=rollout-record/${2:-}
	# the roll-out of this id is still at work: rollout.pid names the last holder of the lock. Asking takes no lock, which could get a roll-out refused
	coming() { read -r pid id 2> /dev/null < rollout.pid && [ "$id" = "$1" ] && kill -0 "$pid" 2> /dev/null; }
	n=0
	# 33 min: while there is no folder yet, the look at the server and the download (5 min at most); then the measurement, which stops after 25
	while [ "$n" -lt 396 ]; do
		if [ -d "$record" ]; then
			[ ! -f "$record/summary.md" ] || break
		else
			coming "${2:-}" || break
		fi
		sleep 5
		n=$((n + 1))
	done
	# the marker holds the record's heading, so that how that roll-out ended still reaches the alert
	if [ -f "$record.superseded" ]; then cat "$record.superseded"; echo "No roll-out record: the watch was ended by the next roll-out."; exit 0; fi
	cat "$record/summary.md" 2> /dev/null || echo "No roll-out record: nothing was rolled out, another roll-out started, or the measurement did not finish (docs/deploy.md)."
	exit 0
fi
# `rollout.sh measure <record folder> <server container before the roll-out>`: started by record_start beside the roll-out. It follows that container's log until it stops and asks
# /stats/online through Caddy every 2 s until the roll-out has ended, 300 s have passed since and the last 180 s of answers came back under 1 s, one slower 200 between two such answers aside (25 min
# at most), then writes <record folder>/summary.md.
# Its /stats/game requests are in the server's log like any other: leave them out when counting traffic after a deploy.
if [ "${1:-}" = measure ]; then
	record=$2 old=$3
	domain=$(sed -n 's/^SITE_DOMAIN=//p' .env)
	start=$(date +%s)
	# Of `docker logs -t`, only the time of each request line the server answered is kept (`<time> <source> <status> <method> ...`; a 5xx is no answer, its time goes to
	# errors.log for the count): the copies never hold an account, a path or an address, also when the measurement is killed. They are removed when it ends.
	# shellcheck disable=SC2016 # awk's fields
	requests='$3 ~ /^[1-4][0-9][0-9]$/ && $4 ~ /^[A-Z]+$/ {print $1}'
	follower=
	trap '[ -z "$follower" ] || kill "$follower" 2> /dev/null; rm -f "$record/old.pipe" "$record/old.log" "$record/new.log" "$record/errors.log" "$record/new.start"' EXIT
	trap 'exit 1' HUP INT TERM
	mkfifo "$record/old.pipe" || exit 1 # a pipe, so the follower's process id is at hand
	awk "$requests" < "$record/old.pipe" > "$record/old.log" &
	filter=$!
	timeout -k 5 1800 docker logs -f -t --since 150s "$old" > "$record/old.pipe" 2> /dev/null &
	follower=$!
	fast='' ended='' lone=''
	while [ -d "$record" ]; do # gone: the next roll-out started its own record
		now=$(date +%s)
		probe=$(curl -ks -o /dev/null -w '%{http_code} %{time_total}' --max-time 5 --resolve "$domain:443:127.0.0.1" "https://$domain/stats/online")
		echo "$now $probe" >> "$record/probes"
		# a request the server always logs, for the gap: a good /stats/online of the website's host writes no line (#2316)
		curl -ks -o /dev/null --max-time 2 --resolve "$domain:443:127.0.0.1" "https://$domain/stats/game" > /dev/null
		# one slow 200 after a fast answer does not start the count again, two bad probes in a row do (as the record counts)
		case $probe in
			'200 0.'*) fast=${fast:-$now} lone='';;
			'200 '*) if [ -n "$fast" ] && [ -z "$lone" ]; then lone=1; else fast='' lone=''; fi;;
			*) fast='' lone='';;
		esac
		if [ -e "$record/done" ]; then ended=${ended:-$now}; else fast=; fi
		[ ! -e "$record/stop" ] || break # a rollback by hand is about to change the server
		# 300 s after the end: the new server's first 5 minutes are over
		if [ -n "$fast" ] && [ -z "$lone" ] && [ $((now - fast)) -ge 180 ] && [ $((now - ended)) -ge 300 ]; then break; fi
		[ $((now - start)) -lt 1500 ] || break
		sleep 2
	done
	kill "$follower" 2> /dev/null
	wait "$filter"
	follower=
	[ -d "$record" ] || exit 0
	rm -f "$record/old.pipe"
	new=$(timeout -k 5 60 docker compose ps -q server)
	if [ -n "$new" ] && [ "$new" = "$old" ]; then : > "$record/same"; fi
	# shellcheck disable=SC2016 # awk's fields
	timeout -k 5 60 docker logs -t --since "$start" "$new" 2> /dev/null | awk -v first="$record/new.start" -v errors="$record/errors.log" \
		'NR == 1 {print $1 > first}
		# a handler that throws writes no request line, only the line of Kestrel; a failed connect writes both ("0 bytes, no reply"), counted once
		# (not a BadHttpRequestException, which the server answers with a 4xx)
		$2 == "fail:" && $3 == "Microsoft.AspNetCore.Server.Kestrel[13]" {if ($0 !~ /BadHttpRequestException/) print $1 > errors; next}
		$3 ~ /^[1-5][0-9][0-9]$/ && $4 ~ /^[A-Z]+$/ {if ($3 < 500) print $1; else if ($0 !~ / 0 bytes, no reply, /) print $1 > errors}' > "$record/new.log"
	chmod -R a+rX "$record" # the container's user reads it
	timeout -k 5 300 docker run --rm --init --network none --user 1654 -v web_serverdata:/data -v "$PWD/$record:/rec:ro" "$py_image" python -c "$record_py" report /data/state.db /rec > "$record/summary.tmp" ||
		echo "No roll-out record: the report failed (~/web/$record/measure.log)." > "$record/summary.tmp"
	mv "$record/summary.tmp" "$record/summary.md"
	exit 0
fi
# `rollout.sh alert <record file>`: deploy.yml's `record` job runs it on the runner (no .env, no docker). One message to the staff's Discord webhook ($DEPLOY_ALERT_WEBHOOK) when the roll-out did not end healthy, or a number of the
# record is over its limit or was not measured; a message that was not sent is a warning, not a failure (with DEPLOY_ALERT_TEST, which marks the message as a test, it is one).
if [ "${1:-}" = alert ]; then
	file=${2:-}
	row() { awk -F ' [|] ' -v name="| $1" 'index($0, name) == 1 {sub(/ *[|]\r?$/, "", $2); print $2; exit}' "$file"; }
	limit() { case $1 in ''|*[!0-9]*) echo "$2";; *) echo "$1";; esac; }
	seconds_max=$(limit "${DEPLOY_ALERT_SECONDS:-}" 120)
	errors_max=$(limit "${DEPLOY_ALERT_ERRORS:-}" 20)
	cut_max=$(limit "${DEPLOY_ALERT_HUNTS_CUT:-}" 5)
	reasons=
	why() {
		echo "::error::roll-out alert: $1"
		reasons="$reasons
- $1"
	}
	# a watch that was ended on purpose (a rollback by hand, the next roll-out) still judges what it has, only what it could not measure is no reason
	ended=
	if [ -n "$(row Watch)" ] || grep -q 'ended by the next roll-out' "$file" 2> /dev/null; then ended=1; fi
	unmeasured() { [ -n "$ended" ] || why "$1"; }
	gap=$(row Gap)
	verdict=$(sed -n '1s/^### Roll-out record of [^:]*: //p' "$file" 2> /dev/null | tr -d '\r')
	# a roll-out that did not end healthy, whatever the numbers say
	case $verdict in ''|healthy) ;; *) why "roll-out $verdict";; esac
	case $gap in
		'') unmeasured "there is no roll-out record";;
		none:*) ;; # the server was not replaced: nothing to judge
		*)
			# shellcheck disable=SC2016 # the backquotes of the row's name
			normal=$(row '`/stats/online`')
			case $normal in
				[0-9]*) [ "${normal%% *}" -le "$seconds_max" ] || why "/stats/online was back under 1 s only after ${normal%% *} s (limit $seconds_max s)";;
				'not reached'*)
					after=${normal#*unanswered }
					if [ -z "$ended" ] || [ "${after%% *}" -gt "$seconds_max" ]; then why "time until /stats/online is back under 1 s: $normal"; fi;;
				*) unmeasured "time until /stats/online is back under 1 s: ${normal:-not measured}";;
			esac
			cut=$(row 'Hunts running') cut=${cut#* / }
			case $cut in
				''|*[!0-9]*) unmeasured "hunts cut: ${cut:-not measured}";;
				*) [ "$cut" -le "$cut_max" ] || why "$cut hunts cut (limit $cut_max)";;
			esac
			errors=$(row '5xx answers')
			case $errors in
				none:*) ;;
				'at least '*)
					counted=${errors#at least }
					if [ "${counted%%,*}" -gt "$errors_max" ]; then why "5xx answers in the first 5 minutes: $errors (limit $errors_max)"; else unmeasured "5xx answers in the first 5 minutes: $errors"; fi;;
				''|*[!0-9]*) unmeasured "5xx answers in the first 5 minutes: ${errors:-not measured}";;
				*) [ "$errors" -le "$errors_max" ] || why "$errors 5xx answers in the first 5 minutes (limit $errors_max)";;
			esac;;
	esac
	[ -n "$reasons" ] || { echo "no limit crossed"; exit 0; }
	lost() {
		if [ -n "${DEPLOY_ALERT_TEST:-}" ]; then echo "::error::$1"; exit 1; fi
		echo "::warning::$1"
		exit 0
	}
	[ -n "${DEPLOY_ALERT_WEBHOOK:-}" ] || lost "the alert was not sent: the DEPLOY_ALERT_WEBHOOK secret is not set"
	short=$(printf %.12s "${SHA:-}")
	message="Deploy alert: ${TAG:-?} ($short)${verdict:+, roll-out $verdict}$reasons
Run: ${RUN_URL:-?}
On the VPS, also after a lost connection: ~/web/rollout.log"
	# without a record nothing may have been rolled out, and after a watch ended on purpose somebody is already at it
	if [ -n "$gap" ] && [ -z "$ended" ]; then
		case $verdict in
			'rolled back to the previous images') ;; # needs no command
			# the roll-out found no version that is safe to put back
			'failed, nothing put back'*) message="$message
The version before was not put back, and \`rollout.sh rollback\` is no way back here. The end of the run's roll-out log says why and what to do.";;
			# the runner cannot know whether the version before may open the data or starts at all, so no promise
			*) message="$message
To go back to the version before, on the VPS: \`cd ~/web && sh rollout.sh rollback $short\`. Read the end of the run's roll-out log first: the command stops the running server. It refuses, and says why, only when the notes on the VPS rule that version out.";;
		esac
	fi
	[ -z "${DEPLOY_ALERT_TEST:-}" ] || message="TEST, nothing happened. $message"
	body=$(mktemp) || lost "the alert was not sent: its text could not be written"
	printf %s "$message" | jq -Rs '{content: ., allowed_mentions: {parse: []}}' > "$body"
	# the URL is the secret: given in a config on stdin, not on the command line, and stderr is dropped, since curl's errors may name it. Only Discord's 204 counts as sent.
	code=$(printf 'url = "%s"\n' "$DEPLOY_ALERT_WEBHOOK" | curl -K - -sS --retry 2 --max-time 20 -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' --data-binary "@$body" 2> /dev/null)
	rm -f "$body"
	[ "$code" = 204 ] || lost "the alert was not sent: Discord did not take it (status ${code:-000})"
	echo "alert sent"
	exit 0
fi
usage() { echo "usage: rollout.sh <commit sha> [<natpt commit sha>] | rollout.sh rollback [<commit sha being left>]" >&2; exit 2; }
mode=deploy
if [ "${1:-}" = rollback ]; then
	mode=rollback from=${2:-}
	case $from in *[!0-9a-f]*) usage;; esac
else
	sha=${1:-}
	natpt=${2:-$sha}
	case $sha in '') usage;; esac
	case $sha$natpt in *[!0-9a-f]*) usage;; esac
fi
# typed into a terminal on the VPS, `docker compose exec -T` and `run -T` under `timeout` would read the terminal and be stopped
exec < /dev/null
domain=$(sed -n 's/^SITE_DOMAIN=//p' .env)
[ -n "$domain" ] || { echo "SITE_DOMAIN is not set in .env" >&2; exit 2; }
# one roll-out at a time (#2110): a rollback by hand and a deploy, or two of either, would write .env and recreate containers under each other
exec 9>> rollout.lock
flock -n 9 || { echo "::error::another roll-out is running in this folder: nothing changed"; exit 1; }
# `wait` reads this while the roll-out of its id has no record's folder yet
echo "$$ ${ROLLOUT_ID:-}" > rollout.pid
# A lost terminal (HUP) is no request to stop; Ctrl+C and TERM are. Nor is a lost connection (#2395): until the pipe below the script changes nothing, and a print that fails must not end it.
trap '' HUP PIPE
# start_*: what .env holds now, and all that is written back when nothing was replaced. back*: the way back when the new server fails; it differs only when a release is run again (below).
start_tags=$(grep -E '^(WEB|SERVER|NATPT)_TAG=' .env)
start_server=$(printf '%s\n' "$start_tags" | sed -n 's/^SERVER_TAG=//p')
# The rollback level (#2110): deploy/rollback-level of a version's commit, raised when an older server must not run on the data a newer one wrote. .env holds the running version's
# (SERVER_LEVEL, also when that version failed its checks), `versions` in its fourth column the healthy ones'. Empty: unknown.
level_of() { awk -v s="$1" '$2 == s && $4 ~ /^[0-9]+$/ {l = $4} END {print l}' versions 2> /dev/null; }
listed() { awk -v s="$1" 'NF >= 3 && $2 == s {f = 1} END {exit !f}' versions 2> /dev/null; }
# What ran directly before (#2110): `replaced` holds "<version> <the one it replaced> <its natpt> <its level or ->" of the last roll-out that changed the version, then "down" when the replaced server was not healthy as that roll-out began, then
# "rollback" while a rollback to <version> is not healthy yet, and "<version> - - -" once the server went back to an earlier one. `versions` cannot say it: a release that was only slow is not listed there.
was=$(cat replaced 2> /dev/null)
read -r r_to r_from r_natpt r_level r_state <<-EOF
	$was
EOF
[ -n "${r_level:-}" ] || r_to= # an incomplete note records nothing
# written beside and moved: a full disk keeps the old one
note() { cat > replaced.new && mv replaced.new replaced; }
# start_level: what stays in .env with the running version. Listed: `versions` counts. known_level: the running version's level as far as it is sure, for what is compared and for the way back. A
# version that is not listed has only the SERVER_LEVEL line, and that line stays behind when the tags are changed by hand or by a roll-out from before levels were recorded: it counts when the
# last roll-out was of this version; the note's level when it is the one that roll-out replaced; else unknown.
if listed "$start_server"; then start_level=$(level_of "$start_server"); known_level=$start_level
else
	start_level=$(sed -n 's/^SERVER_LEVEL=//p' .env)
	if [ "${r_to:-}" = "$start_server" ]; then known_level=$start_level
	elif [ "${r_from:-}" = "$start_server" ]; then known_level=${r_level#-}
	else known_level=
	fi
fi
# The server of the version in .env as it is now, before anything changes: only a healthy one is a way back by itself. A note on an earlier roll-out could not say it: a run may have been cut off,
# a slow server gets healthy later, an operator starts one by hand. The container's image says which version runs: .env may name one that never started (a failed `up -d`, a power loss during the
# pull). One that is just starting (restarted by hand, after a reboot) gets up to 60 s.
up_now=
n=0
while :; do
	seen=$(timeout -k 5 10 docker inspect -f '{{.State.Status}} {{with .State.Health}}{{.Status}}{{end}} {{.Config.Image}}' "$(timeout -k 5 10 docker compose ps -q server)" 2> /dev/null)
	case $seen in "running starting "*) [ "$n" -lt 12 ] || break; n=$((n + 1)); sleep 5;; *) break;; esac
done
case $seen in "running healthy "*":$start_server") up_now=1;; esac
back=$start_tags back_server=$start_server back_level=$known_level noback=
# what the lines for the operator say about going back
advice="the previous images only with the database copy from before the deploy when the new server migrated it"
keep_off() { advice="do not start $1 on this data, even when the schema number is the same: go back only with the database copy from before the deploy"; }
# the way back was not healthy itself: $1, the version it is, and $2, which was rolled out over it. A rollback by tag checks no level, so the line says when the copy is needed.
down_advice() { advice="$1 was not healthy when $2 was rolled out: go back only to an earlier version of ~/web/versions, by its tag, and to one with a lower rollback level, or none recorded, only with the database copy from before the first deploy that raised it"; }
# the KEY=value lines on stdin and the level $1 (empty: none) into .env in one write, so that a script stopped on the way does not leave the tags of one version with the level of another
set_env() {
	script=
	grep -q '^SERVER_LEVEL=' .env && script="s/^SERVER_LEVEL=.*/SERVER_LEVEL=$1/"
	[ -n "$1" ] || script='/^SERVER_LEVEL=/d'
	while IFS='=' read -r k v; do
		[ "$k" != SERVER_TAG ] || [ -z "$1" ] || grep -q '^SERVER_LEVEL=' .env || v="$v\\nSERVER_LEVEL=$1"
		script="$script
s/^$k=.*/$k=$v/"
	done
	sed -i "$script" .env
}
if [ "$mode" = rollback ]; then
	refuse() { echo "::error::no rollback, nothing changed: $1"; exit 1; }
	# a rollback that was cut off, or left its target failing, goes on: the way back is still the version it started from
	unfinished=
	if [ "${r_state%rollback}" != "$r_state" ] && { [ "$r_to" = "$start_server" ] || [ "$r_from" = "$start_server" ]; }; then
		back_server=$r_from
		back=$(printf '%s\n' "WEB_TAG=$r_from" "SERVER_TAG=$r_from" "NATPT_TAG=$r_natpt")
		back_level=${r_level#-}
		sha=$r_to
		unfinished=1
	else
		choose="Healthy versions, oldest first: $(awk 'NF >= 3 {printf "%s ", $2}' versions 2> /dev/null); to go to one of them, deploy it by tag (docs/deploy.md, \"Rollback\")"
		[ "${r_to:-}" = "$back_server" ] || refuse "it is not recorded what ran directly before $back_server (the last roll-out did not stay, or is older than this command). $choose"
		[ "$r_from" != - ] || refuse "what ran before the running $back_server is not noted: it is an earlier version rolled out again. $choose"
		sha=$r_from
	fi
	case $back_server in
		"$from"*) ;;
		*)
			[ -z "$unfinished" ] || refuse "the rollback from $back_server to $sha is not finished (SERVER_TAG in .env is what was last started): finish it with sh rollout.sh rollback $back_server"
			refuse "the server runs $back_server, not $from";;
	esac
	read -r natpt level <<-EOF
		$(awk -v s="$sha" 'NF >= 3 && $2 == s {n = $3; l = $4} END {print n, l}' versions 2> /dev/null)
	EOF
	[ -n "$natpt" ] || refuse "$sha ran directly before $back_server but never passed its checks. ${choose:-}"
	running_level=$(level_of "$back_server")
	running_level=${running_level:-$back_level}
	case $level in ''|*[!0-9]*) refuse "the rollback level of $sha is not recorded: docs/deploy.md, \"Rollback\", says whether it can still go back on today's data";; esac
	case $running_level in ''|*[!0-9]*) refuse "the rollback level of the running $back_server is not recorded (docs/deploy.md, \"Rollback\")";; esac
	[ "$level" -ge "$running_level" ] || refuse "$sha (rollback level $level) must not run on the data of $back_server (level $running_level): see the notes of the releases in between and docs/deploy.md, \"Rollback\""
	# after the levels, whose refusal says more; "down rollback" is about the version being left
	[ "$r_state" != down ] || { down_advice "$sha" "$back_server"; refuse "$advice"; }
	echo "rolling back from $back_server to $sha"
else
	# the file deploy.yml copied belongs to this commit only in its own run (ROLLOUT_ID); by hand, what is recorded for it
	level=$(level_of "$sha")
	[ -n "$level" ] || [ "$sha" != "$start_server" ] || level=$start_level
	[ -n "$level" ] || [ -z "${ROLLOUT_ID:-}" ] || level=$(cat rollback-level 2> /dev/null)
	case $level in *[!0-9]*) level=;; esac
	# .env already names $sha, which never passed its checks and is down now: a roll-out of it was cut off or left in place, and the way back is what ran before it, not itself. It may have served
	# players for days, so only to a version that was healthy then and whose rollback level is not lower (none recorded for it: 1, as below; none for $sha: not on a repeated run). A healthy
	# $sha is its own way back.
	if [ "$sha" = "$start_server" ] && [ -z "$up_now" ] && [ "${r_to:-}" = "$sha" ] && [ "${r_state:-down}" = down ] && [ "$r_from" != - ] && ! listed "$sha"; then
		older_level=${r_level#-}
		if [ "$r_state" = down ]; then
			noback="$r_from ran before it, but its server was not healthy then, so it is no way back"
			down_advice "$r_from" "$sha"
		elif [ "${older_level:-1}" -ge "$start_level" ] 2> /dev/null; then
			back_server=$r_from
			back=$(printf '%s\n' "WEB_TAG=$r_from" "SERVER_TAG=$r_from" "NATPT_TAG=$r_natpt")
			back_level=${r_level#-}
		else
			noback="$r_from ran before it, but its rollback level (${r_level:--}) is not known to be at least the one of $sha (${start_level:--}), see docs/deploy.md, \"Rollback\""
			keep_off "$r_from"
		fi
	elif [ "$sha" != "$start_server" ]; then
		# a release with a higher level may write what the running server must not run on, so it is not put back when the release fails. No level recorded for the running version: it is
		# from before any was, so 1, the number deploy/rollback-level began with.
		running_level=${known_level:-1}
		if [ -n "$level" ] && [ "$level" -gt "$running_level" ]; then
			noback="$start_server ran before it, but the rollback level of $sha ($level) is higher than the one it ran at ($running_level): it may have changed the stored data, see docs/deploy.md, \"Rollback\""
			keep_off "$start_server"
		fi
	fi
fi
# a release that is its own way back is started again as .env has it
[ "$back_server" != "$sha" ] || back_level=$start_level
# The way back must have been healthy: seen now when .env names it, else what the note says of the start of the roll-out that replaced it
if [ "$back_server" != "$sha" ]; then
	was_down=
	if [ "$back_server" = "$start_server" ]; then [ -n "$up_now" ] || was_down=1
	else case $r_state in *down*) was_down=1;; esac
	fi
	if [ -n "$was_down" ]; then
		noback="${noback:-$back_server ran before it, but its server was not healthy when this roll-out began, so it is no way back}"
		down_advice "$back_server" "$sha"
	fi
fi
new=$(printf '%s\n' "WEB_TAG=$sha" "SERVER_TAG=$sha" "NATPT_TAG=$natpt")
# set while the server is stopped for the probe: whatever ends the script then (an error, Ctrl+C, TERM) removes the probe and starts the server it stopped
stopped=
# set from the first write of the new state until the first `up -d`: whatever ends the script then puts .env and `replaced` back, since nothing runs the new version yet
unstarted=
restore() { printf '%s\n' "$start_tags" | set_env "$start_level"; printf '%s\n' "$was" | note; }
# the process that downloads the images (empty: none), which a signal to the script alone does not reach
pulling=
# the folder of this roll-out's record (empty: none), and how the roll-out ended, for it
record=
verdict='failed (see the log of the deploy job)'
# From here on things change, and the roll-out runs to its end whatever happens to the connection of its caller (#2395): the script writes to a pipe of its own, which `tee` copies into
# rollout.log and to the caller, so a caller that is gone fails one of tee's writes (-p), never one of this script or of its commands. Ignoring SIGPIPE would not do: a Go program, like
# `docker compose`, dies of a write to a closed stdout or stderr all the same, between the stop of a container and the start of the next. /dev/null: tee ends with its last output, and a
# full disk can take rollout.log away. A refusal above leaves the log of the roll-out before it.
began=$(date -u '+%F %T UTC')
rm -f rollout.pipe
mkfifo rollout.pipe || { echo "::error::cannot make ~/web/rollout.pipe: nothing changed"; exit 1; }
exec 8>&1 # the caller itself, for to_caller
(umask 077; exec tee -p rollout.log /dev/null) < rollout.pipe 8>&- 9>&- &
tee_pid=$!
exec > rollout.pipe 2>&1 < /dev/null
rm rollout.pipe
leaving=
[ "$mode" != rollback ] || leaving=" from $back_server"
echo "== $began $mode $sha $natpt$leaving${ROLLOUT_ID:+ ROLLOUT_ID=$ROLLOUT_ID}"
# the last line of the trap: the script ends only when tee has written what is left
trap '[ -z "$pulling" ] || kill "$pulling" 2> /dev/null; [ -z "$unstarted" ] || restore; [ -z "$stopped" ] || { docker rm -f rollout-probe; docker compose start server; } > /dev/null 2>&1; [ -z "$record" ] || echo "$verdict" > "$record/done"
exec > /dev/null 2>&1 8>&-; wait "$tee_pid"' EXIT
trap 'exit 1' INT TERM PIPE

# the services that are not running (restarting, exited) or whose own health check says so
bad() { docker compose ps -a --format '{{.Service}} {{.State}} {{.Health}}' | awk '$2 != "running" || $3 == "starting" || $3 == "unhealthy" {print $1}'; }
server_healthy() { docker compose ps -a --format '{{.Service}} {{.State}} {{.Health}}' | grep -qx 'server running healthy'; }
# Caddy answers on this host with the site's Host header and its origin certificate (not trusted here): anything but a failed dial or Caddy's 502/503/504 counts.
# So a green roll-out proves neither that the certificate covers *.<domain> (else Cloudflare answers players 526) nor that /stats/game serves (a 404 passes: offline_mode not false, no connect sample).
answers() { # host path
	code=$(curl -ks -o /dev/null -w '%{http_code}' --max-time 5 --resolve "$1:443:127.0.0.1" "https://$1$2") || return 1
	case $code in 000|502|503|504) return 1;; esac
}
healthy() { [ -z "$(bad)" ] && answers "$domain" / && answers "$domain" /stats/game && answers "play.$domain" /; } # the website, the server's own path, the game's direct host
# what healthy, and then ready, finds wrong
failing() { bad; for u in "$domain/" "$domain/stats/game" "play.$domain/"; do answers "${u%%/*}" "/${u#*/}" || echo "https://$u"; done; [ -z "$slow" ] || echo "$slow"; }
# Ready for players (#2108): /news, which reads the database on every request, and /stats/online, the page players see, each answer 200 within 1 s, three rounds in a row, 5 s apart. It asks
# until $end; rounds in a row that began before it may finish. $slow names the pages of the last round that did not.
ready() {
	good=0
	while :; do
		slow=
		for path in /news /stats/online; do
			probe=$(curl -ks -o /dev/null -w '%{http_code} %{time_total}' --max-time 5 --resolve "$domain:443:127.0.0.1" "https://$domain$path")
			case $probe in '200 0.'*) ;; *) slow="$slow${slow:+ }https://$domain$path (status ${probe% *} after ${probe#* } s)";; esac
		done
		if [ -z "$slow" ]; then good=$((good + 1)); else good=0; echo "not ready yet: $slow"; fi # a line a round, so a slow server is not minutes of silence
		[ "$good" -lt 3 ] || return 0
		[ "$good" -gt 0 ] || [ "$(date +%s)" -lt "$end" ] || return 1
		sleep 5
	done
}
# The server first, alone (#2101): one `up -d` stops the old server, recreates every other changed container and only then starts the new one. The second command decides (it waits for the
# server's health check), so a failed first one does not, but the server may stay stopped until the second one starts it. -k: the server is down here, a client that ignores SIGTERM must not hold it.
up() {
	timeout -k 5 90 docker compose up -d --no-deps server || echo "::warning::recreating the server alone failed or took over 90 s (exit $?): the up -d of the whole stack decides"
	timeout -k 5 $((bound + 60)) docker compose up -d
}
# the new tags: up -d, the Caddy reload even when up -d failed (new images that answer late run with the new Caddyfile), then the checks every 5 s until $bound s after the start
start() {
	end=$(($(date +%s) + bound))
	slow=
	up; ok=$?
	stopped=
	timeout 60 docker compose exec -T caddy caddy reload --config /etc/caddy/Caddyfile || ok=1
	if [ "$ok" != 0 ]; then
		# a server that is still loading is not judged yet: it may be in its schema step, and only its health says whether it is what fails
		while docker compose ps -a --format '{{.Service}} {{.State}} {{.Health}}' | grep -qx 'server running starting' && [ "$(date +%s)" -lt "$end" ]; do sleep 5; done
		return 1
	fi
	until healthy; do [ "$(date +%s)" -lt "$end" ] || return 1; sleep 5; done
	ready
}
# What a container printed can name players. With ROLLOUT_ID the caller is the workflow, whose run log is public: none of it is printed, only the command that shows it on the VPS (the
# journal keeps those lines, 30 days at most). By hand it goes to the caller only, through its own descriptor, never into rollout.log, which nothing ages out; a caller that is gone, or that
# stopped reading, costs these lines and nothing else. In a subshell: dash points the script's own stderr where the command's goes until it ends, and writes "Killed" there.
to_caller() { (exec timeout -k 5 30 "$@" >&8 2>&1); }
journal_hint() { echo "  container lines can name players, so the public run log doesn't show them and rollout.log doesn't keep them: journalctl --since '$began'$1"; } # $1: the containers' CONTAINER_NAME= matches
logs() { # what failed and the logs of the failed containers, before an up -d recreates them
	what=$(failing | tr '\n' ' ')
	what=${what% }
	what=${what:-up -d or the Caddy reload}
	echo "::error::the roll-out of $sha is not healthy: $what"
	failed=$(bad | tr '\n' ' ')
	names=
	for service in ${failed:-web server caddy}; do names="$names CONTAINER_NAME=web-$service-1"; done
	# shellcheck disable=SC2086 # a list of service names
	[ -n "${ROLLOUT_ID:-}" ] || to_caller docker compose logs --no-color --tail 30 ${failed:-web server caddy}
	journal_hint "$names"
}
manual() {
	echo "  docker compose ps && docker compose logs --tail 100 <service>   # why it fails"
	echo "  docker compose up -d && docker compose exec -T caddy caddy reload --config /etc/caddy/Caddyfile   # the new images again once that is fixed"
	echo "  docker compose restart server   # a server that hangs: up -d leaves its running container alone"
	echo "  $advice: docs/deploy.md, \"Rollback\""
}
# what the operator does with a release that runs: when only slow pages are left, finishing needs no restart, while running the deploy job again can restart the server (it rebuilds the images)
left() {
	if [ -z "$slow" ] || [ "$what" != "$slow" ]; then manual; return; fi
	if [ "$mode" = rollback ]; then
		echo "  once the pages are fast, finish without a restart: cd ~/web && sh rollout.sh $sha $natpt"
		return
	fi
	echo "  do NOT re-run the deploy job: it can restart the server. Once the pages are fast, finish without a restart, then run the discord-release-threads workflow with the tag:"
	echo "  cd ~/web && sh rollout.sh $sha $natpt"
}

# Of each of the three repositories, the images of the running version and of the two that ran before it stay; its other tags go. Only after a healthy roll-out, and nothing here fails it.
# `versions` in this folder lists the healthy roll-outs, "<web tag> <server tag> <natpt tag>", oldest first.
retain() {
	history=$(cat versions 2> /dev/null)
	{ [ -z "$history" ] || printf '%s\n' "$history"; printf '%s %s %s%s\n' "$sha" "$sha" "$natpt" "${level:+ $level}"; } | tail -n 20 > versions.new && mv versions.new versions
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
			printf '%s\n' "$back" | sed -n "s/^${part}_TAG=/o /p"
			printf '%s\n' "$history" | awk -v c="$column" 'NF >= 3 {v[++n] = $c} END {while (n) print "o", v[n--]}'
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

# The record of this roll-out: the hunts running and the server container now, then the measurement in the background, where neither its failure nor its time reaches the roll-out.
# Every command here is bounded, a client that ignores SIGTERM too (-k; --init lets it end the python in the container); a failed one leaves its value "not measured".
record_start() {
	case ${ROLLOUT_ID:-} in ''|*[!0-9-]*) return;; esac
	# a measurement that still runs ends when its folder goes; a marker tells its `wait` why, with the record's heading when that roll-out had ended
	for measured in rollout-record/*; do
		if [ -d "$measured" ] && [ ! -f "$measured/summary.md" ]; then
			heading=
			[ ! -f "$measured/done" ] || heading="### Roll-out record of $(cut -c1-12 "$measured/sha"): $(cat "$measured/done")"
			rm -rf "$measured"
			echo "$heading" > "$measured.superseded"
		else
			rm -rf "$measured"
		fi
	done
	mkdir -p "rollout-record/$ROLLOUT_ID" || return
	record=rollout-record/$ROLLOUT_ID
	echo "$sha" > "$record/sha"
	cp "$0" "$record/rollout.sh" # the next deploy's scp overwrites $0 while the measurement may still run
	old=$(timeout -k 5 10 docker compose ps -q server)
	# a host without the image gets it now, before the server stops: without it the hunts are not measured, and that alerts
	timeout -k 5 15 docker image inspect "$py_image" > /dev/null 2>&1 || timeout -k 5 90 docker pull -q "$py_image" > /dev/null 2>&1
	if timeout -k 5 15 docker run --rm --init --pull never --network none --user 1654 -v web_serverdata:/data "$py_image" python -c "$record_py" snapshot /data/state.db "$(date +%s)" > "$record/hunts.tmp"; then
		mv "$record/hunts.tmp" "$record/hunts"
	fi
	nohup sh "$record/rollout.sh" measure "$record" "$old" > "$record/measure.log" 2>&1 < /dev/null 8>&- 9>&- & # without the lock and the caller's connection: it outlives the roll-out
}
# the three images of the version to roll back to are on the host
have_images() {
	for image in "WEB $sha" "SERVER $sha" "NATPT $natpt"; do
		timeout 60 docker image inspect "$(sed -n "s/^${image% *}_IMAGE=//p" .env):${image#* }" > /dev/null 2>&1 || return 1
	done
}

# the measurement of the release being left ends now, on its server, before anything changes that
if [ "$mode" = rollback ]; then
	for measured in rollout-record/*/; do
		if [ ! -d "$measured" ] || [ -f "${measured}summary.md" ]; then continue; fi
		: > "${measured}stop"
		n=0
		while [ ! -f "${measured}summary.md" ] && [ "$n" -lt 30 ]; do sleep 2; n=$((n + 1)); done
	done
fi
back_natpt=$(printf '%s\n' "$back" | sed -n 's/^NATPT_TAG=//p')
unwritten() { echo "::error::cannot write .env or replaced in ~/web (a full disk?): nothing was recreated"; exit 1; }
unstarted=1
down=
if [ -n "${was_down:-}" ]; then down=' down'; fi
if [ "$mode" = rollback ]; then
	echo "$sha $back_server $back_natpt ${back_level:--}$down rollback" | note || unwritten
elif [ "$sha" != "$back_server" ]; then
	# an earlier healthy version rolled out again is going back, so nothing is "before" it
	if listed "$sha"; then echo "$sha - - -"; else echo "$sha $back_server $back_natpt ${back_level:--}$down"; fi | note || unwritten
fi
printf '%s\n' "$new" | set_env "$level"
# a failed write must not be taken for a roll-out: compose would run what .env still names, pass the checks and report success
for line in $new ${level:+SERVER_LEVEL=$level}; do grep -qxF "$line" .env || unwritten; done
# a rollback to images the host still has needs no registry
if [ "$mode" != rollback ] || ! have_images; then
	# bounded, since a caller that gives up no longer ends it and it holds the lock. In the background, because a shell runs a trap only after a command in the foreground has ended
	timeout -k 5 300 docker compose pull &
	pulling=$!
	wait "$pulling"
	pulled=$?
	pulling=
	[ "$pulled" = 0 ] || { restore; unstarted=; echo "::error::cannot pull the images of $sha: nothing changed"; exit 1; }
fi
record_start
unstarted=
if start; then
	verdict=healthy
	case $(cat replaced 2> /dev/null) in "$sha "*" rollback") echo "$sha - - -" | note;; esac
	docker image prune -f
	retain
	[ "$mode" != rollback ] || echo "::notice::rolled back from $back_server to $sha (the compose.yml and Caddyfile stay those of the newer release)"
	exit 0
fi
logs
if server_healthy; then # the new server runs (its pages may be slow) and may have migrated the database: it stays, and so do the images that fail beside it
	if [ "$mode" = rollback ]; then
		echo "::error::rolled back to $sha and its server runs, but $what still fails $bound s after the start. On the VPS, in ~/web:"
	else
		echo "::error::nothing rolled back: the server of $sha runs and is healthy (it may have migrated the database), what fails is $what. On the VPS, in ~/web:"
	fi
	left
	exit 1
fi
if [ -n "$noback" ]; then
	verdict='failed, nothing put back (see the log of the deploy job)' # its own words: a rollback by hand is no next step here
	echo "::error::the server of $sha fails and nothing is put back, .env stays on it: $noback. On the VPS, in ~/web:"
	manual
	exit 1
fi
# how the messages call the two sides: in a rollback "previous" would mean the release being left
older="the previous server" older_images="the previous images" newer="the new server"
[ "$mode" != rollback ] || older="the server of $back_server" older_images="the images of $back_server" newer="the server of $sha"
# The server is what fails. The previous server image opens the database once, alone (the new server stopped, so it waits for no one), with its tag in the probe's environment only: .env keeps
# the new tags until a rollback is certain. The command only reads (an image from before #2201 also runs its start-up passes, which change nothing its own next start would not). Exit 0: the
# database is not migrated; "the database is from a newer server" (the schema check in Store, pinned by AdminMigrateTests): migrated; anything else (a timeout, a container that cannot start,
# a locked database, a settings error): unknown, so no rollback either.
stopped=1
timeout 60 docker compose stop server
probe=$(SERVER_TAG=$back_server timeout 120 docker compose run --rm --no-deps -T --name rollout-probe --entrypoint dotnet server-backup server.dll admin news list 2>&1); status=$?
docker rm -f rollout-probe > /dev/null 2>&1 # timeout stops the compose client, not always its container
if [ "$status" = 0 ]; then
	# only the images: the new compose.yml and Caddyfile stay, so a release must keep working with the next one's files
	# a healthy version run again, or a rollback finished by hand: the way back is the release itself
	if [ "$back_server" = "$sha" ]; then echo "::error::$sha opens the database: starting it again"; else echo "::error::$older opens the database: back to $older_images"; fi
	printf '%s\n' "$back" | set_env "$back_level"
	# shellcheck disable=SC2086 # KEY=value words without spaces
	for line in $back; do
		grep -qxF "$line" .env || { echo "::error::cannot write .env (a full disk?): $older_images start with their tags given to compose; put these into ~/web/.env before the next docker compose command:" $back; break; }
	done
	# the environment wins over .env
	# shellcheck disable=SC2086,SC2163 # each word is KEY=value
	export $back
	[ "$mode" != rollback ] || printf '%s\n' "$was" | note
	up; stopped=
	if [ "$back_server" != "$sha" ]; then
		verdict='rolled back to the previous images'
	else
		# nothing checks it again, so the operator gets the commands
		echo "  should it fail again, on the VPS, in ~/web:"
		manual
	fi
	exit 1
fi
if printf '%s\n' "$probe" | grep -q 'the database is from a newer server'; then
	echo "::error::no rollback: $newer migrated the database and $older refuses it; starting $sha again"
else
	echo "::error::no rollback: $older could not be checked on the database (exit $status), so $newer may have migrated it; starting $sha again. The check printed:"
	[ -n "${ROLLOUT_ID:-}" ] || printf '%s\n' "$probe" | to_caller tail -20
	journal_hint ' CONTAINER_NAME=rollout-probe'
	# compose's own words cannot be told from the container's, which can name players
	echo "  no lines there? Then the check's container never started; compose's reason is printed only when the script runs by hand"
fi
if start; then
	echo "::error::the release $sha is in place and healthy after a second start; the first start's logs above say why it failed"
	verdict='in place after a second start'
	exit 1
fi
logs
if server_healthy; then
	echo "::error::the release $sha runs, and $older_images were not put back, but $what still fails $bound s after the second start. On the VPS, in ~/web:"
else
	echo "::error::the release $sha is NOT in place and $older_images were not put back: $what still fails $bound s after the second start. On the VPS, in ~/web:"
fi
if server_healthy; then left; else manual; fi
exit 1
