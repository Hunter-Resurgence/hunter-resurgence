#!/bin/sh
# Runs the tests' exe ($TESTS_EXE) under Proton for .github/workflows/linux-spike.yml: run-tests.sh <name> <seconds> <xunit switches...>
# The exe's console does not come through umu, so a batch file writes it to out/<name>-console.txt (kept when the run is killed after <seconds>)
# and its exit code to out/<name>.exit.
name=$1
seconds=$2
shift 2
win() { printf 'Z:%s' "$1" | tr / '\\'; }
bat=$RUNNER_TEMP/$name.bat
: > "out/$name-console.txt"
{
  printf '"%s"' "$(win "$TESTS_EXE")"
  printf ' "%s"' "$@"
  printf ' > "%s" 2>&1\r\n' "$(win "$PWD/out/$name-console.txt")"
  printf '> "%s" echo %%errorlevel%%\r\n' "$(win "$PWD/out/$name.exit")"
} > "$bat"
timeout -k 30 "$seconds" sh tools/linux/spike/umu.sh cmd /c "$(win "$bat")"
