#!/bin/sh
# Test of hr-launch.sh on made-up command lines: sh tools/linux/hr-launch.test.sh
set -u

tmp=$(mktemp -d) || exit 1
trap 'rm -rf "$tmp"' EXIT

# A copy of the script with a launcher next to it, and a stand-in wrapper that prints what it was started with.
dir="$tmp/hr tools"
mkdir "$dir"
cp "$(dirname -- "$0")/hr-launch.sh" "$dir/"
script="$dir/hr-launch.sh"
launcher="$dir/resurgence-launcher.exe"
: >"$launcher"
: >"$tmp/other launcher.exe"
stub="$tmp/stub wrapper"
printf '%s\n' '#!/bin/sh' 'printf "%s\n" started "$@"' >"$stub"
chmod +x "$stub"
unset HR_LAUNCHER
export HR_DRY_RUN=1
failed=0

lines() { printf '%s\n' "$@"; }
launch() { sh "$script" "$@"; }
from_root() { cd / && sh "$script" "$@"; }

# check <case> <exit status> <expected output of both streams> <command...>
check() {
    name=$1 status=$2 want=$3
    shift 3
    rc=0
    got=$("$@" 2>&1) || rc=$?
    if [ "$rc" = "$status" ] && [ "$got" = "$want" ]; then
        printf 'ok %s\n' "$name"
    else
        printf 'FAIL %s (exit %s, expected %s)\n' "$name" "$rc" "$status"
        printf '%s\n' "$want" >"$tmp/want"
        printf '%s\n' "$got" | diff "$tmp/want" -
        failed=1
    fi
}

steam=/home/player/.steam/steam
apps="$steam/steamapps/common"
set -- "$steam/ubuntu12_32/reaper" SteamLaunch AppId=1 -- "$steam/ubuntu12_32/steam-launch-wrapper" -- \
    "$apps/SteamLinuxRuntime_sniper/_v2-entry-point" --verb=waitforexitandrun -- "$apps/Proton 9.0/proton" waitforexitandrun
check 'full Steam chain' 0 "$(lines "$@" "$launcher" --browser 'Z:\home\player\.steam\steam\steamapps\common\The Game\launcher\start.exe')" \
    launch "$@" "$apps/The Game/launcher/start.exe"

check 'verb run' 0 "$(lines /opt/proton run "$launcher" --browser 'Z:\home\player\The Game\start.exe')" \
    launch /opt/proton run '/home/player/The Game/start.exe'

check 'a verb before -- is not the program' 0 "$(lines /opt/outer run -- "$launcher" --browser 'Z:\g\start.exe')" \
    launch /opt/outer run -- /g/start.exe

check 'no verb, upper-case .EXE' 0 "$(lines /usr/bin/env "$launcher" --browser 'Z:\home\player\The Game\START.EXE')" \
    launch /usr/bin/env '/home/player/The Game/START.EXE' -x

check "the game's arguments are dropped" 0 "$(lines /opt/proton waitforexitandrun "$launcher" --browser 'Z:\g\start.exe')" \
    launch /opt/proton waitforexitandrun /g/start.exe -windowed '-name=a b' /g/other.exe run

check 'relative program' 0 "$(lines /opt/proton run "$launcher" --browser 'Z:\home\player\start.exe')" \
    from_root /opt/proton run ./home/player/start.exe

check 'HR_LAUNCHER' 0 "$(lines /opt/proton run "$tmp/other launcher.exe" --browser 'Z:\g\start.exe')" \
    env HR_LAUNCHER="$tmp/other launcher.exe" sh "$script" /opt/proton run /g/start.exe

check '$, * and quotes survive' 0 "$(lines '/opt/a $b/*' '"c" d' run "$launcher" --browser 'Z:\home\$HOME *\st$1 "art".exe')" \
    launch '/opt/a $b/*' '"c" d' run '/home/$HOME */st$1 "art".exe'

check 'the rebuilt line is executed' 0 "$(lines started 'a  b' run "$launcher" --browser 'Z:\g\start.exe')" \
    env HR_DRY_RUN=0 sh "$script" "$stub" 'a  b' run /g/start.exe

printf '%s\n' '#!/bin/sh' 'umask' >"$tmp/stub umask"
chmod +x "$tmp/stub umask"
umask 022
check 'the started command runs with umask 077' 0 0077 \
    env HR_DRY_RUN=0 sh "$script" "$tmp/stub umask" run /g/start.exe

check 'missing launcher starts nothing' 1 "hr-launch: no launcher at $tmp/none.exe (put it next to this script or set HR_LAUNCHER)" \
    env HR_DRY_RUN=0 HR_LAUNCHER="$tmp/none.exe" sh "$script" "$stub" run /g/start.exe

check 'no .exe starts nothing' 1 'hr-launch: no Windows program in the command line; the Steam launch option is "/path/to/hr-launch.sh" %command%' \
    env HR_DRY_RUN=0 sh "$script" "$stub" /home/player/game.sh

exit "$failed"
