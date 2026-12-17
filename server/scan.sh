#!/bin/bash
# One scheduled scan on the server. Called by cron of the `deploy` user (09:00, 13:00, 17:00, 21:00).
# Output of every run goes to logs/scan-<date>_<time>.txt; logs/latest.txt is the newest one,
# logs/history.log has one line per run. Logs older than 14 days are deleted.
set -u
cd "$(dirname "$(readlink -f "$0")")" || exit 1   # = /opt/apps/jobs-scanner
mkdir -p logs

# Never two scans at once (a slow run must not overlap the next cron slot)
exec 9>logs/.scan.lock
flock -n 9 || { echo "$(date '+%F %T') skipped: previous scan still running" >> logs/history.log; exit 0; }

ts=$(date +%F_%H%M)
out="logs/scan-$ts.txt"
start=$(date +%s)
docker compose --progress quiet run --rm -T scan < /dev/null > "$out" 2>&1
code=$?
cp "$out" logs/latest.txt
echo "$(date '+%F %T') exit=$code duration=$(( $(date +%s) - start ))s $out" >> logs/history.log
find logs -name 'scan-*.txt' -mtime +14 -delete
exit $code
