#!/bin/sh
# umu-run for .github/workflows/linux-spike.yml with an empty environment but for the names below: umu (and Proton, and the Windows programs)
# can print their whole environment into a log of the artifact, so nothing of the runner's (tokens among it) may reach them.
set -- umu-run "$@"
for name in HOME USER LOGNAME PATH LANG DISPLAY XDG_RUNTIME_DIR XDG_DATA_HOME WINEPREFIX WINEDEBUG GAMEID PROTONPATH UMU_RUNTIME_UPDATE DOTNET_ROOT GITHUB_ACTIONS; do
  eval "if [ \"\${$name+set}\" ]; then set -- \"$name=\$$name\" \"\$@\"; fi"
done
exec env -i "$@"
