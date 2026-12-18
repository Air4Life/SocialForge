#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
mkdir -p backups
file="backups/socialforge-$(date -u +%Y%m%dT%H%M%SZ)-$$.dump"
trap 'rm -f -- "$file.partial"' EXIT
docker compose exec -T db pg_dump -U socialforge -d socialforge -Fc > "$file.partial"
docker compose exec -T db pg_restore -l < "$file.partial" >/dev/null
mv "$file.partial" "$file"
echo "$file"
