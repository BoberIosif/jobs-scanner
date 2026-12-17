#!/bin/bash
# One jobs-scanner command in the scan container, for the scheduled report task (over SSH):
#   ./jobs.sh pending [--limit N]                      JSON of vacancies waiting for an AI verdict
#   ./jobs.sh verdicts-import < verdicts.json          save the model's verdicts
#   ./jobs.sh report [--mark] [--digest] [--with-seen] text report since the last marked one
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"   # = /opt/apps/jobs-scanner
cmd="${1:-}"
case "$cmd" in
  pending|verdicts-import|report) shift ;;
  *) echo "usage: jobs.sh pending [--limit N] | verdicts-import < file | report [--mark] [--digest] [--with-seen]" >&2; exit 64 ;;
esac
# stdin goes through to the container (verdicts-import reads it)
exec docker compose --progress quiet run --rm -T scan "--$cmd" "$@"
