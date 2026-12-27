#!/bin/sh
# Daily: the disk, then the stuck report as ~/web/reports/missions-stuck-<UTC date>.txt (kept 30 days). Each tells its monitor (docs/deploy.md#monitoring).
# Installed by hand as ~/web/missions-audit.sh and run by cron (docs/deploy.md#missions-audit).
cd ~/web || exit 1
check_in() {
	docker compose exec -T server-backup dotnet server.dll check-in "$1" "$2" </dev/null ||
		docker compose run --rm --no-deps -T --entrypoint dotnet server-backup server.dll check-in "$1" "$2" </dev/null
}
used=$(df -P / | awk 'NR == 2 { print $5 + 0 }')
if [ "${used:-100}" -le 85 ]; then check_in disk ok; else check_in disk error; fi
mkdir -p reports || exit 1
status=ok
timeout 52m docker compose exec -T server timeout -k 30 50m dotnet server.dll admin missions-stuck </dev/null > "reports/missions-stuck-$(date -u +%F).txt" 2>&1 || status=error
check_in missions-stuck $status
find reports -name 'missions-*.txt' -mtime +30 -delete
