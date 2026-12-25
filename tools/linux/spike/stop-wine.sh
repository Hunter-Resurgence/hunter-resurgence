#!/bin/sh
# Ends what a step of .github/workflows/linux-spike.yml left running under Proton: the next start must be alone in the prefix,
# and umu's next run would first wait for the old wineserver to end.
for signal in TERM KILL; do
  pkill -"$signal" -f 'resurgence-launcher\.exe|Resurgence\.Tests\.exe|hr_core_probe|msedgewebview2|MicrosoftEdge|wineserver' || exit 0
  sleep 5
done
