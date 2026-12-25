#!/bin/sh
# Starts the launcher in place of the game's own start program, for Steam with Proton on Linux (browser mode).
# Steam launch option: "/path/to/hr-launch.sh" %command%
# The launcher is HR_LAUNCHER, else resurgence-launcher.exe next to this script. It gets --browser and the replaced
# program as a Windows path. HR_DRY_RUN=1 prints the command line, one argument per line, instead of running it.
# Test: sh tools/linux/hr-launch.test.sh
#
# %command% is a chain of Steam's wrappers (reaper, steam-launch-wrapper, the Steam Linux Runtime) around Proton's call:
#   ... _v2-entry-point --verb=waitforexitandrun -- .../proton waitforexitandrun .../start.exe [the game's arguments]
# Proton's verbs that start a program are "waitforexitandrun" and "run". Sources:
#   https://github.com/ValveSoftware/Proton/blob/proton_9.0/docs/DEBUGGING.md ("Pressure-Vessel Shell")
#   https://gitlab.steamos.cloud/steamrt/steam-runtime-tools/-/blob/main/docs/steam-compat-tool-interface.md
#   https://github.com/ValveSoftware/steam-for-linux/issues/9852 (a logged chain)
set -eu

# The program: the argument after the verb, else the first .exe. A verb before "--" belongs to a runtime, not to Proton.
at=0 exe=0 i=0 prev=
for arg in "$@"; do
    i=$((i + 1))
    case $prev in
        waitforexitandrun | run) [ "$arg" = -- ] || { at=$i && break; } ;;
    esac
    case $arg in
        *.[Ee][Xx][Ee]) [ "$exe" -ne 0 ] || exe=$i ;;
    esac
    prev=$arg
done
[ "$at" -ne 0 ] || at=$exe
if [ "$at" -eq 0 ]; then
    printf '%s\n' 'hr-launch: no Windows program in the command line; the Steam launch option is "/path/to/hr-launch.sh" %command%' >&2
    exit 1
fi

launcher=${HR_LAUNCHER:-$(dirname -- "$0")/resurgence-launcher.exe}
if [ ! -f "$launcher" ]; then
    printf 'hr-launch: no launcher at %s (put it next to this script or set HR_LAUNCHER)\n' "$launcher" >&2
    exit 1
fi

# Rotate the wrappers to the end, then drop the program and the game's own arguments from the front.
n=$# i=1
while [ "$i" -lt "$at" ]; do
    set -- "$@" "$1"
    shift
    i=$((i + 1))
done
program=$1
shift $((n - at + 1))

# Wine maps Z: to /
case $program in
    /*) ;;
    *) program=${PWD%/}/${program#./} ;;
esac
# shellcheck disable=SC1003 # the backslash is meant: Wine's path separator
set -- "$@" "$launcher" --browser "Z:$(printf '%s' "$program" | tr / '\\')"

if [ "${HR_DRY_RUN:-}" = 1 ]; then
    printf '%s\n' "$@"
    exit 0
fi
# The launcher's address file and the game's own files of this run are then readable by the player only.
umask 077
exec "$@"
