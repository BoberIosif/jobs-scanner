#!/bin/bash
# Daily dump of the jobs-scanner Postgres DB (cron of the `deploy` user).
# Writes backups/jobs-<date>.sql.gz next to this script and keeps 14 days.
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"   # = /opt/apps/jobs-scanner
mkdir -p backups
out="backups/jobs-$(date +%F).sql.gz"
docker compose exec -T db pg_dump -U jobs -d jobs --no-owner | gzip > "$out.tmp"
mv "$out.tmp" "$out"
find backups -name 'jobs-*.sql.gz' -mtime +14 -delete
